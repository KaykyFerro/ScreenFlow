using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>Um trecho de animação lido de um arquivo (GIF, WebP animado ou vídeo), com o tamanho original.</summary>
public sealed record AnimationClip(IReadOnlyList<BgraFrame> Frames, int SourceWidth, int SourceHeight, int TotalMs, int Loops, bool HasAudio);

/// <summary>
/// (1.5.0) WebP pelo FFmpeg (que já vem com o ScreenFlow): estático e animado (as figurinhas do WhatsApp). Os quadros do
/// animado são separados por <see cref="WebPFile"/> e montados por <see cref="AnimationCanvas"/>.
/// </summary>
public static unsafe class WebPImage
{
    /// <summary>A maior tela de WebP que abrimos (uma figurinha nunca precisa mais que isso).</summary>
    public const int MaxCanvasPixels = 2048 * 2048;

    /// <summary>Abre um WebP estático inteiro (ou um quadro separado). Null se não abrir.</summary>
    public static BgraFrame? Decode(byte[] file)
    {
        if (!FFmpegLoader.EnsureLoaded()) return null;
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_WEBP);
        if (codec is null) return null;
        var context = ffmpeg.avcodec_alloc_context3(codec);
        var packet = ffmpeg.av_packet_alloc();
        var frame = ffmpeg.av_frame_alloc();
        SwsContext* scaler = null;
        try
        {
            context->thread_count = 1;
            if (ffmpeg.avcodec_open2(context, codec, null) < 0) return null;
            fixed (byte* pointer = file)
            {
                packet->data = pointer;
                packet->size = file.Length;
                var sent = ffmpeg.avcodec_send_packet(context, packet);
                packet->data = null;
                packet->size = 0;
                if (sent < 0) return null;
            }
            ffmpeg.avcodec_send_packet(context, null);
            if (ffmpeg.avcodec_receive_frame(context, frame) < 0) return null;
            var width = frame->width;
            var height = frame->height;
            if (width <= 0 || height <= 0 || (long)width * height > MaxCanvasPixels) return null;
            scaler = ffmpeg.sws_getContext(width, height, (AVPixelFormat)frame->format, width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
                ffmpeg.SWS_BICUBIC, null, null, null);
            if (scaler is null) return null;
            var result = new BgraFrame(width, height);
            fixed (byte* destination = result.Pixels)
            {
                var planes = new byte_ptrArray4 { [0] = destination };
                var strides = new int_array4 { [0] = width * 4 };
                ffmpeg.sws_scale(scaler, frame->data, frame->linesize, 0, height, planes, strides);
            }
            // Sem canal de transparência na origem, o swscale deixa o alfa em 255.
            return result;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Debug($"WebP não abriu: {exception.Message}");
            return null;
        }
        finally
        {
            if (scaler is not null) ffmpeg.sws_freeContext(scaler);
            ffmpeg.av_frame_free(&frame);
            ffmpeg.av_packet_free(&packet);
            ffmpeg.avcodec_free_context(&context);
        }
    }

    /// <summary>
    /// Lê um WebP (estático ou animado) como quadros inteiros, do trecho pedido (o tempo de cada quadro fica como no
    /// original, sem passar de <paramref name="maxFps"/>). Null se não abrir.
    /// </summary>
    public static AnimationClip? Read(byte[] data, int startMs, int durationMs, double maxFps, CancellationToken cancel = default)
    {
        var info = WebPFile.TryRead(data);
        if (info is null || (long)info.Width * info.Height > MaxCanvasPixels) return null;
        if (!info.IsAnimated) return Decode(data) is { } still ? new AnimationClip([still], still.Width, still.Height, 0, 0, false) : null;
        var delays = info.Frames.Select(f => f.DurationMs <= 10 ? 100 : f.DurationMs).ToArray();
        var picks = StickerPixels.PickFrames(delays, startMs, durationMs, maxFps);
        var wanted = picks.ToDictionary(p => p.Index, p => p.DelayMs);
        var last = picks.Count == 0 ? -1 : picks[^1].Index;
        var canvas = new AnimationCanvas(info.Width, info.Height);
        var frames = new List<BgraFrame>();
        for (var i = 0; i <= last; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var part = info.Frames[i];
            var image = Decode(part.Image);
            if (image is null || image.Width != part.Width || image.Height != part.Height) return null;
            var drawn = canvas.Draw(image.Pixels, new PixelRect(part.X, part.Y, part.Width, part.Height), part.Blend,
                part.DisposeToBackground ? FrameDisposal.Clear : FrameDisposal.Keep, delays[i]);
            if (wanted.TryGetValue(i, out var delay))
            {
                drawn.DelayMs = Math.Max(Sticker.MinDelayMs, delay);
                frames.Add(drawn);
            }
        }
        return frames.Count == 0 ? null : new AnimationClip(frames, info.Width, info.Height, delays.Sum(), info.Loops, false);
    }
}

