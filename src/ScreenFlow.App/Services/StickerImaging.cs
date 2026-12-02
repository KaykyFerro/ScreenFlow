using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App.Services;

/// <summary>O tipo de arquivo escolhido para virar figurinha.</summary>
public enum StickerSourceKind
{
    Image,
    Gif,
    WebP,
    Video,
}

/// <summary>Um arquivo aberto no criador de figurinhas.</summary>
public sealed record StickerSource(string Path, StickerSourceKind Kind, int Width, int Height, int DurationMs, bool HasAudio, bool Animated, int Loops);

/// <summary>
/// (1.5.0) Abre e grava as imagens das figurinhas com o WIC do Windows: abre PNG, JPEG, BMP, TIFF, GIF (com os quadros
/// montados certinho) e WebP (pelo FFmpeg, inclusive animado) e vídeo (pelo Media Foundation); grava os quadros em PNG e
/// JPEG; e abre os quadros de uma figurinha que chegou para mostrar.
/// </summary>
public static class StickerImaging
{
    /// <summary>As extensões que o criador abre (imagem, GIF, WebP e vídeo).</summary>
    public const string SourcePatterns = "*.png;*.jpg;*.jpeg;*.jfif;*.bmp;*.gif;*.webp;*.tif;*.tiff;*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mkv;*.webm";

    public const string FileFilter = "Imagens, GIFs e vídeos|" + SourcePatterns
        + "|Imagens|*.png;*.jpg;*.jpeg;*.jfif;*.bmp;*.webp;*.tif;*.tiff|GIF e WebP animado|*.gif;*.webp|Vídeos|*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mkv;*.webm|Todos os arquivos|*.*";

    public const string AudioFilter = "Sons|*.mp3;*.m4a;*.aac;*.wav;*.wma;*.flac;*.ogg;*.opus;*.mp4;*.m4v;*.mov;*.wmv;*.avi;*.mkv;*.webm|Todos os arquivos|*.*";

    /// <summary>O maior lado com que a origem é guardada no criador (a figurinha tem no máximo 512).</summary>
    public const int SourceMaxSide = 1024;

    /// <summary>O maior lado com que os quadros de uma animação são guardados no criador.</summary>
    public const int AnimationMaxSide = 640;

    public const long MaxSourceBytes = 256L * 1024 * 1024;

    private static readonly string[] VideoExtensions = [".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv", ".webm", ".3gp"];

    private static bool IsGif(ReadOnlySpan<byte> data) => data.Length > 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8';

