using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenFlow.App.Controls;

/// <summary>
/// (1.5.0) A imagem com o recorte por cima, no criador de figurinhas: arraste dentro do quadro para mover, pelos cantos
/// para mudar o tamanho, ou fora dele para desenhar outro. O que fica fora do recorte escurece; o xadrez de fundo mostra
/// o que é transparente. <see cref="Crop"/> vai de 0 a 1 do tamanho da imagem.
/// </summary>
public sealed class CropBox : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(ImageSource), typeof(CropBox),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CropProperty = DependencyProperty.Register(nameof(Crop), typeof(Rect), typeof(CropBox),
        new FrameworkPropertyMetadata(new Rect(0, 0, 1, 1), FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>O recorte é sempre quadrado (em pixels da imagem).</summary>
    public static readonly DependencyProperty SquareProperty = DependencyProperty.Register(nameof(Square), typeof(bool), typeof(CropBox),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double Handle = 10;
    private const double MinPixels = 8;

    /// <summary>O xadrez que mostra o que é transparente (também atrás da prévia da figurinha pronta).</summary>
    public static Brush Checker { get; } = CreateChecker();
    private static readonly Brush Shade = Freeze(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)));
    private static readonly Pen Outline = Freeze(new Pen(Brushes.White, 1.5));
    private static readonly Pen OutlineShadow = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), 3.5));
    private static readonly Pen Grid = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1));

    private enum DragMode { None, Move, Draw, TopLeft, TopRight, BottomLeft, BottomRight }

    private DragMode _mode;
    private Point _origin;
    private Rect _start;

    public CropBox()
    {
        Focusable = false;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Rect Crop
    {
        get => (Rect)GetValue(CropProperty);
        set => SetValue(CropProperty, value);
    }

    public bool Square
    {
        get => (bool)GetValue(SquareProperty);
        set => SetValue(SquareProperty, value);
    }

    /// <summary>Soltou o mouse com um recorte novo (para montar a figurinha de novo só no fim do arraste).</summary>
    public event EventHandler? CropCommitted;

    /// <summary>Onde a imagem aparece dentro do controle (inteira, sem mudar a proporção, no meio).</summary>
    private Rect ImageRect()
    {
        if (Source is not { } source || source.Width <= 0 || source.Height <= 0 || RenderSize.Width <= 0 || RenderSize.Height <= 0) return Rect.Empty;
        var scale = Math.Min(RenderSize.Width / source.Width, RenderSize.Height / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;
        return new Rect((RenderSize.Width - width) / 2, (RenderSize.Height - height) / 2, width, height);
    }

    private static Rect ToScreen(Rect image, Rect crop) => new(image.X + crop.X * image.Width, image.Y + crop.Y * image.Height, crop.Width * image.Width, crop.Height * image.Height);

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var image = ImageRect();
        if (image.IsEmpty) return;
        drawing.DrawRectangle(Checker, null, image);
        drawing.DrawImage(Source, image);
        var crop = ToScreen(image, Crop);
        // Escurece o que fica de fora.
        drawing.DrawRectangle(Shade, null, new Rect(image.X, image.Y, image.Width, Math.Max(0, crop.Y - image.Y)));
        drawing.DrawRectangle(Shade, null, new Rect(image.X, crop.Bottom, image.Width, Math.Max(0, image.Bottom - crop.Bottom)));
        drawing.DrawRectangle(Shade, null, new Rect(image.X, crop.Y, Math.Max(0, crop.X - image.X), crop.Height));
        drawing.DrawRectangle(Shade, null, new Rect(crop.Right, crop.Y, Math.Max(0, image.Right - crop.Right), crop.Height));
        // Linhas dos terços, para enquadrar.
        for (var i = 1; i < 3; i++)
        {
            drawing.DrawLine(Grid, new Point(crop.X + crop.Width * i / 3, crop.Y), new Point(crop.X + crop.Width * i / 3, crop.Bottom));
            drawing.DrawLine(Grid, new Point(crop.X, crop.Y + crop.Height * i / 3), new Point(crop.Right, crop.Y + crop.Height * i / 3));
        }
        drawing.DrawRectangle(null, OutlineShadow, crop);
        drawing.DrawRectangle(null, Outline, crop);
        foreach (var corner in new[] { crop.TopLeft, crop.TopRight, crop.BottomLeft, crop.BottomRight })
        {
            var box = new Rect(corner.X - Handle / 2, corner.Y - Handle / 2, Handle, Handle);
            drawing.DrawRectangle(Brushes.White, OutlineShadow, box);
        }
    }

    private DragMode HitTest(Point point)
    {
        var image = ImageRect();
        if (image.IsEmpty) return DragMode.None;
        var crop = ToScreen(image, Crop);
        bool Near(Point corner) => Math.Abs(point.X - corner.X) <= Handle && Math.Abs(point.Y - corner.Y) <= Handle;
        if (Near(crop.TopLeft)) return DragMode.TopLeft;
        if (Near(crop.TopRight)) return DragMode.TopRight;
        if (Near(crop.BottomLeft)) return DragMode.BottomLeft;
        if (Near(crop.BottomRight)) return DragMode.BottomRight;
        if (crop.Contains(point)) return DragMode.Move;
        return image.Contains(point) ? DragMode.Draw : DragMode.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (_mode == DragMode.None)
        {
            Cursor = HitTest(point) switch
            {
                DragMode.TopLeft or DragMode.BottomRight => Cursors.SizeNWSE,
                DragMode.TopRight or DragMode.BottomLeft => Cursors.SizeNESW,
                DragMode.Move => Cursors.SizeAll,
                DragMode.Draw => Cursors.Cross,
                _ => null,
            };
            return;
        }
        var image = ImageRect();
        if (image.IsEmpty) return;
        var dx = (point.X - _origin.X) / image.Width;
        var dy = (point.Y - _origin.Y) / image.Height;
        var crop = _mode switch
        {
            DragMode.Move => new Rect(Math.Clamp(_start.X + dx, 0, 1 - _start.Width), Math.Clamp(_start.Y + dy, 0, 1 - _start.Height), _start.Width, _start.Height),
            DragMode.Draw => FromCorners(new Point(_start.X, _start.Y), new Point(_start.X + dx, _start.Y + dy)),
            DragMode.TopLeft => FromCorners(_start.BottomRight, new Point(_start.Left + dx, _start.Top + dy)),
            DragMode.TopRight => FromCorners(_start.BottomLeft, new Point(_start.Right + dx, _start.Top + dy)),
            DragMode.BottomLeft => FromCorners(_start.TopRight, new Point(_start.Left + dx, _start.Bottom + dy)),
            _ => FromCorners(_start.TopLeft, new Point(_start.Right + dx, _start.Bottom + dy)),
        };
        Crop = crop;
    }

    /// <summary>O recorte entre um canto fixo e o ponto arrastado, dentro da imagem (e quadrado, se pedir).</summary>
    private Rect FromCorners(Point anchor, Point moving)
    {
        moving = new Point(Math.Clamp(moving.X, 0, 1), Math.Clamp(moving.Y, 0, 1));
        var minWidth = Source is { Width: > 0 } source ? MinPixels / source.Width : 0.02;
        var minHeight = Source is { Height: > 0 } other ? MinPixels / other.Height : 0.02;
        var width = Math.Max(minWidth, Math.Abs(moving.X - anchor.X));
        var height = Math.Max(minHeight, Math.Abs(moving.Y - anchor.Y));
        if (Square && Source is { Width: > 0, Height: > 0 } image)
        {
            // Quadrado em pixels: o lado é o menor dos dois arrastes, sem sair da imagem.
            var ratio = image.Width / image.Height; // altura (0-1) = largura (0-1) × ratio
            var side = Math.Min(width * image.Width, height * image.Height);
            var roomX = moving.X >= anchor.X ? 1 - anchor.X : anchor.X;
            var roomY = moving.Y >= anchor.Y ? 1 - anchor.Y : anchor.Y;
            side = Math.Min(side, Math.Min(roomX * image.Width, roomY * image.Height));
            side = Math.Max(side, MinPixels);
            width = side / image.Width;
            height = width * ratio;
        }
        var x = moving.X >= anchor.X ? anchor.X : anchor.X - width;
        var y = moving.Y >= anchor.Y ? anchor.Y : anchor.Y - height;
        x = Math.Clamp(x, 0, Math.Max(0, 1 - width));
        y = Math.Clamp(y, 0, Math.Max(0, 1 - height));
        return new Rect(x, y, Math.Min(width, 1), Math.Min(height, 1));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var point = e.GetPosition(this);
        _mode = HitTest(point);
        if (_mode == DragMode.None) return;
        var image = ImageRect();
        _origin = point;
        _start = Crop;
        if (_mode == DragMode.Draw)
        {
            // Começa um recorte novo no ponto clicado.
            _start = new Rect((point.X - image.X) / image.Width, (point.Y - image.Y) / image.Height, 0, 0);
        }
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_mode == DragMode.None) return;
        _mode = DragMode.None;
        ReleaseMouseCapture();
        e.Handled = true;
        CropCommitted?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_mode == DragMode.None) return;
        _mode = DragMode.None;
        CropCommitted?.Invoke(this, EventArgs.Empty);
    }

    private static Brush CreateChecker()
    {
        var light = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xD0));
        var dark = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA6));
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(light, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        group.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        group.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(8, 8, 8, 8))));
        var brush = new DrawingBrush(group) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
