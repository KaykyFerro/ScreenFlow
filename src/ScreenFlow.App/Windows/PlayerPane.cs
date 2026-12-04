using System.Windows;
using System.Windows.Controls;
using ScreenFlow.Core.Media;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.6.0) A área do player dentro da janela do ScreenFlow, no modo janela única. Uma transmissão ocupa tudo; várias
/// ficam em grade, cada uma numa célula do mesmo tamanho (a mesma conta das janelas em grade).
/// (1.7.0) Na chamada, a grade também leva os quadrinhos de voz (quem está na sala) e um quadro pode ficar em foco: ele
/// ocupa a área grande e os outros viram uma fileira estreita ao lado.
/// </summary>
public sealed class PlayerPane : Panel
{
    /// <summary>Espaço entre os quadros (só quando há mais de um).</summary>
    private const double Gap = 5;

    private UIElement? _focused;

    /// <summary>Quantos players (transmissões) estão aqui; os quadrinhos de voz não contam.</summary>
    public int Count => Children.OfType<PlayerView>().Count();

    /// <summary>Todos os quadros: players e quadrinhos de voz.</summary>
    public int TileCount => Children.Count;

    public IEnumerable<PlayerView> Views => Children.OfType<PlayerView>();

    /// <summary>O quadro em foco (null: grade igual para todos).</summary>
    public UIElement? Focused
    {
        get => _focused;
        set
        {
            if (ReferenceEquals(_focused, value)) return;
            _focused = value;
            InvalidateMeasure();
            FocusChanged?.Invoke();
        }
    }

    public event Action? FocusChanged;

    public void Add(PlayerView view)
    {
        if (Children.Contains(view)) return;
        view.Embedded = true;
        // (1.7.1) As transmissões vêm primeiro na grade (como na prévia), antes dos quadros de quem só está na voz.
        Children.Insert(Children.OfType<PlayerView>().Count(), view);
    }

    public void Remove(PlayerView view)
    {
        Children.Remove(view);
        if (ReferenceEquals(_focused, view)) Focused = null;
    }

    /// <summary>Um quadrinho de voz (alguém da sala).</summary>
    public void AddTile(UIElement tile)
    {
        if (!Children.Contains(tile)) Children.Add(tile);
    }

    public void RemoveTile(UIElement tile)
    {
        Children.Remove(tile);
        if (ReferenceEquals(_focused, tile)) Focused = null;
    }

    protected override Size MeasureOverride(Size available)
    {
        // Cada quadro ocupa a própria célula; o painel ocupa todo o espaço que recebe.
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

    private List<Rect> Cells(Size size)
    {
        var count = InternalChildren.Count;
        var width = Math.Floor(size.Width);
        var height = Math.Floor(size.Height);
        var cells = new List<Rect>(count);
        if (count == 0 || width < 1 || height < 1) return cells;
        var focusIndex = _focused is null ? -1 : InternalChildren.IndexOf(_focused);

        if (focusIndex >= 0 && count > 1)
        {
            // Foco: o quadro escolhido na área grande e os outros numa fileira à direita.
            var strip = Math.Clamp(Math.Floor(width * 0.2), 130, 240);
            if (width < strip * 2.2) strip = Math.Floor(width / 3);
            var main = new Rect(0, 0, Math.Max(0, width - strip), height);
            var others = count - 1;
            var each = Math.Floor(height / others);
            var next = 0;
            for (var i = 0; i < count; i++)
            {
                if (i == focusIndex) cells.Add(Inset(main));
                else cells.Add(Inset(new Rect(main.Width, next++ * each, strip, each)));
            }
            return cells;
        }

        foreach (var cell in GridLayout.Cells(count, (int)width, (int)height))
            cells.Add(count > 1 ? Inset(new Rect(cell.X, cell.Y, cell.Width, cell.Height)) : new Rect(cell.X, cell.Y, cell.Width, cell.Height));
        return cells;
    }

    private static Rect Inset(Rect rect)
        => rect.Width > Gap * 4 && rect.Height > Gap * 4 ? new Rect(rect.X + Gap / 2, rect.Y + Gap / 2, rect.Width - Gap, rect.Height - Gap) : rect;
}
