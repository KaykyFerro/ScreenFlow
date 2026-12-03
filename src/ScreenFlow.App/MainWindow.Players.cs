using System.Windows;
using System.Windows.Shell;
using ScreenFlow.App.Windows;

namespace ScreenFlow.App;

/// <summary>(1.6.0) Modo janela única: os players moram dentro da janela do ScreenFlow, sem outras janelas.</summary>
public partial class MainWindow
{
    private bool _playerFullscreen;
    private WindowState _playerPreviousState;
    private GridLength _playerPreviousSidebar;
    private double _playerPreviousCaption;
    private double _playerPreviousBorder;

    /// <summary>Quantos players estão dentro da janela (visíveis ou não).</summary>
    public int EmbeddedPlayerCount => PlayerPaneHost.Count;

    /// <summary>Põe o player dentro da janela e mostra. Quando ele fecha sozinho (sessão acabou, "Sair"), sai daqui também.</summary>
    public void AddPlayer(PlayerView view)
    {
        PlayerPaneHost.Add(view);
        view.FullscreenRequested += () => TogglePlayerFullscreen();
        view.Closed += () => Dispatcher.BeginInvoke(() => RemovePlayer(view));
        ShowPlayers();
    }

    private void RemovePlayer(PlayerView view)
    {
        PlayerPaneHost.Remove(view);
        if (PlayerPaneHost.Count > 0) return;
        if (_playerFullscreen) TogglePlayerFullscreen();
        PlayerLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>Mostra os players por cima da página atual (se houver algum).</summary>
    public void ShowPlayers()
    {
        if (PlayerPaneHost.Count == 0) return;
        PlayerLayer.Visibility = Visibility.Visible;
        PlayerPaneHost.Views.FirstOrDefault()?.Focus();
    }

    /// <summary>Volta para a página (os players continuam tocando por baixo; "Abrir o player" na página Assistir traz eles de volta).</summary>
    public void HidePlayers()
    {
        if (_playerFullscreen) TogglePlayerFullscreen();
        PlayerLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>Os players estão aparecendo agora.</summary>
    public bool PlayersShown => PlayerLayer.Visibility == Visibility.Visible;

    /// <summary>Tela cheia: some o menu e a barra de cima, e a janela cobre a tela toda (como o player em janela própria).</summary>
    private void TogglePlayerFullscreen()
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        if (!_playerFullscreen)
        {
            _playerFullscreen = true;
            _playerPreviousState = WindowState;
            _playerPreviousSidebar = SidebarColumn.Width;
            _playerPreviousCaption = chrome.CaptionHeight;
            _playerPreviousBorder = chrome.ResizeBorderThickness.Left;
            // Sem a barra de cima não há onde arrastar: a faixa da janela volta a ser vídeo.
            chrome.CaptionHeight = 0;
            chrome.ResizeBorderThickness = new Thickness(0);
            SidebarColumn.Width = new GridLength(0);
            HeaderBar.Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal; // necessário para cobrir a barra de tarefas
            WindowState = WindowState.Maximized;
            Root.Margin = new Thickness(0);
        }
        else
        {
            _playerFullscreen = false;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            chrome.CaptionHeight = _playerPreviousCaption;
            chrome.ResizeBorderThickness = new Thickness(_playerPreviousBorder);
            SidebarColumn.Width = _playerPreviousSidebar;
            HeaderBar.Visibility = Visibility.Visible;
            WindowState = _playerPreviousState;
            Root.Margin = WindowState == WindowState.Maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        }
        foreach (var view in PlayerPaneHost.Views) view.SetFullscreenState(_playerFullscreen);
    }
}
