using System.Windows;
using System.Windows.Media;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.8.4) Degradês do fundo sem quinas e sem faixas. Um degradê de três pontos tem "dobras" nos pontos (a velocidade da mudança de cor
/// muda de repente, e o olho vê uma faixa) e, em tons escuros, cada degrau de 8 bits vira uma listra. Aqui o degradê vira dezenas de
/// pontos calculados com uma curva suave (a mudança começa e termina devagar em cada ponto original), e por cima vai um brilho
/// de cantos com a cor do tema, também em dezenas de pontos. O ruído fino (<see cref="Controls.Grain"/>) acaba de espalhar os degraus.
/// Serve a todos os temas: escuro, claro e as 10 cores.
/// </summary>
internal static class SmoothGradient
{
    private const int Steps = 24;

    /// <summary>Suavização de 5ª ordem: 0 e 1 nas pontas, sem inclinação nelas (some a "dobra" entre dois trechos).</summary>
    internal static double Smoother(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * t * (t * (t * 6 - 15) + 10);
    }

    internal static Color Mix(Color a, Color b, double amount)
    {
        var t = Smoother(amount);
        byte Channel(byte x, byte y) => (byte)Math.Clamp(Math.Round(x + (y - x) * t), 0, 255);
        return Color.FromArgb(Channel(a.A, b.A), Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }

    /// <summary>
    /// Refaz um degradê de pontos soltos como um de muitos pontos: entre cada par de pontos originais a cor anda por uma curva suave.
    /// </summary>
    internal static LinearGradientBrush Smooth(GradientBrush original, Point start, Point end)
    {
        var anchors = original.GradientStops.OrderBy(s => s.Offset).ToList();
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end, ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation };
        if (anchors.Count == 0) return brush;
        if (anchors.Count == 1)
        {
            brush.GradientStops.Add(new GradientStop(anchors[0].Color, 0));
            brush.GradientStops.Add(new GradientStop(anchors[0].Color, 1));
            return brush;
        }
        for (var i = 0; i < anchors.Count - 1; i++)
        {
            var from = anchors[i];
            var to = anchors[i + 1];
            for (var step = 0; step < Steps; step++)
            {
                var amount = step / (double)Steps;
                brush.GradientStops.Add(new GradientStop(Mix(from.Color, to.Color, amount), from.Offset + (to.Offset - from.Offset) * amount));
            }
        }
        brush.GradientStops.Add(new GradientStop(anchors[^1].Color, anchors[^1].Offset));
        if (anchors[0].Offset > 0) brush.GradientStops.Insert(0, new GradientStop(anchors[0].Color, 0));
        if (anchors[^1].Offset < 1) brush.GradientStops.Add(new GradientStop(anchors[^1].Color, 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>Uma mancha de cor que some devagar (alfa em curva suave, dezenas de pontos) a partir de um centro.</summary>
    private static RadialGradientBrush Glow(Color color, byte peakAlpha, Point center, double radiusX, double radiusY)
    {
        var brush = new RadialGradientBrush { Center = center, GradientOrigin = center, RadiusX = radiusX, RadiusY = radiusY };
        for (var step = 0; step <= Steps; step++)
        {
            var t = step / (double)Steps;
            var alpha = (byte)Math.Round(peakAlpha * (1 - Smoother(t)));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, color.R, color.G, color.B), t));
        }
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// O brilho do fundo: duas manchas com a cor de destaque do tema (canto de cima à esquerda, forte) e a vizinha (canto de baixo à direita,
    /// fraca). Fica atrás de tudo e na frente do degradê.
    /// </summary>
    internal static Brush WindowGlow(Color accent, Color neighbor, bool dark)
    {
        var group = new DrawingGroup();
        var bounds = new Rect(0, 0, 1, 1);
        group.Children.Add(new GeometryDrawing(Glow(accent, dark ? (byte)0x30 : (byte)0x3A, new Point(0.06, 0.02), 0.85, 0.95), null, new RectangleGeometry(bounds)));
        group.Children.Add(new GeometryDrawing(Glow(neighbor, dark ? (byte)0x22 : (byte)0x2C, new Point(0.98, 1.0), 0.8, 0.9), null, new RectangleGeometry(bounds)));
        group.Freeze();
        var brush = new DrawingBrush(group) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds };
        brush.Freeze();
        return brush;
    }
}
