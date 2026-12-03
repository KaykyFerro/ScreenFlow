using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Windows;

/// <summary>
/// A janela própria do player (o jeito de sempre, sem o modo janela única). Todo o player mora no <see cref="PlayerView"/>;
/// aqui ficam só as coisas de janela: título, tela cheia, grade e fechar.
/// </summary>
public sealed class PlayerWindow : Window
{
    private const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private bool _fullscreen;
    private WindowState _previousState;

    public PlayerWindow(PlayerView view)
    {
        View = view;
        Title = view.Title;
        Width = 1280;
        Height = 760;
        MinWidth = 640;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/screenflow.ico"));
        UseLayoutRounding = true;
        System.Windows.Media.TextOptions.SetTextFormattingMode(this, System.Windows.Media.TextFormattingMode.Ideal);
        Background = System.Windows.Media.Brushes.Black;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Themes/Dark.xaml", UriKind.Relative) });
        SetResourceReference(BackgroundProperty, "VideoBackground");
        SetResourceReference(ForegroundProperty, "VideoText");
        SetResourceReference(FontFamilyProperty, "FontUi");
        Content = view;

        view.TitleChanged += title => Title = title;
        view.FullscreenRequested += ToggleFullscreen;
        // Fechou pelo botão do player, pelo X da janela ou por quem está assistindo: a janela some já e fecha quando a sessão acabar.
        view.ShuttingDown += () => Dispatcher.BeginInvoke(Hide);
        view.Closed += () => Dispatcher.BeginInvoke(() =>
        {
            _closing = true;
            Close();
        });
        SourceInitialized += (_, _) => ThemeManager.ApplyFrame(this);
        Activated += (_, _) =>
        {
            // As teclas (F, M, setas...) são tratadas pelo player: o foco precisa estar nele.
            if (!view.IsKeyboardFocusWithin) view.Focus();
            view.RaiseAudioFocus();
        };
        Loaded += (_, _) => view.Focus();
    }

    private bool _closing;

    public PlayerView View { get; }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing) return;
        // O X da janela: espera o player terminar de fechar de verdade (a janela fecha quando ele avisar).
        e.Cancel = true;
        _ = View.ShutdownAsync();
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _previousState = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal; // necessário para cobrir a barra de tarefas
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _previousState;
        }
        _fullscreen = !_fullscreen;
        View.SetFullscreenState(_fullscreen);
    }

    /// <summary>Traz o player para a frente (e tira do minimizado).</summary>
    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = _fullscreen ? WindowState.Maximized : WindowState.Normal;
        Show();
        Activate();
    }

    /// <summary>(1.5.0) Põe a janela (em estado normal) num retângulo da tela, em pixels físicos, para montar a grade.</summary>
    public void PlaceInGrid(Rect pixels)
    {
        if (_fullscreen) ToggleFullscreen();
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        SetWindowPos(hwnd, IntPtr.Zero, (int)pixels.X, (int)pixels.Y, (int)pixels.Width, (int)pixels.Height, SwpNoZOrder | SwpNoActivate);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