    /// <summary>Descobre o que é o arquivo e o tamanho dele. Lança <see cref="InvalidDataException"/> com o motivo em português.</summary>
    public static StickerSource Probe(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new InvalidDataException("O arquivo não existe mais.");
        if (info.Length == 0) throw new InvalidDataException("O arquivo está vazio.");
        var extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (VideoExtensions.Contains(extension))
        {
            try
            {
                var (duration, width, height, audio) = VideoClipReader.Probe(path);
                return new StickerSource(path, StickerSourceKind.Video, width, height, duration, audio, true, 0);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                throw new InvalidDataException("O Windows não abriu esse vídeo (o codec dele pode não estar instalado).", exception);
            }
        }
        if (info.Length > MaxSourceBytes) throw new InvalidDataException("O arquivo é grande demais para virar figurinha.");
        var head = new byte[16];
        using (var stream = File.OpenRead(path)) stream.ReadExactly(head, 0, (int)Math.Min(head.Length, info.Length));
        if (IsGif(head))
        {
            var data = File.ReadAllBytes(path);
            var decoder = OpenGif(data);
            var (width, height) = GifSize(decoder);
            var delays = decoder.Frames.Select(GifDelay).ToArray();
            return new StickerSource(path, StickerSourceKind.Gif, width, height, delays.Length > 1 ? delays.Sum() : 0, false, delays.Length > 1, GifLoops(decoder));
        }
        if (WebPFile.IsWebP(head))
        {
            var webp = WebPFile.TryRead(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Esse WebP está estragado.");
            var duration = webp.IsAnimated ? webp.Frames.Sum(f => f.DurationMs <= 10 ? 100 : f.DurationMs) : 0;
            return new StickerSource(path, StickerSourceKind.WebP, webp.Width, webp.Height, duration, false, webp.IsAnimated, webp.Loops);
        }
        var image = ImageTools.LoadFile(path, SourceMaxSide);
        return new StickerSource(path, StickerSourceKind.Image, image.PixelWidth, image.PixelHeight, 0, false, false, 0);
    }

    /// <summary>
    /// Lê os quadros da origem: a imagem (um quadro só) ou o trecho da animação (de <paramref name="startMs"/>, com até
    /// <paramref name="durationMs"/>, sem passar de <paramref name="maxFps"/>). Chame fora da thread da interface.
    /// </summary>
    public static AnimationClip Read(StickerSource source, int startMs, int durationMs, double maxFps, CancellationToken cancel = default)
    {
        switch (source.Kind)
        {
            case StickerSourceKind.Video:
                var video = VideoClipReader.Read(source.Path, startMs, durationMs, maxFps, AnimationMaxSide, cancel);
                return video.Frames.Count > 0 ? video : throw new InvalidDataException("Esse trecho do vídeo não tem nenhum quadro.");
            case StickerSourceKind.Gif:
                return ReadGif(File.ReadAllBytes(source.Path), source.Animated ? startMs : 0, durationMs, maxFps, cancel);
            case StickerSourceKind.WebP:
                var webp = WebPImage.Read(File.ReadAllBytes(source.Path), startMs, durationMs, maxFps, cancel)
                    ?? throw new InvalidDataException("Esse WebP não abriu.");
                return Shrink(webp, source.Animated ? AnimationMaxSide : SourceMaxSide);
            default:
                var image = ToFrame(ImageTools.LoadFile(source.Path, SourceMaxSide));
                return new AnimationClip([image], image.Width, image.Height, 0, 0, false);
        }
    }

    private static AnimationClip Shrink(AnimationClip clip, int maxSide)
    {
        if (clip.Frames.Count == 0 || Math.Max(clip.Frames[0].Width, clip.Frames[0].Height) <= maxSide) return clip;
        var (width, height) = StickerPixels.Fit(clip.Frames[0].Width, clip.Frames[0].Height, maxSide);
        var frames = clip.Frames.Select(f => StickerPixels.Resample(f, 0, 0, f.Width, f.Height, width, height)).ToList();
        return clip with { Frames = frames };
    }

    // ───────────────────────── GIF ─────────────────────────

    private static GifBitmapDecoder OpenGif(byte[] data)
    {
        try
        {
            return new GifBitmapDecoder(new MemoryStream(data, writable: false), BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException("Esse GIF está estragado.", exception);
        }
    }

    private static (int Width, int Height) GifSize(GifBitmapDecoder decoder)
    {
        var width = Meta<ushort>(decoder.Metadata, "/logscrdesc/Width");
        var height = Meta<ushort>(decoder.Metadata, "/logscrdesc/Height");
        if (width > 0 && height > 0) return (width, height);
        var first = decoder.Frames[0];
        return (first.PixelWidth, first.PixelHeight);
    }

    private static int GifDelay(BitmapFrame frame)
    {
        var delay = Meta<ushort>(frame.Metadata as BitmapMetadata, "/grctlext/Delay") * 10;
        // Como os navegadores: 0 ou 10 ms vira 100 ms (GIFs antigos contam com isso).
        return delay <= 10 ? 100 : delay;
    }

    private static int GifLoops(GifBitmapDecoder decoder)
    {
        try
        {
            if (decoder.Metadata?.GetQuery("/appext/Application") is byte[] app && System.Text.Encoding.ASCII.GetString(app) is "NETSCAPE2.0" or "ANIMEXTS1.0"
                && decoder.Metadata.GetQuery("/appext/Data") is byte[] data && data.Length >= 4)
                return data[2] | (data[3] << 8);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or ArgumentException) { }
        return 0;
    }

    private static T Meta<T>(BitmapMetadata? metadata, string query) where T : struct
    {
        try { return metadata?.GetQuery(query) is T value ? value : default; }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or ArgumentException) { return default; }
    }

    /// <summary>Monta os quadros inteiros de um GIF (cada quadro guarda só o pedaço que muda e diz como sai da tela).</summary>
    public static AnimationClip ReadGif(byte[] data, int startMs, int durationMs, double maxFps, CancellationToken cancel = default)
    {
        var decoder = OpenGif(data);
        var (width, height) = GifSize(decoder);
        if ((long)width * height > WebPImage.MaxCanvasPixels) throw new InvalidDataException("O GIF é grande demais para virar figurinha.");
        var delays = decoder.Frames.Select(GifDelay).ToArray();
        var picks = StickerPixels.PickFrames(delays, startMs, durationMs, maxFps);
        if (decoder.Frames.Count == 1) picks = [(0, 0)];
        var wanted = picks.ToDictionary(p => p.Index, p => p.DelayMs);
        var last = picks.Count == 0 ? -1 : picks[^1].Index;
        var canvas = new AnimationCanvas(width, height);
        var frames = new List<BgraFrame>();
        for (var i = 0; i <= last; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var source = decoder.Frames[i];
            var metadata = source.Metadata as BitmapMetadata;
            var left = Meta<ushort>(metadata, "/imgdesc/Left");
            var top = Meta<ushort>(metadata, "/imgdesc/Top");
            var patch = ToFrame(source);
            var disposal = Meta<byte>(metadata, "/grctlext/Disposal") switch
            {
                2 => FrameDisposal.Clear,
                3 => FrameDisposal.Restore,
                _ => FrameDisposal.Keep,
            };
            var drawn = canvas.Draw(patch.Pixels, new PixelRect(left, top, patch.Width, patch.Height), blend: true, disposal, delays[i]);
            if (wanted.TryGetValue(i, out var delay))
            {
                drawn.DelayMs = frames.Count == 0 && picks.Count == 1 ? 0 : Math.Max(Sticker.MinDelayMs, delay);
                frames.Add(drawn);
            }
        }
        if (frames.Count == 0) throw new InvalidDataException("Esse trecho do GIF não tem nenhum quadro.");
        if (frames.Count == 1) frames[0].DelayMs = 0;
        var clip = new AnimationClip(frames, width, height, delays.Length > 1 ? delays.Sum() : 0, GifLoops(decoder), false);
        return Shrink(clip, frames.Count > 1 ? AnimationMaxSide : SourceMaxSide);
    }

    // ───────────────────────── Pixels ↔ WPF ─────────────────────────

    /// <summary>Os pixels BGRA (sem pré-multiplicar) de uma imagem do WPF.</summary>
    public static BgraFrame ToFrame(BitmapSource source)
    {
        var converted = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var frame = new BgraFrame(converted.PixelWidth, converted.PixelHeight);
        converted.CopyPixels(frame.Pixels, frame.Width * 4, 0);
        return frame;
    }

    /// <summary>Uma imagem do WPF pronta para desenhar (pré-multiplicada e congelada).</summary>
    public static BitmapSource ToBitmap(BgraFrame frame)
    {
        var pixels = new byte[frame.Pixels.Length];
        var source = frame.Pixels;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var alpha = source[i + 3];
            if (alpha == 255)
            {
                pixels[i] = source[i];
                pixels[i + 1] = source[i + 1];
                pixels[i + 2] = source[i + 2];
                pixels[i + 3] = 255;
            }
            else if (alpha > 0)
            {
                pixels[i] = (byte)((source[i] * alpha + 127) / 255);
                pixels[i + 1] = (byte)((source[i + 1] * alpha + 127) / 255);
                pixels[i + 2] = (byte)((source[i + 2] * alpha + 127) / 255);
                pixels[i + 3] = alpha;
            }
        }
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32, null, pixels, frame.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] EncodePng(BgraFrame frame)
    {
        var encoder = new PngBitmapEncoder { Interlace = PngInterlaceOption.Off };
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels, frame.Width * 4)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    /// <summary>JPEG da cor (a transparência vai à parte).</summary>
    public static byte[] EncodeJpeg(BgraFrame frame, int quality)
    {
        var rgb = new byte[frame.Width * frame.Height * 3];
        var px = frame.Pixels;
        for (int i = 0, j = 0; i < px.Length; i += 4, j += 3)
        {
            rgb[j] = px[i];
            rgb[j + 1] = px[i + 1];
            rgb[j + 2] = px[i + 2];
        }
        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 20, 100) };
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr24, null, rgb, frame.Width * 3)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    /// <summary>A transparência como um PNG em tons de cinza (comprime muito bem: quase tudo é 0 ou 255).</summary>
    public static byte[] EncodeAlpha(BgraFrame frame)
    {
        var alpha = new byte[frame.Width * frame.Height];
        for (var i = 0; i < alpha.Length; i++) alpha[i] = frame.Pixels[i * 4 + 3];
        var encoder = new PngBitmapEncoder { Interlace = PngInterlaceOption.Off };
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Gray8, null, alpha, frame.Width)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    /// <summary>Abre um quadro de uma figurinha (já conferida) em BGRA.</summary>
    public static BgraFrame DecodeFrame(StickerFrame frame)
    {
        var color = ToFrame(OpenExact(frame.Color.ToArray(), frame.Width, frame.Height));
        if (frame.Format == StickerFrameFormat.JpegAlpha)
        {
            var mask = OpenExact(frame.Alpha.ToArray(), frame.Width, frame.Height);
            var gray = mask.Format == PixelFormats.Gray8 ? mask : new FormatConvertedBitmap(mask, PixelFormats.Gray8, null, 0);
            var alpha = new byte[frame.Width * frame.Height];
            gray.CopyPixels(alpha, frame.Width, 0);
            for (var i = 0; i < alpha.Length; i++) color.Pixels[i * 4 + 3] = alpha[i];
        }
        else if (frame.Format == StickerFrameFormat.Jpeg)
        {
            for (var i = 3; i < color.Pixels.Length; i += 4) color.Pixels[i] = 255;
        }
        return color;
    }

    /// <summary>Abre um PNG ou JPEG que já tem o tamanho conferido (sem diminuir, sem perfil de cor).</summary>
    private static BitmapSource OpenExact(byte[] data, int width, int height)
    {
        var decoder = BitmapDecoder.Create(new MemoryStream(data, writable: false), BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var source = decoder.Frames[0];
        if (source.PixelWidth != width || source.PixelHeight != height) throw new InvalidDataException("O quadro não tem o tamanho que diz.");
        return source;
    }

    /// <summary>
    /// Monta todos os quadros de uma figurinha para mostrar, já no tamanho de <paramref name="maxSide"/> (o maior lado),
    /// prontos para o WPF. Chame fora da thread da interface.
    /// </summary>
    public static IReadOnlyList<BitmapSource> Render(Sticker sticker, int maxSide, CancellationToken cancel = default)
    {
        maxSide = BudgetSide(sticker, maxSide);
        var canvas = new BgraFrame(sticker.Width, sticker.Height);
        var (width, height) = Math.Max(sticker.Width, sticker.Height) <= maxSide ? (sticker.Width, sticker.Height) : StickerPixels.Fit(sticker.Width, sticker.Height, maxSide);
        var result = new List<BitmapSource>(sticker.Frames.Count);
        foreach (var frame in sticker.Frames)
        {
            cancel.ThrowIfCancellationRequested();
            var patch = DecodeFrame(frame);
            StickerPixels.Paste(canvas, patch, frame.X, frame.Y);
            var shown = width == sticker.Width && height == sticker.Height ? canvas : StickerPixels.Resample(canvas, 0, 0, sticker.Width, sticker.Height, width, height);
            result.Add(ToBitmap(shown));
        }
        return result;
    }

    /// <summary>Quanto os quadros abertos de uma figurinha podem ocupar na memória (as animações longas abrem menores).</summary>
    public const long FrameBudgetBytes = 32L * 1024 * 1024;

    /// <summary>O lado máximo para os quadros abertos caberem em <see cref="FrameBudgetBytes"/>.</summary>
    public static int BudgetSide(Sticker sticker, int maxSide)
    {
        var aspect = (double)Math.Min(sticker.Width, sticker.Height) / Math.Max(1, Math.Max(sticker.Width, sticker.Height));
        var side = (int)Math.Sqrt(FrameBudgetBytes / (4.0 * Math.Max(1, sticker.Frames.Count) * Math.Max(0.05, aspect)));
        return Math.Clamp(side, 64, Math.Max(64, maxSide));
    }

    /// <summary>A primeira imagem da figurinha (para a capa e as miniaturas).</summary>
    public static BitmapSource? Thumbnail(byte[] data, int maxSide)
    {
        try
        {
            if (Sticker.TryRead(data) is not { } sticker) return null;
            var first = DecodeFrame(sticker.Frames[0]);
            var (width, height) = Math.Max(first.Width, first.Height) <= maxSide ? (first.Width, first.Height) : StickerPixels.Fit(first.Width, first.Height, maxSide);
            return ToBitmap(width == first.Width && height == first.Height ? first : StickerPixels.Resample(first, 0, 0, first.Width, first.Height, width, height));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Debug($"Figurinha não abriu: {exception.Message}");
            return null;
        }
    }
}
