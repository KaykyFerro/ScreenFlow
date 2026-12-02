using System.IO;
using System.Windows;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App.Services;

/// <summary>(1.5.0) As escolhas do criador de figurinhas.</summary>
public sealed record StickerEditOptions
{
    /// <summary>O recorte, de 0 a 1 do quadro (a imagem inteira: 0, 0, 1, 1).</summary>
    public Rect Crop { get; init; } = new(0, 0, 1, 1);

    /// <summary>O maior lado da figurinha (512, 384 ou 256); uma origem menor não é esticada além do tamanho dela.</summary>
    public int Side { get; init; } = Sticker.MaxSide;

    /// <summary>Tira o fundo de cor lisa (a cor mais comum na borda), com <see cref="Tolerance"/> de 0 a 255.</summary>
    public bool RemoveBackground { get; init; }

    public int Tolerance { get; init; } = 40;

    /// <summary>O trecho da animação ou do vídeo (ignorado numa imagem parada).</summary>
    public int StartMs { get; init; }

    public int DurationMs { get; init; } = 3000;

    public double Fps { get; init; } = 15;

    /// <summary>Quantas vezes a animação roda (0: sem parar).</summary>
    public int Loops { get; init; }

    /// <summary>O arquivo do som (null: sem som). Pode ser o próprio vídeo.</summary>
    public string? SoundPath { get; init; }

    public int SoundStartMs { get; init; }

    public int SoundMs { get; init; }

    /// <summary>Quanto o som espera para começar depois da animação (para ficar junto com ela).</summary>
    public int SoundDelayMs { get; init; }
}

/// <summary>
/// (1.5.0) O que o criador de figurinhas faz por trás: abre a origem (imagem, GIF, WebP ou vídeo), lê o trecho escolhido,
/// recorta, ajusta o tamanho, tira o fundo de cor lisa se pedir, junta o som e monta o arquivo dentro do limite das
/// Configurações. Tudo fora da thread da interface e com cancelamento (mudar uma escolha cancela a montagem anterior).
/// </summary>
public sealed class StickerEditor
{
    /// <summary>Uma origem menor que isto é ampliada até aqui (figurinha minúscula fica difícil de ver).</summary>
    public const int MinOutputSide = 96;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AnimationClip? _clip;
    private (int Start, int Duration, double Fps)? _clipKey;
    private float[]? _sound;
    private (string Path, int Start, int Ms)? _soundKey;

    private StickerEditor(StickerSource source) => Source = source;

    public StickerSource Source { get; }

    /// <summary>O primeiro quadro do trecho usado na última montagem (para o recorte mostrar o começo escolhido).</summary>
    public BgraFrame? FirstFrame { get; private set; }

    /// <summary>Quantos quadros o trecho da última montagem tinha antes de comprimir.</summary>
    public int SourceFrames { get; private set; }

    /// <summary>Abre o arquivo (fora da thread da interface). Lança <see cref="InvalidDataException"/> com o motivo.</summary>
    public static async Task<StickerEditor> OpenAsync(string path, CancellationToken cancel = default)
        => new(await Task.Run(() => StickerImaging.Probe(path), cancel));

    /// <summary>O primeiro quadro do trecho (para o recorte), no tamanho em que os quadros são lidos.</summary>
    public async Task<BgraFrame> FrameAtAsync(int startMs, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            return await Task.Run(() =>
            {
                if (_clip is { } clip && _clipKey?.Start == startMs) return clip.Frames[0];
                var single = StickerImaging.Read(Source, startMs, 1, 1, cancel);
                return single.Frames[0];
            }, cancel);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Monta a figurinha com as escolhas. Lança <see cref="InvalidOperationException"/> ou <see cref="InvalidDataException"/> com o motivo.</summary>
    public async Task<StickerBuildResult> BuildAsync(StickerEditOptions options, int maxBytes, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel);
        try { return await Task.Run(() => Build(options, maxBytes, cancel), cancel); }
        finally { _gate.Release(); }
    }

    private StickerBuildResult Build(StickerEditOptions options, int maxBytes, CancellationToken cancel)
    {
        var clip = Clip(options, cancel);
        FirstFrame = clip.Frames[0];
        SourceFrames = clip.Frames.Count;
        var frames = Process(clip.Frames, options, cancel);
        byte[]? audio = null;
        if (options.SoundPath is { Length: > 0 } path && options.SoundMs > 0)
        {
            var pcm = Sound(path, options.SoundStartMs, options.SoundMs, cancel);
            audio = StickerSound.Encode(pcm) ?? throw new InvalidDataException("O trecho do som ficou curto demais.");
        }
        var delay = audio is null ? 0 : Math.Clamp(options.SoundDelayMs, 0, Sticker.MaxAudioDelayMs);
        return StickerBuilder.Build(frames, maxBytes, Source.Animated ? options.Loops : 0, audio, delay, cancel);
    }

