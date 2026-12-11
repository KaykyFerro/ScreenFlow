using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.App.Windows;

/// <summary>
/// Uma pessoa que está assistindo: o nome e a foto do perfil (null: aparece a inicial). (1.7.6) <paramref name="Link"/> é a
/// conexão dela: com perda de pacotes ou ping acima de 100 ms, a perda aparece embaixo da foto.
/// </summary>
public sealed record LiveViewer(string Name, ImageSource? Photo, Guid Key, Core.Media.LinkQuality Link = default);

/// <summary>
/// (1.6.0) O aviso "AO VIVO" e as fotos de quem está assistindo, quase transparentes, por cima de tudo na tela de quem
/// transmite. A janela não pega cliques (o mouse passa direto), não rouba o foco e é excluída da captura do Windows:
/// quem assiste não vê o aviso, e ele não aparece na própria transmissão. Se o Windows não permitir excluir da captura
/// (Windows 10 anterior à versão 2004), a janela não é mostrada, para as fotos não irem parar na transmissão.
/// </summary>
public sealed class LiveOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    public const int MaxFaces = 8;
    public const double PillOpacity = 0.62;
    public const double FaceOpacity = 0.42;

    private readonly StackPanel _stack = new() { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _count = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly StackPanel _faces = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
    private DisplayMonitor? _monitor;
    private bool _excluded;

    public LiveOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Focusable = false;
        IsHitTestVisible = false;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        SetResourceReference(FontFamilyProperty, "FontUi");

        var dot = new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x6D)), VerticalAlignment = VerticalAlignment.Center };
        var live = new TextBlock { Text = "AO VIVO", FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        _count.Foreground = Brushes.White;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(live);
        row.Children.Add(_count);
        var pill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0B, 0x10, 0x22)),
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(13, 6, 13, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Opacity = PillOpacity,
            Child = row,
        };
        _stack.Margin = new Thickness(6);
        _stack.Children.Add(pill);
        _stack.Children.Add(_faces);
        Content = _stack;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLongW(hwnd, GwlExStyle, GetWindowLongW(hwnd, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate);
            // O aviso nunca pode entrar na transmissão: sem como excluir da captura, a janela não aparece.
            _excluded = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
            if (!_excluded) Log.Warn("O Windows não deixou excluir o aviso AO VIVO da captura; ele não será mostrado.");
        };
        SizeChanged += (_, _) => Place();
    }

    /// <summary>O monitor onde o aviso fica (o canto de cima, à direita). Null: o principal.</summary>
    public void SetMonitor(DisplayMonitor? monitor)
    {
        _monitor = monitor;
        Place();
    }

    /// <summary>Atualiza o contador e as fotos (até <see cref="MaxFaces"/>, e um "+N" com o resto).</summary>
    public void SetViewers(IReadOnlyList<LiveViewer> viewers)
    {
        _count.Text = viewers.Count switch { 0 => "ninguém ainda", 1 => "1 pessoa", var n => $"{n} pessoas" };
        _faces.Children.Clear();
        _faces.Visibility = viewers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var viewer in viewers.Take(MaxFaces))
        {
            var face = new AvatarView
            {
                Width = 40,
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Center,
                Colors = AvatarColors.For(viewer.Key),
                Initial = AvatarColors.Initial(viewer.Name),
                Photo = viewer.Photo,
                ToolTip = null,
                Opacity = FaceOpacity,
            };
            System.Windows.Documents.TextElement.SetFontSize(face, 17);
            var column = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            column.Children.Add(face);
            // (1.7.6) Quem está perdendo pacotes (ou com o ping acima de 100 ms) mostra a perda embaixo da foto: amarelo, ou vermelho se for grave.
            if (viewer.Link.Poor)
            {
                var color = viewer.Link.Severe ? Color.FromRgb(0xFF, 0x4D, 0x6D) : Color.FromRgb(0xFF, 0xC8, 0x4A);
                column.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x0B, 0x10, 0x22)),
                    BorderBrush = new SolidColorBrush(color),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(6, 1, 6, 2),
                    Margin = new Thickness(0, 4, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = PillOpacity + 0.2,
                    Child = new TextBlock { Text = viewer.Link.Describe(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(color) },
                });
            }
            _faces.Children.Add(column);
        }
        if (viewers.Count > MaxFaces)
        {
            var more = new Border
            {
                Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Margin = new Thickness(6, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0B, 0x10, 0x22)),
                Child = new TextBlock { Text = $"+{viewers.Count - MaxFaces}", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            _faces.Children.Add(more);
        }
    }

    /// <summary>Mostra o aviso (só se o Windows deixou tirar ele da captura).</summary>
    public void Present()
    {
        if (!IsVisible) Show();
        Visibility = _excluded ? Visibility.Visible : Visibility.Hidden;
        Place();
    }

    public void Dismiss()
    {
        try { Close(); }
        catch (InvalidOperationException) { /* já fechou */ }
    }

    /// <summary>Canto de cima, à direita, do monitor (em pixels da tela, com 24 px de folga).</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !GetWindowRect(hwnd, out var self)) return;
        var monitor = _monitor ?? AppServices.PrimaryMonitor();
        if (monitor is null) return;
        var width = self.Right - self.Left;
        var x = monitor.X + monitor.Width - width - 24;
        var y = monitor.Y + 24;
        SetWindowPos(hwnd, 0, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>
    /// O monitor da captura: o próprio monitor quando a captura é de um monitor, o monitor onde a janela está quando é
    /// de uma janela, e o principal nos outros casos (câmera).
    /// </summary>
    public static DisplayMonitor? MonitorFor(CaptureTarget target, IReadOnlyList<DisplayMonitor> monitors)
    {
        if (target.Kind == CaptureKind.Monitor) return (MonitorLayout.IsAll(target.Id) ? null : monitors.FirstOrDefault(m => m.DeviceName == target.Id)) ?? monitors.FirstOrDefault(m => m.IsPrimary);
        if (target.Kind == CaptureKind.Window && target.Handle != 0)
        {
            var handle = MonitorFromWindow(target.Handle, 2); // MONITOR_DEFAULTTONEAREST
            if (handle != 0 && monitors.FirstOrDefault(m => m.Handle == handle) is { } found) return found;
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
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

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
}
