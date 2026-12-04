using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using ScreenFlow.App.Pages;
using ScreenFlow.App.Services;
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

    private CallView? _call;
    private bool _callOpen;
    private bool _paneInOverlay;

    /// <summary>Quantos players estão dentro da janela (visíveis ou não).</summary>
    public int EmbeddedPlayerCount => PlayerPaneHost.Count;

    /// <summary>A chamada (a grade de transmissões e voz, o chat e a barra de botões), criada na primeira vez que abre.</summary>
    private CallView Call
    {
        get
        {
            if (_call is not null) return _call;
            // A grade nasce dentro da camada por cima da janela (MainWindow.xaml); ela passa para a chamada, no centro.
            PlayerLayer.Child = null;
            return _call = new CallView(this, PlayerPaneHost);
        }
    }

    /// <summary>Põe o player dentro da janela e mostra. Quando ele fecha sozinho (sessão acabou, "Sair"), sai daqui também.</summary>
    public void AddPlayer(PlayerView view)
    {
        var call = Call;
        PlayerPaneHost.Add(view);
        view.FullscreenRequested += () => TogglePlayerFullscreen();
        view.Clicked += call.OnPlayerClicked;
        view.Closed += () => Dispatcher.BeginInvoke(() => RemovePlayer(view));
        ShowPlayers();
    }

    private void RemovePlayer(PlayerView view)
    {
        view.Clicked -= Call.OnPlayerClicked;
        PlayerPaneHost.Remove(view);
        Call.RefreshNow();
        if (PlayerPaneHost.Count > 0) return;
        if (_playerFullscreen) TogglePlayerFullscreen();
        // Sem transmissões, a chamada continua na tela se você está na voz; senão volta para a página.
        if (!AppServices.Room.InVoice) HidePlayers();
    }

    /// <summary>Mostra os players por cima da página atual (se houver algum).</summary>
    public void ShowPlayers()
    {
        if (PlayerPaneHost.Count == 0) return;
        OpenCall();
    }

    private bool _wasInVoice;

    /// <summary>(1.7.0) Entrou na voz: a chamada abre no centro da janela. Saiu e não há transmissões: volta para a página.</summary>
    private void WatchVoiceForCall()
    {
        AppServices.Room.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            var inVoice = AppServices.Room.InVoice;
            if (inVoice == _wasInVoice || AppServices.DemoMode) return;
            _wasInVoice = inVoice;
            if (inVoice && IsVisible && WindowState != WindowState.Minimized) OpenCall();
            else if (!inVoice && _callOpen && PlayerPaneHost.Count == 0) HidePlayers();
        });
    }

    /// <summary>(1.7.0) Abre a chamada no centro da janela (os servidores e os canais continuam na tela).</summary>
    public void OpenCall()
    {
        var call = Call;
        if (!_callOpen)
        {
            _callOpen = true;
            ChatPage.ShowEmbedded(call);
            CrumbPage.Text = "Chamada";
        }
        call.RefreshNow();
        PlayerPaneHost.Views.FirstOrDefault()?.Focus();
    }

    /// <summary>Volta para a página (os players continuam tocando por baixo; "Abrir o player" na página Assistir traz eles de volta).</summary>
    public void HidePlayers()
    {
        if (_playerFullscreen) TogglePlayerFullscreen();
        if (!_callOpen) return;
        _callOpen = false;
        ChatPage.ShowEmbedded(_page is Pages.ChatPage ? null : _page);
        if (_page is { } page) CrumbPage.Text = TitleOf(page);
    }

    private static string TitleOf(UserControl page) => page switch
    {
        Pages.TransmitPage => "Transmissão",
        Pages.WatchPage => "Assistir",
        Pages.ChatPage => "Sala da rede",
        Pages.MonitorPage => "Monitoramento",
        Pages.SettingsPage => "Configurações",
        Pages.UpdatesPage => "Atualizações",
        _ => "Visão geral",
    };

    /// <summary>Os players estão aparecendo agora.</summary>
    public bool PlayersShown => _callOpen;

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
            // Em tela cheia só a grade aparece, por cima da janela toda.
            if (_call is not null && !_paneInOverlay)
            {
                PlayerLayer.Child = _call.TakePane();
                PlayerLayer.Visibility = Visibility.Visible;
                _paneInOverlay = true;
            }
        }
        else
        {
            if (_paneInOverlay && _call is not null)
            {
                PlayerLayer.Visibility = Visibility.Collapsed;
                PlayerLayer.Child = null;
                _call.ReturnPane();
                _paneInOverlay = false;
            }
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
