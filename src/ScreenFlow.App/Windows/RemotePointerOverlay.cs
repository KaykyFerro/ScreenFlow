using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScreenFlow.Core.Control;
using ScreenFlow.Infrastructure.Control;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.7.5) As setas de quem controla o mouse do PC de quem transmite: cada pessoa ganha a sua (cor sorteada e o nome do lado),
/// desenhada por cima da tela, no lugar de mexer no ponteiro de quem transmite. As janelinhas não pegam clique nem foco (o
/// clique passa direto para o que está embaixo) e ficam na tela, então aparecem também na transmissão do monitor.
/// </summary>
public sealed class RemotePointerOverlay : IDisposable
{
    private readonly RemoteControlHost _host;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<Guid, PointerWindow> _windows = [];
    private long _seen = -1;

    public RemotePointerOverlay(RemoteControlHost host)
    {
        _host = host;
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => Update();
        _timer.Start();
    }

    /// <summary>Quantas setas estão na tela agora.</summary>
    public int Count => _windows.Count;

    private void Update()
    {
        var version = _host.PointerVersion;
        if (version == _seen) return;
        _seen = version;
        var pointers = _host.Pointers;
        var present = pointers.Select(p => p.ViewerId).ToHashSet();
        foreach (var id in _windows.Keys.Where(id => !present.Contains(id)).ToList())
        {
            _windows[id].Close();
            _windows.Remove(id);
        }
        if (pointers.Count == 0) return;
        ScreenRect screen;
        try { screen = ScreenAreas.VirtualScreen(); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return; }
        if (screen.IsEmpty) return;
        foreach (var pointer in pointers)
        {
            if (!_windows.TryGetValue(pointer.ViewerId, out var window))
            {
                window = new PointerWindow(pointer.Name, pointer.Color);
                _windows[pointer.ViewerId] = window;
            }
            // O mesmo cálculo do Windows para o pixel de uma posição de 0 a 65535.
            var x = screen.X + (int)(pointer.X * (long)screen.Width / 65536);
            var y = screen.Y + (int)(pointer.Y * (long)screen.Height / 65536);
            window.MoveTo(x, y, pointer.Holding);
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        foreach (var window in _windows.Values) window.Close();
        _windows.Clear();
    }

    private sealed class PointerWindow : Window
    {
        private const int GwlExStyle = -20, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000, WsExLayered = 0x80000;
        private static readonly nint HwndTopmost = -1;
        private const uint SwpNoSize = 1, SwpNoActivate = 0x10, SwpShowWindow = 0x40;
        private readonly ScaleTransform _scale = new(1, 1);
        private int _x = int.MinValue, _y = int.MinValue;
        private bool _holding;

        public PointerWindow(string name, uint argb)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            IsHitTestVisible = false;
            UseLayoutRounding = true;
            var color = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            var fill = new SolidColorBrush(color);
            fill.Freeze();
            // A seta clássica: a ponta fica no canto de cima à esquerda da janelinha (é onde está a posição).
            var arrow = new Polygon
            {
                Points = [new Point(0, 0), new Point(0, 17), new Point(4.2, 13.2), new Point(7.2, 20), new Point(10, 18.8), new Point(7.1, 12.2), new Point(12.4, 12.2)],
                Fill = fill, Stroke = Brushes.White, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 5, ShadowDepth = 1, Opacity = 0.55 },
            };
            var dark = (color.R * 299 + color.G * 587 + color.B * 114) / 1000 > 150;
            var label = new Border
            {
                Background = fill, CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 1.5, 7, 2.5), Margin = new Thickness(13, 15, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                BorderBrush = Brushes.White, BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = name, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180,
                    Foreground = dark ? new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x20)) : Brushes.White,
                },
            };
            var grid = new Grid { Margin = new Thickness(4), RenderTransform = _scale, RenderTransformOrigin = new Point(0, 0) };
            grid.Children.Add(label);
            grid.Children.Add(arrow);
            Content = grid;
            SourceInitialized += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                SetWindowLongW(hwnd, GwlExStyle, GetWindowLongW(hwnd, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExLayered);
            };
            Show();
        }

        /// <summary>A ponta da seta vai para o pixel (x, y) da tela.</summary>
        public void MoveTo(int x, int y, bool holding)
        {
            if (holding != _holding)
            {
                _holding = holding;
                // Segurando um botão (clicando ou arrastando): a seta fica um pouco maior.
                _scale.ScaleX = _scale.ScaleY = holding ? 1.18 : 1;
            }
            if (x == _x && y == _y) return;
            _x = x;
            _y = y;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == 0) return;
            // A margem de 4 px da grade fica para fora da ponta.
            var scale = VisualTreeHelper.GetDpi(this);
            SetWindowPos(hwnd, HwndTopmost, x - (int)Math.Round(4 * scale.DpiScaleX), y - (int)Math.Round(4 * scale.DpiScaleY), 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
        }

        [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLongW(nint hwnd, int index, int value);
    }
}
