using System.Windows;
using System.Windows.Controls;
using ScreenFlow.Core.Media;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.6.0) A área do player dentro da janela do ScreenFlow, no modo janela única. Uma transmissão ocupa tudo; várias
/// ficam em grade, cada uma numa célula do mesmo tamanho (a mesma conta das janelas em grade).
/// </summary>
public sealed class PlayerPane : Panel
{
    public int Count => Children.Count;

    public IEnumerable<PlayerView> Views => Children.OfType<PlayerView>();

    public void Add(PlayerView view)
    {
        if (Children.Contains(view)) return;
        view.Embedded = true;
        Children.Add(view);
    }

    public void Remove(PlayerView view) => Children.Remove(view);

    protected override Size MeasureOverride(Size available)
    {
        // Cada player ocupa a própria célula; o painel ocupa todo o espaço que recebe.
        var size = new Size(double.IsInfinity(available.Width) ? 0 : available.Width, double.IsInfinity(available.Height) ? 0 : available.Height);
        var cells = Cells(size);
        for (var i = 0; i < InternalChildren.Count; i++)
            InternalChildren[i].Measure(i < cells.Count ? new Size(cells[i].Width, cells[i].Height) : new Size(0, 0));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cells = Cells(finalSize);
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            if (i < cells.Count) InternalChildren[i].Arrange(new Rect(cells[i].X, cells[i].Y, cells[i].Width, cells[i].Height));
            else InternalChildren[i].Arrange(new Rect(0, 0, 0, 0));
        }
        return finalSize;
    }

    private IReadOnlyList<PixelRect> Cells(Size size)
        => GridLayout.Cells(InternalChildren.Count, (int)Math.Floor(size.Width), (int)Math.Floor(size.Height));
}
