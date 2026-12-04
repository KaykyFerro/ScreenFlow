using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ScreenFlow.App.Windows;

/// <summary>
/// Janela transparente presa ao player que mostra controles por cima do vídeo desenhado pela GPU (o WPF não desenha por
/// cima de janelas nativas). Não rouba o foco do player e acompanha a posição e o tamanho dele. O player pode ser a
/// janela inteira ou só uma parte da janela do ScreenFlow (modo janela única): a janelinha segue a área do player.
/// </summary>
public sealed class OverlayWindow : Window
{
    private const int GwlExStyle = -20, WsExNoActivate = 0x08000000, WsExToolWindow = 0x00000080;
    private const uint SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private readonly FrameworkElement _anchor;
    private HorizontalAlignment _horizontal;
    private VerticalAlignment _vertical;
    private Thickness _margin;
    private int _lastX = int.MinValue, _lastY = int.MinValue;

    public OverlayWindow(Window owner, FrameworkElement anchor, FrameworkElement content, HorizontalAlignment horizontal, VerticalAlignment vertical, Thickness margin,
        ResourceDictionary? theme = null)
    {
        if (theme is not null) Resources.MergedDictionaries.Add(theme);
        _anchor = anchor;
        _horizontal = horizontal;
        _vertical = vertical;
        _margin = margin;
        Owner = owner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Focusable = false;
        Content = content;
        SetResourceReference(FontFamilyProperty, "FontUi");
        SetResourceReference(ForegroundProperty, "VideoText");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        UseLayoutRounding = true;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLongW(hwnd, GwlExStyle, GetWindowLongW(hwnd, GwlExStyle) | WsExNoActivate | WsExToolWindow);
        };
        SizeChanged += (_, _) => Reposition();
        // (1.7.6) O quadro do player pode mudar de lugar sem mudar de tamanho (a grade da chamada se reorganiza, o chat abre ao
        // lado, uma coluna é arrastada, o quadro vai para a tela cheia): sem seguir o layout, a janelinha ficava onde estava,
        // fora do quadro. Só mexe na janela quando a posição realmente mudou.
        _anchor.LayoutUpdated += OnAnchorLayoutUpdated;
        Closed += (_, _) => _anchor.LayoutUpdated -= OnAnchorLayoutUpdated;
    }

    private void OnAnchorLayoutUpdated(object? sender, EventArgs e)
    {
        if (IsVisible) Reposition();
    }

    /// <summary>Muda o canto em que a janela fica (o quadrinho da câmera muda de canto com um clique).</summary>
    public void SetPlacement(HorizontalAlignment horizontal, VerticalAlignment vertical, Thickness margin)
    {
        _horizontal = horizontal;
        _vertical = vertical;
        _margin = margin;
        _lastX = _lastY = int.MinValue;
        Reposition();
    }

    /// <summary>Recoloca a janela em relação à área do player (em pixels, funciona com qualquer DPI).</summary>
    public void Reposition()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !_anchor.IsLoaded || PresentationSource.FromVisual(_anchor) is null || !GetWindowRect(hwnd, out var self)) return;
        var scale = VisualTreeHelper.GetDpi(_anchor);
        var origin = _anchor.PointToScreen(new Point(0, 0));
        var clientWidth = (int)Math.Round(_anchor.ActualWidth * scale.DpiScaleX);
        var clientHeight = (int)Math.Round(_anchor.ActualHeight * scale.DpiScaleY);
        var width = self.Right - self.Left;
        var height = self.Bottom - self.Top;
        var x = _horizontal switch
        {
            HorizontalAlignment.Left => (int)origin.X + (int)(_margin.Left * scale.DpiScaleX),
            HorizontalAlignment.Right => (int)origin.X + clientWidth - width - (int)(_margin.Right * scale.DpiScaleX),
            _ => (int)origin.X + (clientWidth - width) / 2,
        };
        var y = _vertical switch
        {
            VerticalAlignment.Top => (int)origin.Y + (int)(_margin.Top * scale.DpiScaleY),
            VerticalAlignment.Bottom => (int)origin.Y + clientHeight - height - (int)(_margin.Bottom * scale.DpiScaleY),
            _ => (int)origin.Y + (clientHeight - height) / 2,
        };
        // (1.7.6) Nunca fora do quadro: se a janelinha for maior que ele, fica encostada no canto de cima à esquerda.
        x = Math.Max((int)origin.X, Math.Min(x, (int)origin.X + clientWidth - width));
        y = Math.Max((int)origin.Y, Math.Min(y, (int)origin.Y + clientHeight - height));
        if (x == _lastX && y == _lastY && self.Left == x && self.Top == y) return;
        _lastX = x;
        _lastY = y;
        SetWindowPos(hwnd, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLongW(nint hwnd, int index, int value);
}
