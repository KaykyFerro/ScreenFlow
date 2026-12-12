using ScreenFlow.Core.Media;
#if ANDROID
using Android.Media;
#endif

namespace ScreenFlow.Infrastructure.Media;

/// <summary>Onde o vídeo é desenhado: a Surface da tela do player (definida pela Activity).</summary>
public static class VideoOutput
{
#if ANDROID
    private static global::Android.Views.Surface? _surface;
    public static global::Android.Views.Surface? Surface
    {
        get => _surface;
        set { _surface = value; Version++; }
    }
#endif
    public static int Version { get; private set; }
}

/// <summary>
/// Decoder do Android (MediaCodec, normalmente na GPU/DSP do celular), com a mesma forma do VideoDecoder do PC. O vídeo do
/// ScreenFlow vem em Annex B com SPS/PPS (e VPS no HEVC) em cada quadro-chave: o decoder só é configurado num quadro-chave e
/// desenha direto na Surface, sem passar os pixels pelo C#.
/// </summary>
public sealed class VideoDecoder : IDisposable
{
#if ANDROID
    private MediaCodec? _codec;
    private readonly MediaCodec.BufferInfo _info = new();
#endif
    private int _surfaceVersion = -1;

    public VideoDecoder(VideoCodec codec, nint sharedDevice = 0)
    {
        if (codec == VideoCodec.Av1) throw new NotSupportedException("AV1 não é pedido pelo app do celular.");
        Codec = codec;
    }

    public VideoCodec Codec { get; }
    public bool Hardware => true;
    public bool SharesPresenterDevice => false;
    public string Description => $"{Quality.CodecLabel(Codec)} · MediaCodec";

    /// <summary>Os codecs que este celular decodifica (o host escolhe um deles).</summary>
    public static VideoCodec[] Supported()
    {
#if ANDROID
        var list = new List<VideoCodec>();
        try
        {
            var infos = new MediaCodecList(MediaCodecListKind.RegularCodecs).GetCodecInfos() ?? [];
            bool Has(string mime) => infos.Any(i => !i.IsEncoder && i.GetSupportedTypes().Any(t => string.Equals(t, mime, StringComparison.OrdinalIgnoreCase)));
            if (Has(MediaFormat.MimetypeVideoHevc)) list.Add(VideoCodec.Hevc);
        }
        catch { }
        list.Add(VideoCodec.H264);
        return [.. list];
#else
        return [VideoCodec.H264];
#endif
    }

    /// <summary>A câmera junto com a tela não é mostrada no celular (só a tela).</summary>
    public DecodedFrame? Decode(byte[] data, int length, long timestampUs) => null;

    public DecodeOutcome Decode(byte[] data, int length, long timestampUs, GpuFrameHandler? gpu, out DecodedFrame? cpuFrame)
    {
        cpuFrame = null;
#if ANDROID
        if (_codec is not null && _surfaceVersion != VideoOutput.Version) Release(); // a tela foi recriada
        if (_codec is null && !TryConfigure(data, length)) return DecodeOutcome.None;
        var codec = _codec!;
        var input = codec.DequeueInputBuffer(20_000);
        if (input < 0) return DecodeOutcome.None;
        var buffer = codec.GetInputBuffer(input)!;
        buffer.Clear();
        var count = Math.Min(length, buffer.Capacity());
        buffer.Put(data, 0, count);
        codec.QueueInputBuffer(input, 0, count, timestampUs, 0);
        var shown = false;
        while (true)
        {
            var output = codec.DequeueOutputBuffer(_info, 0);
            if (output >= 0) { codec.ReleaseOutputBuffer(output, true); shown = true; }
            else if (output == (int)MediaCodecInfoState.OutputFormatChanged || output == (int)MediaCodecInfoState.OutputBuffersChanged) continue;
            else break;
        }
        return shown ? DecodeOutcome.Gpu : DecodeOutcome.None;
#else
        return DecodeOutcome.None;
#endif
    }

#if ANDROID
    private bool TryConfigure(byte[] data, int length)
    {
        if (VideoOutput.Surface is not { IsValid: true } surface) return false;
        var nals = AnnexB.Split(data, length);
        var mime = Codec == VideoCodec.Hevc ? MediaFormat.MimetypeVideoHevc : MediaFormat.MimetypeVideoAvc;
        var format = MediaFormat.CreateVideoFormat(mime!, 1920, 1080);
        if (Codec == VideoCodec.H264)
        {
            var sps = nals.FirstOrDefault(n => n.Type264 == 7);
            var pps = nals.FirstOrDefault(n => n.Type264 == 8);
            if (sps is null || pps is null) return false; // espera um quadro-chave
            format.SetByteBuffer("csd-0", Java.Nio.ByteBuffer.Wrap(sps.WithStartCode()));
            format.SetByteBuffer("csd-1", Java.Nio.ByteBuffer.Wrap(pps.WithStartCode()));
        }
        else
        {
            var headers = nals.Where(n => n.Type265 is 32 or 33 or 34).ToList();
            if (headers.Count < 3) return false;
            format.SetByteBuffer("csd-0", Java.Nio.ByteBuffer.Wrap([.. headers.SelectMany(h => h.WithStartCode())]));
        }
        format.SetInteger(MediaFormat.KeyLowLatency, 1);
        format.SetInteger(MediaFormat.KeyMaxWidth, 3840);
        format.SetInteger(MediaFormat.KeyMaxHeight, 2160);
        var codec = MediaCodec.CreateDecoderByType(mime!);
        try
        {
            codec.Configure(format, surface, null, MediaCodecConfigFlags.None);
        }
        catch (Java.Lang.Exception)
        {
            // Alguns decoders não aceitam KEY_LOW_LATENCY: tenta sem.
            format.RemoveKey(MediaFormat.KeyLowLatency);
            codec.Configure(format, surface, null, MediaCodecConfigFlags.None);
        }
        codec.Start();
        _codec = codec;
        _surfaceVersion = VideoOutput.Version;
        return true;
    }

    private void Release()
    {
        try { _codec?.Stop(); } catch { }
        try { _codec?.Release(); } catch { }
        _codec = null;
    }
#endif

    public void Dispose()
    {
#if ANDROID
        Release();
#endif
    }
}

/// <summary>Separa as unidades NAL de um quadro Annex B (00 00 01 / 00 00 00 01).</summary>
public static class AnnexB
{
    public sealed record Nal(byte[] Bytes)
    {
        public int Type264 => Bytes.Length > 0 ? Bytes[0] & 0x1F : -1;
        public int Type265 => Bytes.Length > 0 ? (Bytes[0] >> 1) & 0x3F : -1;
        public byte[] WithStartCode() => [0, 0, 0, 1, .. Bytes];
    }

    public static List<Nal> Split(byte[] data, int length)
    {
        var result = new List<Nal>();
        var start = -1;
        var i = 0;
        while (i + 2 < length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (start >= 0) result.Add(new Nal(Trim(data, start, i)));
                i += 3;
                start = i;
                continue;
            }
            i++;
        }
        if (start >= 0 && start < length) result.Add(new Nal(data[start..length]));
        return result;
    }

    // Tira o zero que sobra antes de um código de início de 4 bytes.
    private static byte[] Trim(byte[] data, int start, int end)
    {
        while (end > start && data[end - 1] == 0) end--;
        return data[start..end];
    }
}
