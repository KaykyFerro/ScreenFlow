using System.Globalization;
using ScreenFlow.Core.Media;

namespace ScreenFlow.App.Services;

/// <summary>A figurinha pronta: o arquivo e como ficou.</summary>
public sealed record StickerBuildResult(byte[] Data, int Width, int Height, int Frames, int Quality, bool Lossless, double FramesPerSecond)
{
    /// <summary>"412 KB · 36 quadros · 384×384".</summary>
    public string Summary
    {
        get
        {
            var size = Data.Length >= 1024 * 1024
                ? (Data.Length / 1024.0 / 1024).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR")) + " MB"
                : Math.Max(1, (int)Math.Round(Data.Length / 1024.0)) + " KB";
            var frames = Frames == 1 ? "estática" : $"{Frames} quadros";
            var quality = Lossless ? "sem perda" : $"qualidade {Quality}";
            return $"{size} · {frames} · {Width}×{Height} · {quality}";
        }
    }
}

/// <summary>
/// (1.5.0) Monta o arquivo da figurinha a partir dos quadros já no tamanho final, cabendo no limite das Configurações:
/// estática vai em PNG (sem perda) quando cabe; animada guarda só o pedaço que muda de um quadro para o outro, em JPEG com
/// a transparência à parte. Se não couber, baixa a qualidade, depois os quadros por segundo e por último o tamanho.
/// </summary>
public static class StickerBuilder
{
    private static readonly int[] Qualities = [88, 80, 72, 64, 56, 48, 40];
    private const int MinSide = 96;
    private const int MaxAttempts = 12;