/// <summary>
/// (1.5.0) Lê vídeo (MP4, MOV, WMV, AVI, MKV e WebM, com os codecs do Windows) pelo Media Foundation, para virar
/// figurinha animada: só o trecho pedido, no máximo <c>fps</c> quadros por segundo e já diminuído para
/// <c>maxSide</c>. Chame fora da thread da interface.
/// </summary>
public static class VideoClipReader
{
    private static readonly Guid EnableAdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid FrameSizeKey = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStrideKey = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid VideoRgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private const int MaxSourcePixels = 4096 * 4096;
    private const int EndOfStream = 0x2;

    /// <summary>Quanto o vídeo dura, o tamanho e se tem som. Lança se o Windows não abrir o arquivo.</summary>
    public static (int DurationMs, int Width, int Height, bool HasAudio) Probe(string path)
    {
        var reader = Open(path);
        try
        {
            var (width, height, _) = Configure(reader);
            return (Duration(reader), width, height, HasAudio(reader));
        }
        finally { Marshal.ReleaseComObject(reader); }
    }

    public static AnimationClip Read(string path, int startMs, int durationMs, double fps, int maxSide, CancellationToken cancel = default)
    {
        var reader = Open(path);
        try
        {
            var (width, height, stride) = Configure(reader);
            var total = Duration(reader);
            var audio = HasAudio(reader);
            if (startMs > 0) Seek(reader, startMs);
            var (outWidth, outHeight) = StickerPixels.Fit(width, height, Math.Min(maxSide, Math.Max(width, height)));
            var step = (long)(10_000_000 / Math.Clamp(fps, 1, 30));
            var start = startMs * 10_000L;
            var end = start + Math.Max(1, durationMs) * 10_000L;
            var next = start;
            var frames = new List<BgraFrame>();
            var pixels = new byte[width * height * 4];
            long lastTime = -1;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                reader.ReadSample(MediaFoundationInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, out _, out var flags, out var time, out var sample);
                if (((int)flags & EndOfStream) != 0 || sample is null)
                {
                    if (sample is not null) Marshal.ReleaseComObject(sample);
                    if (((int)flags & EndOfStream) != 0) break;
                    continue;
                }
                try
                {
                    var timestamp = (long)time;
                    if (timestamp >= end) break;
                    if (timestamp + step / 2 < next) continue;
                    if (!Copy(sample, pixels, width, height, stride)) continue;
                    var frame = new BgraFrame(width, height, pixels);
                    var scaled = outWidth == width && outHeight == height ? frame.Clone() : StickerPixels.Resample(frame, 0, 0, width, height, outWidth, outHeight);
                    if (frames.Count > 0) frames[^1].DelayMs = (int)Math.Max(Sticker.MinDelayMs, (Math.Max(timestamp, start) - lastTime) / 10_000);
                    scaled.DelayMs = (int)(step / 10_000);
                    frames.Add(scaled);
                    lastTime = Math.Max(timestamp, start);
                    next = Math.Max(next + step, timestamp + step / 2);
                }
                finally { Marshal.ReleaseComObject(sample); }
            }
            if (frames.Count > 0)
            {
                // O último fica até o fim do trecho (ou o tempo de um quadro).
                var remaining = (int)((Math.Min(end, Math.Max(lastTime + step, total * 10_000L)) - lastTime) / 10_000);
                frames[^1].DelayMs = Math.Clamp(remaining, Sticker.MinDelayMs, (int)(step / 10_000));
            }
            return new AnimationClip(frames, width, height, total, 0, audio);
        }
        finally { Marshal.ReleaseComObject(reader); }
    }

    private static IMFSourceReader Open(string path)
    {
        MediaFoundationApi.Startup();
        var attributes = MediaFoundationApi.CreateAttributes(2);
        try
        {
            attributes.SetUINT32(EnableAdvancedVideoProcessing, 1);
            MediaFoundationInterop.MFCreateSourceReaderFromURL(path, attributes, out var reader);
            return reader;
        }
        catch (COMException)
        {
            // Sem o processamento avançado (Windows antigo ou sem o MFT): o simples também converte para RGB32.
            attributes.DeleteAllItems();
            attributes.SetUINT32(EnableVideoProcessing, 1);
            MediaFoundationInterop.MFCreateSourceReaderFromURL(path, attributes, out var reader);
            return reader;
        }
        finally { Marshal.ReleaseComObject(attributes); }
    }

    private static (int Width, int Height, int Stride) Configure(IMFSourceReader reader)
    {
        reader.SetStreamSelection(MediaFoundationInterop.MF_SOURCE_READER_ALL_STREAMS, false);
        reader.SetStreamSelection(MediaFoundationInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);
        var wanted = MediaFoundationApi.CreateMediaType();
        try
        {
            wanted.SetGUID(MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Video);
            wanted.SetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE, VideoRgb32);
            reader.SetCurrentMediaType(MediaFoundationInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, wanted);
        }
        finally { Marshal.ReleaseComObject(wanted); }
        reader.GetCurrentMediaType(MediaFoundationInterop.MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var current);
        try
        {
            current.GetUINT64(FrameSizeKey, out var size);
            var width = (int)(size >> 32);
            var height = (int)(size & 0xFFFFFFFF);
            if (width <= 0 || height <= 0 || (long)width * height > MaxSourcePixels) throw new InvalidOperationException("Tamanho de vídeo que o ScreenFlow não abre.");
            var stride = width * 4;
            try
            {
                current.GetUINT32(DefaultStrideKey, out var value);
                if (value != 0) stride = value;
            }
            catch (COMException) { }
            return (width, height, stride);
        }
        finally { Marshal.ReleaseComObject(current); }
    }

    private static bool HasAudio(IMFSourceReader reader)
    {
        try
        {
            reader.GetNativeMediaType(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out var type);
            Marshal.ReleaseComObject(type);
            return true;
        }
        catch (COMException) { return false; }
    }

    private static int Duration(IMFSourceReader reader)
    {
        var variant = Marshal.AllocHGlobal(24);
        try
        {
            for (var i = 0; i < 24; i++) Marshal.WriteByte(variant, i, 0);
            if (reader.GetPresentationAttribute(MediaFoundationInterop.MF_SOURCE_READER_MEDIASOURCE, MediaFoundationAttributes.MF_PD_DURATION, variant) != 0) return 0;
            var duration = Marshal.ReadInt64(variant, 8);
            PropVariantClear(variant);
            return (int)Math.Clamp(duration / 10_000, 0, int.MaxValue);
        }
        finally { Marshal.FreeHGlobal(variant); }
    }

    private static void Seek(IMFSourceReader reader, int startMs)
    {
        var variant = Marshal.AllocHGlobal(24);
        try
        {
            for (var i = 0; i < 24; i++) Marshal.WriteByte(variant, i, 0);
            Marshal.WriteInt16(variant, 0, 20); // VT_I8
            Marshal.WriteInt64(variant, 8, startMs * 10_000L);
            reader.SetCurrentPosition(Guid.Empty, variant);
        }
        finally { Marshal.FreeHGlobal(variant); }
    }

    private static bool Copy(IMFSample sample, byte[] pixels, int width, int height, int stride)
    {
        sample.ConvertToContiguousBuffer(out var buffer);
        try
        {
            buffer.Lock(out var data, out _, out var length);
            try
            {
                var rowBytes = width * 4;
                var pitch = Math.Abs(stride);
                if (pitch < rowBytes || (long)pitch * height > length) return false;
                for (var y = 0; y < height; y++)
                {
                    // Passo negativo: a imagem vem de baixo para cima.
                    var row = stride > 0 ? y : height - 1 - y;
                    Marshal.Copy(data + row * pitch, pixels, y * rowBytes, rowBytes);
                }
                // RGB32 não tem transparência: o quarto byte vem com lixo.
                for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                return true;
            }
            finally { buffer.Unlock(); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr variant);
}

/// <summary>
/// (1.5.0) O som de uma figurinha: lê um arquivo de áudio (ou o som de um vídeo) pelo Media Foundation do Windows
/// (MP3, AAC/M4A, WAV, WMA, FLAC e o que mais o Windows abrir), em 48 kHz mono, e comprime em Opus no mesmo contêiner das
/// mensagens de voz. Chame fora da thread da interface.
/// </summary>
public static class StickerSound
{
    /// <summary>Opus para som em geral (música e efeitos, não só fala).</summary>
    public const int BitrateKbps = 40;

    /// <summary>Quanto o arquivo de som dura. Lança se o Windows não abrir o arquivo ou se não tiver som.</summary>
    public static int DurationMs(string path)
    {
        using var reader = new MediaFoundationReader(path);
        return (int)Math.Clamp(reader.TotalTime.TotalMilliseconds, 0, int.MaxValue);
    }

    /// <summary>O trecho do som em 48 kHz mono (no máximo <paramref name="maxMs"/>).</summary>
    public static float[] Read(string path, int startMs, int maxMs, CancellationToken cancel = default)
    {
        using var reader = new MediaFoundationReader(path);
        if (startMs > 0) reader.CurrentTime = TimeSpan.FromMilliseconds(Math.Min(startMs, Math.Max(0, reader.TotalTime.TotalMilliseconds - 1)));
        ISampleProvider source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels > 1) source = new DownmixToMono(source);
        if (source.WaveFormat.SampleRate != VoiceNote.SampleRate) source = new WdlResamplingSampleProvider(source, VoiceNote.SampleRate);
        var wanted = (int)Math.Min((long)maxMs * VoiceNote.SampleRate / 1000, VoiceNote.SampleRate * (long)Sticker.MaxAudioMs / 1000);
        var samples = new float[wanted];
        var filled = 0;
        while (filled < wanted)
        {
            cancel.ThrowIfCancellationRequested();
            var read = source.Read(samples, filled, Math.Min(VoiceNote.SampleRate, wanted - filled));
            if (read <= 0) break;
            filled += read;
        }
        return filled == samples.Length ? samples : samples[..filled];
    }

    /// <summary>Comprime em Opus (quadros de 20 ms) no contêiner das mensagens de voz. Null se ficar curto demais.</summary>
    public static byte[]? Encode(ReadOnlySpan<float> mono)
    {
        var frames = mono.Length / VoiceNote.FrameSamples;
        if (frames == 0) return null;
        using var encoder = new VoiceEncoder(BitrateKbps, packetLossPercent: 0, application: "audio");
        var builder = new VoiceNoteBuilder();
        var frame = new float[VoiceNote.FrameSamples];
        for (var i = 0; i < frames && !builder.IsFull; i++)
        {
            mono.Slice(i * VoiceNote.FrameSamples, VoiceNote.FrameSamples).CopyTo(frame);
            if (encoder.Encode(frame) is { Length: > 0 } packet) builder.Add(packet, frame);
        }
        return builder.Frames == 0 ? null : builder.Build();
    }

    /// <summary>Junta os canais num só (a média), para qualquer número de canais.</summary>
    private sealed class DownmixToMono(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _buffer = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            var needed = count * _channels;
            if (_buffer.Length < needed) _buffer = new float[needed];
            var read = source.Read(_buffer, 0, needed);
            var frames = read / _channels;
            for (var f = 0; f < frames; f++)
            {
                var sum = 0f;
                for (var c = 0; c < _channels; c++) sum += _buffer[f * _channels + c];
                buffer[offset + f] = sum / _channels;
            }
            return frames;
        }
    }
}