    private AnimationClip Clip(StickerEditOptions options, CancellationToken cancel)
    {
        var key = Source.Animated ? (options.StartMs, options.DurationMs, options.Fps) : (0, 0, 0);
        if (_clip is { } cached && _clipKey == key) return cached;
        _clip = null;
        var clip = StickerImaging.Read(Source, key.Item1, Source.Animated ? key.Item2 : 0, Source.Animated ? key.Item3 : 1, cancel);
        if (clip.Frames.Count == 0) throw new InvalidDataException("Esse trecho não tem nenhum quadro.");
        _clip = clip;
        _clipKey = key;
        return clip;
    }

    private float[] Sound(string path, int startMs, int ms, CancellationToken cancel)
    {
        var key = (path, startMs, ms);
        if (_sound is { } cached && _soundKey == key) return cached;
        float[] pcm;
        try { pcm = StickerSound.Read(path, startMs, ms, cancel); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException("O Windows não abriu o som desse arquivo.", exception);
        }
        _sound = pcm;
        _soundKey = key;
        return pcm;
    }

    /// <summary>Recorta, ajusta o tamanho e (se pedir) tira o fundo de cor lisa de cada quadro.</summary>
    public static List<BgraFrame> Process(IReadOnlyList<BgraFrame> frames, StickerEditOptions options, CancellationToken cancel = default)
    {
        var first = frames[0];
        var crop = Normalize(options.Crop);
        var x = crop.X * first.Width;
        var y = crop.Y * first.Height;
        var width = Math.Max(1, crop.Width * first.Width);
        var height = Math.Max(1, crop.Height * first.Height);
        var side = OutputSide(width, height, options.Side);
        var (outWidth, outHeight) = StickerPixels.Fit(width, height, side);
        outWidth = Math.Clamp(outWidth, Sticker.MinSide, Sticker.MaxSide);
        outHeight = Math.Clamp(outHeight, Sticker.MinSide, Sticker.MaxSide);
        var result = new List<BgraFrame>(frames.Count);
        (byte B, byte G, byte R)? background = null;
        foreach (var frame in frames)
        {
            cancel.ThrowIfCancellationRequested();
            // Os quadros de um vídeo têm todos o mesmo tamanho; por garantia, o recorte é proporcional a cada um.
            var scaleX = frame.Width / (double)first.Width;
            var scaleY = frame.Height / (double)first.Height;
            var shaped = StickerPixels.Resample(frame, x * scaleX, y * scaleY, width * scaleX, height * scaleY, outWidth, outHeight);
            shaped.DelayMs = frame.DelayMs;
            if (options.RemoveBackground)
            {
                // A cor do fundo vem do primeiro quadro e vale para todos (senão o fundo "pisca" na animação).
                background ??= StickerPixels.BorderColor(shaped);
                if (background is { } color) StickerPixels.RemoveBackground(shaped, color, options.Tolerance);
            }
            result.Add(shaped);
        }
        return result;
    }

    /// <summary>O maior lado da figurinha: o escolhido, sem esticar uma origem pequena (só até <see cref="MinOutputSide"/>).</summary>
    public static int OutputSide(double cropWidth, double cropHeight, int wanted)
    {
        var natural = (int)Math.Ceiling(Math.Max(cropWidth, cropHeight));
        return Math.Clamp(Math.Min(Math.Clamp(wanted, MinOutputSide, Sticker.MaxSide), Math.Max(natural, MinOutputSide)), MinOutputSide, Sticker.MaxSide);
    }

    /// <summary>O recorte dentro do quadro (de 0 a 1), com pelo menos 2% de cada lado.</summary>
    public static Rect Normalize(Rect crop)
    {
        var x = Math.Clamp(double.IsFinite(crop.X) ? crop.X : 0, 0, 0.98);
        var y = Math.Clamp(double.IsFinite(crop.Y) ? crop.Y : 0, 0, 0.98);
        var width = Math.Clamp(double.IsFinite(crop.Width) ? crop.Width : 1, 0.02, 1 - x);
        var height = Math.Clamp(double.IsFinite(crop.Height) ? crop.Height : 1, 0.02, 1 - y);
        return new Rect(x, y, width, height);
    }

    /// <summary>O maior quadrado no meio do quadro (de 0 a 1), para a figurinha quadrada.</summary>
    public static Rect CenterSquare(int width, int height)
    {
        if (width <= 0 || height <= 0) return new Rect(0, 0, 1, 1);
        return width >= height
            ? new Rect((1 - height / (double)width) / 2, 0, height / (double)width, 1)
            : new Rect(0, (1 - width / (double)height) / 2, 1, width / (double)height);
    }
}