    public static StickerBuildResult Build(IReadOnlyList<BgraFrame> frames, int maxBytes, int loops = 0, byte[]? audio = null, int audioDelayMs = 0,
        CancellationToken cancel = default)
    {
        if (frames.Count == 0) throw new ArgumentException("Sem quadros.", nameof(frames));
        maxBytes = Math.Min(maxBytes, Sticker.MaxBytes);
        var budget = maxBytes - (audio?.Length ?? 0) - 64 - frames.Count * 20;
        if (budget < 8 * 1024) throw new InvalidOperationException("O som ocupa quase todo o tamanho da figurinha. Encurte o som ou aumente o tamanho máximo nas Configurações.");
        var animated = frames.Count > 1;
        var current = frames;
        var qualityIndex = 0;
        var dropped = 0;
        StickerBuildResult? last = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            var width = current[0].Width;
            var height = current[0].Height;
            var quality = Qualities[qualityIndex];
            var (encoded, lossless) = animated ? EncodeAnimation(current, quality, cancel) : EncodeStill(current[0], quality, budget);
            var size = encoded.Sum(f => (long)f.Color.Length + f.Alpha.Length);
            if (size <= budget)
            {
                var data = Sticker.Write(width, height, encoded, animated ? loops : 0, audio ?? default, audio is null ? 0 : audioDelayMs);
                var duration = Math.Max(1, encoded.Sum(f => f.DelayMs));
                return new StickerBuildResult(data, width, height, encoded.Count, quality, lossless, animated ? encoded.Count * 1000.0 / duration : 0);
            }
            last = new StickerBuildResult([], width, height, encoded.Count, quality, lossless, 0);
            var ratio = size / (double)budget;
            var smaller = Math.Min(width, height) > MinSide;
            if (ratio > 2.2 && smaller)
            {
                // Muito acima: diminuir o tamanho rende mais que a qualidade.
                current = Scale(current, Math.Clamp(Math.Sqrt(1 / ratio) * 1.08, 0.5, 0.9));
            }
            else if (qualityIndex < Qualities.Length - 1)
            {
                qualityIndex = Math.Min(Qualities.Length - 1, qualityIndex + (ratio > 1.5 ? 2 : 1));
            }
            else if (animated && dropped < 2 && current.Count > 4)
            {
                current = DropHalf(current);
                dropped++;
                qualityIndex = Math.Max(0, qualityIndex - 2);
            }
            else if (smaller)
            {
                current = Scale(current, 0.8);
                qualityIndex = Math.Max(0, qualityIndex - 2);
            }
            else break;
        }
        throw new InvalidOperationException(last is null
            ? "Não deu para montar a figurinha."
            : $"Mesmo comprimindo, a figurinha não coube em {maxBytes / 1024} KB. Encurte a animação ou aumente o tamanho máximo nas Configurações.");
    }

    private static (List<StickerFrame> Frames, bool Lossless) EncodeStill(BgraFrame frame, int quality, int budget)
    {
        var alpha = StickerPixels.HasTransparency(frame);
        var png = StickerImaging.EncodePng(frame);
        var full = new StickerFrame(0, 0, 0, frame.Width, frame.Height, StickerFrameFormat.Png, png);
        if (quality == Qualities[0] && png.Length <= budget)
        {
            if (alpha) return ([full], true);
            // Sem transparência: foto fica menor em JPEG; desenho, em PNG.
            var jpeg = StickerImaging.EncodeJpeg(frame, 92);
            return png.Length <= jpeg.Length * 1.3 ? ([full], true) : ([new StickerFrame(0, 0, 0, frame.Width, frame.Height, StickerFrameFormat.Jpeg, jpeg)], false);
        }
        return ([Lossy(frame, 0, 0, frame.Width, frame.Height, 0, quality, alpha)], false);
    }

    /// <summary>Cada quadro guarda só o retângulo que mudou desde o que já está na tela (quadros iguais juntam o tempo).</summary>
    private static (List<StickerFrame> Frames, bool Lossless) EncodeAnimation(IReadOnlyList<BgraFrame> frames, int quality, CancellationToken cancel)
    {
        var result = new List<StickerFrame>(frames.Count);
        var shown = frames[0].Clone();
        for (var i = 0; i < frames.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var frame = frames[i];
            var delay = Math.Clamp(frame.DelayMs, Sticker.MinDelayMs, Sticker.MaxDelayMs);
            PixelRect rect;
            if (i == 0) rect = new PixelRect(0, 0, frame.Width, frame.Height);
            else
            {
                // Pequenas diferenças (ruído de vídeo) ficam; elas se acumulam até passar do limite e aí vão.
                rect = StickerPixels.ChangedRect(shown, frame, tolerance: 6);
                if (rect.IsEmpty)
                {
                    var previous = result[^1];
                    result[^1] = previous with { DelayMs = Math.Min(Sticker.MaxDelayMs, previous.DelayMs + delay) };
                    continue;
                }
            }
            var patch = i == 0 ? frame : StickerPixels.Crop(frame, rect);
            result.Add(Lossy(patch, rect.X, rect.Y, rect.Width, rect.Height, delay, quality, StickerPixels.HasTransparency(patch)));
            StickerPixels.Paste(shown, patch, rect.X, rect.Y);
        }
        if (result.Count == 1)
        {
            // Todos os quadros iguais: vira estática.
            result[0] = result[0] with { DelayMs = 0 };
        }
        return (result, false);
    }

    private static StickerFrame Lossy(BgraFrame patch, int x, int y, int width, int height, int delay, int quality, bool alpha)
        => alpha
            ? new StickerFrame(delay, x, y, width, height, StickerFrameFormat.JpegAlpha, StickerImaging.EncodeJpeg(patch, quality), StickerImaging.EncodeAlpha(patch))
            : new StickerFrame(delay, x, y, width, height, StickerFrameFormat.Jpeg, StickerImaging.EncodeJpeg(patch, quality));

    private static List<BgraFrame> Scale(IReadOnlyList<BgraFrame> frames, double factor)
    {
        var width = Math.Max(Sticker.MinSide, (int)Math.Round(frames[0].Width * factor));
        var height = Math.Max(Sticker.MinSide, (int)Math.Round(frames[0].Height * factor));
        return frames.Select(f => StickerPixels.Resample(f, 0, 0, f.Width, f.Height, width, height)).ToList();
    }

    /// <summary>Metade dos quadros (o tempo do que sai vai para o que fica).</summary>
    private static List<BgraFrame> DropHalf(IReadOnlyList<BgraFrame> frames)
    {
        var result = new List<BgraFrame>(frames.Count / 2 + 1);
        for (var i = 0; i < frames.Count; i += 2)
        {
            var kept = frames[i].Clone();
            if (i + 1 < frames.Count) kept.DelayMs += frames[i + 1].DelayMs;
            result.Add(kept);
        }
        return result;
    }
}
