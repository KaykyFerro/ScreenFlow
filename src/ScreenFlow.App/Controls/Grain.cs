using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenFlow.App.Controls;

/// <summary>
/// Ruído fino (dithering) por cima do degradê do fundo. O WPF desenha degradês em 8 bits por canal; num degradê escuro e suave, como o
/// azul-noite para o roxo, isso vira faixas visíveis (cada degrau é um nível só). Espalhar 0 a 3 níveis de ruído entre os degraus
/// quebra as faixas e o olho enxerga uma transição contínua. Branco sobre fundo escuro, preto sobre fundo claro.
/// </summary>
internal static class Grain
{
    private const int Size = 256;
    private static ImageBrush? _forDark;
    private static ImageBrush? _forLight;

    /// <summary>O pincel de ruído para um fundo escuro ou claro (um só de cada, congelado).</summary>
    public static Brush For(bool lightBackground) => lightBackground ? _forLight ??= Build(0) : _forDark ??= Build(255);

    /// <summary>O fundo é claro? Média da luminosidade das cores do degradê (ou da cor sólida) do fundo da janela.</summary>
    public static bool IsLight(Brush? background)
    {
        var colors = background switch
        {
            GradientBrush gradient => gradient.GradientStops.Select(stop => stop.Color).ToList(),
            SolidColorBrush solid => [solid.Color],
            _ => [],
        };
        if (colors.Count == 0) return false;
        var luminance = colors.Average(color => 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B);
        return luminance > 140;
    }

    private static ImageBrush Build(byte tone)
    {
        // Pbgra32 (alpha pré-multiplicado): o tom já vem multiplicado pelo alpha. Alpha de 0 a 3 em 255 = 0 a 3 níveis de diferença.
        var random = new Random(20261211);
        var pixels = new byte[Size * Size * 4];
        for (var i = 0; i < Size * Size; i++)
        {
            var alpha = (byte)random.Next(0, 4);
            var value = (byte)(tone == 0 ? 0 : alpha);
            pixels[i * 4] = value;
            pixels[i * 4 + 1] = value;
            pixels[i * 4 + 2] = value;
            pixels[i * 4 + 3] = alpha;
        }
        var bitmap = BitmapSource.Create(Size, Size, 96, 96, PixelFormats.Pbgra32, null, pixels, Size * 4);
        bitmap.Freeze();
        var brush = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, Size, Size),
            Stretch = Stretch.Fill,
        };
        brush.Freeze();
        return brush;
    }
}
