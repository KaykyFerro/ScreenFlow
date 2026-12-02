using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.5.0) Figurinhas de exemplo para as capturas do CI e o modo de exemplo, desenhadas aqui mesmo (nenhum arquivo de
/// fora): selos com texto (estáticos), um coração batendo (animado) e uma buzina com som de verdade (animada, com som).
/// Cada uma passa pelo mesmo montador das figurinhas que as pessoas criam.
/// </summary>
public static partial class DemoData
{
    private const int StickerCanvas = 320;
    private static readonly Dictionary<string, byte[]> DemoStickerCache = [];

    /// <summary>Um selo com texto, inclinado, com o degradê escolhido (estático, fundo transparente).</summary>
    public static byte[] StickerBadge(string text, Color from, Color to, double angle)
        => Cached($"selo:{text}", () => Build([Draw(dc => DrawBadge(dc, text, from, to, angle, 1))], null));

    /// <summary>Um coração batendo duas vezes e descansando (16 quadros, sem som).</summary>
    public static byte[] StickerHeart() => Cached("coracao", () =>
    {
        var frames = new List<BgraFrame>();
        for (var i = 0; i < 16; i++)
        {
            var t = i / 16.0;
            var beat = Math.Max(0, Math.Sin(t * Math.PI * 4)) * (t < 0.5 ? 1 : 0);
            frames.Add(Draw(dc => DrawHeart(dc, 1 + 0.14 * beat, i), 70));
        }
        return Build(frames, null);
    });

    /// <summary>Uma buzina de festa com as ondas do som saindo (12 quadros) e um "fom-fom" de verdade (1,2 s, em Opus).</summary>
    public static byte[] StickerHorn() => Cached("buzina", () =>
    {
        var frames = new List<BgraFrame>();
        for (var i = 0; i < 12; i++) frames.Add(Draw(dc => DrawHorn(dc, i / 12.0), 90));
        byte[]? audio = null;
        try { audio = StickerSound.Encode(HornSound()); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Sem o Opus do FFmpeg, a figurinha de exemplo vai sem som (nunca finge que tem).
            Log.Warn($"Figurinha de exemplo sem som: {exception.Message}");
        }
        return Build(frames, audio);
    });

    /// <summary>
    /// Enche a biblioteca de exemplo (numa pasta temporária no modo de exemplo): dois pacotes, favoritas e recentes, para o
    /// painel das figurinhas ter o que mostrar. Não faz nada se já tiver pacotes.
    /// </summary>
    public static void FillStickerLibrary(StickerLibrary library)
    {
        if (library.Packs.Count > 0) return;
        var ana = new Guid("0d6f3a52-8b1e-4c9a-a7f2-5e3b9c1d2f42");
        var reactions = library.CreatePack("Reações", "Ana Lu", ana);
        var match = library.CreatePack("Campeonato", "PC da Sala", Guid.Empty);
        if (reactions is null || match is null) return;
        var badges = new (string Text, Color From, Color To, double Angle, string[] Tags)[]
        {
            ("GG", Color.FromRgb(0x7C, 0x5C, 0xFF), Color.FromRgb(0xE2, 0x55, 0xA1), -8, ["vitória", "jogo"]),
            ("BOA!", Color.FromRgb(0x22, 0xC5, 0x5E), Color.FromRgb(0x0E, 0xA5, 0xE9), 6, ["parabéns"]),
            ("KKKK", Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xEF, 0x44, 0x44), -5, ["risada", "rir"]),
            ("F", Color.FromRgb(0x47, 0x55, 0x69), Color.FromRgb(0x1E, 0x29, 0x3B), 0, ["luto", "perdemos"]),
            ("AFK", Color.FromRgb(0x06, 0xB6, 0xD4), Color.FromRgb(0x63, 0x66, 0xF1), 4, ["ausente", "já volto"]),
            ("OPA", Color.FromRgb(0xEC, 0x48, 0x99), Color.FromRgb(0xF9, 0x73, 0x16), -10, ["oi"]),
        };
        foreach (var badge in badges)
            library.Add(StickerBadge(badge.Text, badge.From, badge.To, badge.Angle), badge.Text.TrimEnd('!'), badge.Tags, reactions.Id);
        var heart = library.Add(StickerHeart(), "coração batendo", ["amor", "valeu"], reactions.Id);
        var horn = library.Add(StickerHorn(), "buzina da vitória", ["festa", "som"], match.Id);
        var gg = library.Add(StickerBadge("GG", badges[0].From, badges[0].To, badges[0].Angle), "GG", null, match.Id);
        library.Add(StickerBadge("BOA!", badges[1].From, badges[1].To, badges[1].Angle), "BOA", null, match.Id);
        if (heart is not null) library.SetFavorite(heart.Id, true);
        if (horn is not null) library.SetFavorite(horn.Id, true);
        foreach (var used in new[] { gg, heart, horn })
            if (used is not null) library.MarkUsed(used.Id);
    }

    /// <summary>Uma animação de exemplo para o criador (uma bola quicando num fundo de uma cor só), gravada num GIF temporário.</summary>
    public static string StickerSourceGif()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ScreenFlow-capturas");
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, "bola quicando.gif");
        var encoder = new GifBitmapEncoder();
        for (var i = 0; i < 12; i++)
        {
            var t = i / 12.0;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x9E, 0xD8, 0xF5)), null, new Rect(0, 0, 480, 360));
                var height = Math.Abs(Math.Sin(t * Math.PI));
                var y = 290 - height * 190;
                var squash = height < 0.15 ? 1.25 - height : 1;
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)), null, new Point(240, 318), 46 - height * 20, 9);
                dc.DrawEllipse(new RadialGradientBrush(Color.FromRgb(0xFF, 0xB3, 0x47), Color.FromRgb(0xE8, 0x5D, 0x04)) { GradientOrigin = new Point(0.35, 0.3) },
                    new Pen(Brushes.White, 4), new Point(240, y), 44 * squash, 44 / squash);
            }
            var bitmap = new RenderTargetBitmap(480, 360, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
        }
        using (var file = File.Create(path)) encoder.Save(file);
        return path;
    }

    // ───────────────────────── Por dentro ─────────────────────────

    private static byte[] Cached(string key, Func<byte[]> build)
    {
        lock (DemoStickerCache)
        {
            if (!DemoStickerCache.TryGetValue(key, out var data)) DemoStickerCache[key] = data = build();
            return data;
        }
    }

    private static byte[] Build(IReadOnlyList<BgraFrame> frames, byte[]? audio)
        => StickerBuilder.Build(frames, StickerLimits.DefaultMaxKb * 1024, loops: 0, audio, audioDelayMs: 0).Data;

    /// <summary>Desenha um quadro de 320×320 com fundo transparente.</summary>
    private static BgraFrame Draw(Action<DrawingContext> paint, int delayMs = 0)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) paint(dc);
        var bitmap = new RenderTargetBitmap(StickerCanvas, StickerCanvas, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var frame = StickerImaging.ToFrame(bitmap);
        frame.DelayMs = delayMs;
        return frame;
    }

    private static void DrawBadge(DrawingContext dc, string text, Color from, Color to, double angle, double scale)
    {
        var center = new Point(StickerCanvas / 2.0, StickerCanvas / 2.0);
        dc.PushTransform(new RotateTransform(angle, center.X, center.Y));
        dc.PushTransform(new ScaleTransform(scale, scale, center.X, center.Y));
        var box = new Rect(26, 70, StickerCanvas - 52, StickerCanvas - 140);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)), null, new Rect(box.X + 6, box.Y + 10, box.Width, box.Height), 46, 46);
        dc.DrawRoundedRectangle(new LinearGradientBrush(from, to, 35), new Pen(Brushes.White, 12), box, 46, 46);
        var size = text.Length <= 2 ? 132 : text.Length <= 3 ? 104 : 80;
        var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("pt-BR"), FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Black, FontStretches.Normal), size, Brushes.White, 1.0);
        var origin = new Point(center.X - formatted.Width / 2, center.Y - formatted.Height / 2);
        var geometry = formatted.BuildGeometry(origin);
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), 10) { LineJoin = PenLineJoin.Round }, geometry);
        dc.DrawGeometry(Brushes.White, null, geometry);
        dc.Pop();
        dc.Pop();
    }

    private static readonly Geometry HeartShape = Geometry.Parse(
        "M 160,282 C 52,206 26,138 58,96 C 90,54 140,62 160,104 C 180,62 230,54 262,96 C 294,138 268,206 160,282 Z");

    private static void DrawHeart(DrawingContext dc, double scale, int frame)
    {
        dc.PushTransform(new ScaleTransform(scale, scale, 160, 170));
        dc.DrawGeometry(new LinearGradientBrush(Color.FromRgb(0xFF, 0x5C, 0x8A), Color.FromRgb(0xE1, 0x1D, 0x48), 90),
            new Pen(Brushes.White, 12) { LineJoin = PenLineJoin.Round }, HeartShape);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), null, new Point(108, 118), 18, 12);
        dc.Pop();
        // Brilhos piscando em volta.
        var sparkles = new[] { new Point(58, 52), new Point(270, 60), new Point(282, 220), new Point(40, 210) };
        for (var i = 0; i < sparkles.Length; i++)
        {
            var phase = (frame + i * 4) % 16 / 16.0;
            var size = 6 + 10 * Math.Abs(Math.Sin(phase * Math.PI));
            DrawSparkle(dc, sparkles[i], size, Color.FromRgb(0xFF, 0xD1, 0x66));
        }
    }

    private static void DrawSparkle(DrawingContext dc, Point at, double size, Color color)
    {
        var figure = new PathFigure { StartPoint = new Point(at.X, at.Y - size), IsClosed = true };
        figure.Segments.Add(new QuadraticBezierSegment(at, new Point(at.X + size, at.Y), true));
        figure.Segments.Add(new QuadraticBezierSegment(at, new Point(at.X, at.Y + size), true));
        figure.Segments.Add(new QuadraticBezierSegment(at, new Point(at.X - size, at.Y), true));
        figure.Segments.Add(new QuadraticBezierSegment(at, new Point(at.X, at.Y - size), true));
        dc.DrawGeometry(new SolidColorBrush(color), new Pen(Brushes.White, 2), new PathGeometry([figure]));
    }

    private static void DrawHorn(DrawingContext dc, double t)
    {
        var wobble = Math.Sin(t * Math.PI * 2) * 4;
        dc.PushTransform(new RotateTransform(-14 + wobble, 130, 190));
        // O corpo listrado e a boca da buzina.
        var body = Geometry.Parse("M 40,170 L 196,138 L 196,242 L 40,210 Z");
        dc.DrawGeometry(new LinearGradientBrush(Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0x6D, 0x28, 0xD9), 90),
            new Pen(Brushes.White, 10) { LineJoin = PenLineJoin.Round }, body);
        for (var i = 0; i < 3; i++)
        {
            var x = 82 + i * 38;
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)), 12), new Point(x, 162 - i * 8), new Point(x, 218 + i * 8));
        }
        dc.DrawEllipse(new LinearGradientBrush(Color.FromRgb(0xFA, 0xCC, 0x15), Color.FromRgb(0xF5, 0x9E, 0x0B), 90),
            new Pen(Brushes.White, 10), new Point(204, 190), 30, 64);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0xEC, 0x48, 0x99)), new Pen(Brushes.White, 8), new Rect(14, 172, 34, 36), 10, 10);
        dc.Pop();
        // As ondas do som saindo, uma atrás da outra.
        for (var i = 0; i < 3; i++)
        {
            var phase = (t + i / 3.0) % 1;
            var radius = 40 + phase * 70;
            var alpha = (byte)Math.Round(255 * (1 - phase));
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF)), 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var outline = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 0.55), 0x6D, 0x28, 0xD9)), 15) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var arc = Arc(new Point(222, 150), radius, -40, 40);
            dc.DrawGeometry(null, outline, arc);
            dc.DrawGeometry(null, pen, arc);
        }
    }

    private static PathGeometry Arc(Point center, double radius, double fromDegrees, double toDegrees)
    {
        Point At(double degrees) => new(center.X + radius * Math.Cos(degrees * Math.PI / 180), center.Y + radius * Math.Sin(degrees * Math.PI / 180));
        var figure = new PathFigure { StartPoint = At(fromDegrees) };
        figure.Segments.Add(new ArcSegment(At(toDegrees), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        return new PathGeometry([figure]);
    }

    /// <summary>"Fom-fom": dois toques de buzina (um acorde com harmônicos e um envelope), 1,2 s em 48 kHz.</summary>
    private static float[] HornSound()
    {
        const int rate = VoiceNote.SampleRate;
        var samples = new float[rate * 12 / 10];
        void Honk(double start, double length)
        {
            var first = (int)(start * rate);
            var count = (int)(length * rate);
            for (var n = 0; n < count && first + n < samples.Length; n++)
            {
                var time = n / (double)rate;
                var envelope = Math.Min(1, time / 0.02) * Math.Min(1, (length - time) / 0.06);
                double value = 0;
                foreach (var pitch in new[] { 349.2, 440.0 })
                    for (var harmonic = 1; harmonic <= 5; harmonic++)
                        value += Math.Sin(2 * Math.PI * pitch * harmonic * time) / (harmonic * 1.6);
                samples[first + n] += (float)(0.16 * envelope * value);
            }
        }
        Honk(0.05, 0.42);
        Honk(0.62, 0.5);
        return samples;
    }
}
