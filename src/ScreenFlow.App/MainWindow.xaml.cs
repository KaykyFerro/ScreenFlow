using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScreenFlow.App.Pages;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Settings;
using ScreenFlow.Core.Updates;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Network;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App;

public enum ToastKind { Info, Success, Warning, Error }

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _networkTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _updateTimer = new() { Interval = UpdateService.Interval };
    private readonly Dictionary<RadioButton, string> _navLabels = [];
    private HomePage? _home;
    private OverviewPage? _overview;
    private TransmitPage? _transmit;
    private WatchPage? _watch;
    private MonitorPage? _monitor;
    private SettingsPage? _settings;
    private UpdatesPage? _updates;
    private ChatPage? _chat;
    private NetworkAdapterInfo? _radmin;
    private NetworkAdapterInfo? _tailscale;
    private bool _radminInstalled = true;
    private bool _navigating;
    private bool _compact;
    private bool? _narrow;
    private bool _cleanedUp;
    private TrayIcon? _tray;
    private bool _exitRequested;
    private WindowState _restoreState = WindowState.Normal;
    private Action? _balloonAction;
    private DateTimeOffset _lastChatToast;
    private DateTimeOffset _lastMessageSound;
    private DateTimeOffset _lastChatBalloon;
    private string? _lastArchiveError;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Versão {AppInfo.DisplayVersion}";
        TitleVersion.Text = $"v{AppInfo.DisplayVersion}";
        MachineText.Text = AppServices.OsName;
        foreach (RadioButton item in Nav.Children) _navLabels[item] = (string)item.Content;
        UpdateThemeButton();
        ThemeManager.Changed += UpdateThemeButton;
        // (1.7.2) Os ícones da janela (barra de tarefas) e da bandeja seguem a cor do tema.
        ApplyThemeIcons();
        ThemeManager.Changed += ApplyThemeIcons;
        NoticeList.ItemsSource = Notifications.Items;
        Notifications.Changed += UpdateBell;
        UpdateBell();

        // Voz e chat da rede
        var room = AppServices.Room;
        VoiceList.ItemsSource = room.VoiceMembers;
        room.Changed += UpdateVoicePanel;
        room.UnreadChanged += UpdateChatBadge;
        room.MessageArrived += OnRoomMessage;
        room.PersonWentLive += OnPersonWentLive;
        room.ProfileChanged += UpdateProfile;
        room.ArchiveFailed += OnArchiveFailed;
        // (1.7.0) Status, atividade e atalhos globais (desligados no modo de demonstração das capturas).
        if (!AppServices.DemoMode)
        {
            AppServices.Presence.Changed += UpdateProfile;
            AppServices.Presence.Feedback += message => Toast(message, ToastKind.Info);
            AppServices.Presence.ToggleBroadcastRequested += () => Dispatcher.BeginInvoke(ToggleBroadcastFromHotkey);
            AppServices.Presence.Start();
            AppServices.PublicServers.Start();
        }
        UpdateProfile();
        // (1.5.0) Com as mensagens diretas abertas, os canais do servidor não estão na frente (e o contrário também).
        room.IsChatInFront = () => ChatInFront() && !AppServices.Direct.Showing;
        var direct = AppServices.Direct;
        direct.IsChatInFront = ChatInFront;
        direct.UnreadChanged += UpdateChatBadge;
        direct.MessageArrived += OnDirectMessage;
        direct.FriendRequestArrived += OnFriendRequest;
        // (1.5.0) Um arquivo do chat terminou de baixar (conferido) ou parou de vez.
        AppServices.Files.Finished += OnFileFinished;
        Activated += (_, _) =>
        {
            if (_page is not Pages.ChatPage) return;
            if (AppServices.Direct.Showing) AppServices.Direct.MarkRead();
            else AppServices.Room.MarkRead();
        };
        UpdateVoicePanel();
        UpdateChatBadge();

        AppServices.Updates.Found += OnUpdateFound;
        _updateTimer.Tick += (_, _) =>
        {
            if (AppServices.Settings.Current.CheckUpdatesOnStart) _ = AppServices.Updates.CheckAsync(manual: false);
        };
        _networkTimer.Tick += (_, _) => RefreshNetworkStatus();
        if (!AppServices.DemoMode)
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }

        SourceInitialized += (_, _) =>
        {
            ThemeManager.ApplyFrame(this);
            TaskbarIcon.ApplyToWindow(this);
        };
        // (1.7.3) Monitor com outra escala: os ícones da barra de tarefas no tamanho novo.
        DpiChanged += (_, _) => TaskbarIcon.ApplyToWindow(this);
        SizeChanged += (_, _) =>
        {
            // Janela estreita: o menu vira só ícones para sobrar espaço para a página (o botão de menu continua mandando).
            var narrow = ActualWidth < 1180;
            if (narrow == _narrow) return;
            _narrow = narrow;
            SetCompact(narrow);
        };
        Loaded += async (_, _) => await OnLoadedAsync();
        Closed += (_, _) =>
        {
            AppServices.Presence.Stop();
            AppServices.PublicServers.Stop();
            _tray?.Dispose();
            _tray = null;
            TaskbarIcon.Release(this);
        };
        Navigate(HomePage);
        WatchVoiceForCall();
    }

    // ───────────────────────── Páginas ─────────────────────────

    public HomePage HomePage => _home ??= new HomePage(this);
    public OverviewPage OverviewPage => _overview ??= new OverviewPage(this);
    public TransmitPage TransmitPage => _transmit ??= new TransmitPage(this);
    public WatchPage WatchPage => _watch ??= new WatchPage(this);
    public MonitorPage MonitorPage => _monitor ??= new MonitorPage(this);
    public SettingsPage SettingsPage => _settings ??= new SettingsPage(this);
    public UpdatesPage UpdatesPage => _updates ??= new UpdatesPage(this);
    public ChatPage ChatPage => _chat ??= new ChatPage(this);

    public bool IsTransmitting => _transmit?.IsRunning == true;
    public bool IsWatching => _watch?.IsWatching == true;

    /// <summary>Adaptador do Radmin com IP 26.x (null sem Radmin). Atualizado quando a rede muda.</summary>
    public NetworkAdapterInfo? Radmin => _radmin;

    /// <summary>O Radmin VPN está instalado (mesmo que sem rede ativa).</summary>
    public bool RadminInstalled => _radminInstalled;

    /// <summary>(1.4.1) Adaptador do Tailscale com IP 100.x (null sem o Tailscale). Atualizado quando a rede muda.</summary>
    public NetworkAdapterInfo? Tailscale => _tailscale;

    /// <summary>(1.4.1) Tem por onde os outros chegarem aqui: o Radmin VPN, o Tailscale ou um servidor ScreenFlow.</summary>
    public bool HasNetwork => _radmin is not null || _tailscale is not null || AppServices.Server.Target is not null;

    /// <summary>A rede mudou (Radmin conectou ou caiu).</summary>
    public event Action? NetworkStatusChanged;

    /// <summary>A transmissão começou, terminou ou mudou o número de pessoas; ou começou/parou de assistir.</summary>
    public event Action? LiveStateChanged;

    public void NotifyLiveStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(NotifyLiveStateChanged);
            return;
        }
        RefreshStatus();
        PushRoomState();
        LiveStateChanged?.Invoke();
    }

    public void Navigate(UserControl page)
    {
        // (1.7.1) Configurações, Atualizações, Monitoramento e Visão geral abrem na janela de configurações, como na prévia.
        if (page is Pages.SettingsPage or Pages.UpdatesPage or Pages.MonitorPage or Pages.OverviewPage)
        {
            ShowSettingsOverlay(page);
            return;
        }
        CloseSettingsOverlay();
        if (_page == page && !PlayersShown) return;
        HidePlayers();
        _page = page;
        // (1.7.0) A Sala da rede é a moldura da janela (servidores, canais e pessoas à esquerda); as outras telas abrem no centro dela.
        if (Host.Content != ChatPage) Host.Content = ChatPage;
        // (1.7.1) O Início usa a coluna das mensagens diretas, como na prévia.
        if (page is Pages.HomePage) AppServices.Direct.Showing = true;
        ChatPage.ShowEmbedded(page is Pages.ChatPage ? null : page);
        var (nav, title) = NavOf(page);
        _navigating = true;
        nav.IsChecked = true;
        _navigating = false;
        CrumbPage.Text = title;
        // (1.7.0) Com a moldura sempre na tela, o menu da esquerda fica recolhido (a menos que você o abra de propósito).
        if (!_compact && !_sidebarChosen) SetCompact(true);
        (page as IShellPage)?.OnShown();

        if (!AppServices.DemoMode)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            HostTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        }
    }

    /// <summary>O item do menu e o título de cada tela.</summary>
    private (RadioButton Nav, string Title) NavOf(UserControl page) => page switch
    {
        Pages.HomePage => (NavHome, "Início e amigos"),
        Pages.TransmitPage => (NavTransmit, "Transmissão"),
        Pages.WatchPage => (NavWatch, "Assistir"),
        Pages.ChatPage => (NavChat, "Sala da rede"),
        Pages.MonitorPage => (NavMonitor, "Monitoramento"),
        Pages.SettingsPage => (NavSettings, "Configurações"),
        Pages.UpdatesPage => (NavUpdates, "Atualizações"),
        _ => (NavOverview, "Visão geral"),
    };

    /// <summary>
    /// (1.7.0) Marca no menu a tela que está no centro, ou nenhuma (null: a chamada está no centro). Sem isso, com a chamada
    /// aberta por cima da Transmissão, clicar em "Transmissão" não fazia nada (o item já estava marcado).
    /// </summary>
    private void MarkNav(UserControl? page)
    {
        _navigating = true;
        try
        {
            if (page is not null) NavOf(page).Nav.IsChecked = true;
            else
                foreach (var item in Nav.Children.OfType<RadioButton>())
                    item.IsChecked = false;
        }
        finally { _navigating = false; }
    }

    /// <summary>
    /// (1.7.2) Redesenha o ícone do app na cor do tema em uso: o da bandeja e o de todas as janelas abertas do ScreenFlow
    /// (é o que a barra de tarefas mostra). O atalho fixado na barra continua com o ícone do .exe, que o Windows não deixa trocar.
    /// </summary>
    private void ApplyThemeIcons()
    {
        try
        {
            var icon = Controls.BrandLogo.AppIconBitmap(256);
            foreach (Window window in Application.Current.Windows)
                if (window.Icon is not null || window == this) window.Icon = icon;
            // (1.7.3) O Window.Icon sozinho não trocava o botão da barra de tarefas: a janela recebe os ícones no tamanho
            // do Windows, e o atalho fixado na barra (que mostra o ícone dele, não o da janela) passa para a cor do tema.
            TaskbarIcon.ApplyToWindow(this);
            TaskbarIcon.UpdatePinnedShortcut();
            _tray?.RefreshTheme();
        }
        catch (Exception exception) { Log.Warn($"Não foi possível redesenhar o ícone na cor do tema: {exception.Message}"); }
    }

    /// <summary>Abre as Configurações direto numa aba (a voz, o perfil, a rede...).</summary>
    public void OpenSettings(SettingsTab tab)
    {
        SettingsPage.ShowTab(tab);
        Navigate(SettingsPage);
        MarkSettingsNav(tab switch
        {
            SettingsTab.Voice => "voice",
            SettingsTab.Stream => "stream",
            SettingsTab.Network => "network",
            SettingsTab.Player => "player",
            SettingsTab.Server => "server",
            // (1.7.3) "Minha conta" saiu (era igual ao Perfil): a aba geral marca o Perfil.
            _ => "profile",
        });
    }

    // ───────────────────────── Janela de configurações (1.7.1) ─────────────────────────

    /// <summary>A janela de configurações está aberta por cima de tudo.</summary>
    public bool SettingsOpen => SettingsOverlay.Visibility == Visibility.Visible;

    private void ShowSettingsOverlay(UserControl page)
    {
        // O vídeo da chamada é uma janela nativa por cima do WPF: a chamada sai do centro enquanto a janela está aberta.
        if (PlayersShown) HidePlayers();
        if (page.Parent is ContentControl holder && holder != SettingsHost) holder.Content = null;
        if (page is Pages.SettingsPage settings) settings.InOverlay = true;
        SettingsHost.Content = page;
        SettingsOverlay.Visibility = Visibility.Visible;
        MarkSettingsNav(page switch
        {
            Pages.UpdatesPage => "updates",
            Pages.MonitorPage => "monitor",
            Pages.OverviewPage => "overview",
            // Abrir as Configurações sem aba marca o Perfil (o OpenSettings marca a aba certa logo depois).
            _ => "profile",
        });
        (page as IShellPage)?.OnShown();
    }

    private void CloseSettingsOverlay()
    {
        if (!SettingsOpen) return;
        SettingsOverlay.Visibility = Visibility.Collapsed;
        SettingsHost.Content = null;
    }

    private void MarkSettingsNav(string? tag)
    {
        if (tag is null) return;
        foreach (var item in SettingsNav.Children.OfType<RadioButton>()) item.IsChecked = (string?)item.Tag == tag;
    }

    private void SettingsClose_Click(object sender, RoutedEventArgs e) => CloseSettingsOverlay();

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // Esc fecha a janela de configurações (a não ser que um menu ou caixa dela esteja usando o Esc).
        if (e.Key == System.Windows.Input.Key.Escape && SettingsOpen && !e.Handled && System.Windows.Input.Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true })
        {
            CloseSettingsOverlay();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void SettingsBackdrop_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e) => CloseSettingsOverlay();

    private void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;
        void Settings(SettingsTab tab, string? section = null)
        {
            SettingsPage.ShowTab(tab);
            ShowSettingsOverlay(SettingsPage);
            if (section is not null) SettingsPage.ScrollToSection(section);
        }
        switch (tag)
        {
            case "profile": Settings(SettingsTab.General, "Seu perfil"); break;
            case "themes": Settings(SettingsTab.General, "Aparência e janela"); break;
            case "voice": Settings(SettingsTab.Voice); break;
            case "stream": Settings(SettingsTab.Stream); break;
            case "network": Settings(SettingsTab.Network); break;
            case "player": Settings(SettingsTab.Player); break;
            case "server": Settings(SettingsTab.Server); break;
            case "shortcuts": Settings(SettingsTab.Player, "Atalhos do player"); break;
            // Status, atividade, atalhos globais e avisos ficam juntos na janela de presença (1.7.0).
            case "notifications" or "privacy": PresenceSettingsDialog.Show(this); break;
            case "updates": ShowSettingsOverlay(UpdatesPage); break;
            case "monitor": ShowSettingsOverlay(MonitorPage); break;
            case "overview": ShowSettingsOverlay(OverviewPage); break;
            case "transmit": Navigate(TransmitPage); break;
        }
        MarkSettingsNav(tag);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_navigating || !IsInitialized) return;
        Navigate(sender switch
        {
            RadioButton r when r == NavHome => HomePage,
            RadioButton r when r == NavTransmit => TransmitPage,
            RadioButton r when r == NavWatch => WatchPage,
            RadioButton r when r == NavChat => ChatPage,
            RadioButton r when r == NavMonitor => MonitorPage,
            RadioButton r when r == NavSettings => SettingsPage,
            RadioButton r when r == NavUpdates => UpdatesPage,
            _ => OverviewPage,
        });
    }

    private static void SetNavBadge(RadioButton item, bool on) => item.Uid = on ? "badge" : string.Empty;

    /// <summary>Tira o ponto rosa de Atualizações (a tela foi aberta).</summary>
    public void ClearUpdateBadge() => SetNavBadge(NavUpdates, false);

    // ───────────────────────── Avisos rápidos ─────────────────────────

    public void Toast(string message, ToastKind kind = ToastKind.Info, string? actionText = null, Action? action = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Toast(message, kind, actionText, action));
            return;
        }
        var (glyph, brush) = kind switch
        {
            ToastKind.Success => ("", "Success"),
            ToastKind.Warning => ("", "Warning"),
            ToastKind.Error => ("", "Danger"),
            _ => ("", "Cyan"),
        };
        var bar = new Border { Width = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 1, 14, 1) };
        bar.SetResourceReference(Border.BackgroundProperty, brush);
        var icon = new TextBlock { Style = (Style)FindResource("Icon"), Text = glyph, FontSize = 16, Margin = new Thickness(0, 2, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        var close = new Button { Style = (Style)FindResource("IconButton"), Content = "", FontSize = 10, Width = 28, Height = 28, MinHeight = 28, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, -4, -6, 0) };
        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        body.Children.Add(new TextBlock { Text = message, Style = (Style)FindResource("Body"), FontSize = 13.5 });
        Border? toast = null;
        if (actionText is not null)
        {
            var button = new Button { Content = actionText, Style = (Style)FindResource("LinkButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            button.Click += (_, _) =>
            {
                action?.Invoke();
                RemoveToast(toast!);
            };
            body.Children.Add(button);
        }
        var panel = new DockPanel();
        DockPanel.SetDock(bar, Dock.Left);
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(close, Dock.Right);
        panel.Children.Add(bar);
        panel.Children.Add(icon);
        panel.Children.Add(close);
        panel.Children.Add(body);
        toast = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 10, 0, 0),
            BorderThickness = new Thickness(1),
            Child = panel,
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.35, Color = Colors.Black },
            RenderTransform = new TranslateTransform(24, 0),
            Opacity = 0,
        };
        toast.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        toast.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        close.Click += (_, _) => RemoveToast(toast);
        Toasts.Children.Add(toast);
        while (Toasts.Children.Count > 4) Toasts.Children.RemoveAt(0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        toast.RenderTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(actionText is null ? 5 : 9) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (toast.IsMouseOver) { timer.Start(); return; }
            RemoveToast(toast);
        };
        timer.Start();
    }

    private void RemoveToast(Border toast)
    {
        if (!Toasts.Children.Contains(toast)) return;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => Toasts.Children.Remove(toast);
        toast.BeginAnimation(OpacityProperty, fade);
    }

    // ───────────────────────── Sininho ─────────────────────────

    private void UpdateBell()
    {
        var unread = Notifications.Unread;
        BellBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        BellCount.Text = unread > 9 ? "9+" : unread.ToString();
        NoNotices.Visibility = Notifications.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Bell_Click(object sender, RoutedEventArgs e) => NotificationsPopup.IsOpen = !NotificationsPopup.IsOpen;

    private void NotificationsPopup_Closed(object? sender, EventArgs e) => Notifications.MarkAllRead();

    private void MarkRead_Click(object sender, RoutedEventArgs e) => Notifications.MarkAllRead();

    private void NoticeAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Notice notice) return;
        NotificationsPopup.IsOpen = false;
        notice.Action?.Invoke();
    }

    // ───────────────────────── Início ─────────────────────────

    private async Task OnLoadedAsync()
    {
        RefreshNetworkStatus();
        _networkTimer.Start();
        if (AppServices.DemoMode) return;
        SetupTray();
        if (AppServices.StartInTray)
        {
            // (1.7.3) Aberto junto com o Windows: some para a bandeja; sem bandeja, fica minimizado na barra de tarefas.
            _restoreState = WindowState.Normal;
            if (_tray is not null) HideToTray();
        }
        try
        {
            // O servidor (1.4.1) primeiro: a sala já abre indo por ele quando ele está configurado.
            AppServices.Server.Start();
            AppServices.Server.Changed += OnServerChanged;
            AppServices.Room.ServerChanged += ShowNetworkLine;
            AppServices.Room.Start();
            PushRoomState();
        }
        catch (Exception exception)
        {
            Log.Error("A sala da rede não abriu", exception);
        }
        UpdateVoicePanel();
        AppServices.Room.PendingMember += name => Toast($"{name} tem o convite da sala privada e está pedindo para entrar.", ToastKind.Info,
            "Ver pedido", () => OpenSettings(SettingsTab.Voice));
        // (1.6.0) Cargos: um aviso pede a janela de cargos; expulso ou banido de um servidor, avisa.
        RoomServer.RolesRequested += server => ServerRolesWindow.Show(this, server);
        AppServices.Room.ServerExcluded += (server, message) => Toast(message, ToastKind.Warning);

        var settings = AppServices.Settings.Current;
        if (AppServices.Settings.RecoveredCopy is { } copy)
            Toast($"As configurações não abriram e voltaram ao padrão. O arquivo antigo foi guardado em {copy}.", ToastKind.Warning);
        _ = CheckFirewallAsync();
        if (!settings.AutoConfigured)
        {
            try
            {
                var result = await AppServices.AutoConfigureAsync();
                Toast($"Configurado para este PC: {result.Resolution.Label} a {result.Fps} FPS em {Quality.CodecLabel(result.Codec)} ({result.Encoder}).",
                    ToastKind.Success, "Ver detalhes", () => OpenSettings(SettingsTab.Stream));
                (_page as IShellPage)?.OnShown();
            }
            catch (Exception exception)
            {
                Log.Error("Configuração automática falhou", exception);
                Toast($"A configuração automática falhou: {exception.Message}", ToastKind.Warning);
            }
        }
        else
        {
            _ = AppServices.Hardware; // aquece a detecção em segundo plano
        }

        if (settings.CheckUpdatesOnStart) _ = AppServices.Updates.CheckAsync(manual: false);
        _updateTimer.Start();
        await RunInstallerRequestsAsync();
    }

    /// <summary>
    /// (1.4.1) O que foi marcado no instalador: o modo do servidor já está nas configurações; aqui instala o Tailscale e o
    /// Radmin VPN (cada um pede a permissão do Windows) e mostra o andamento em Configurações › Servidor.
    /// </summary>
    private async Task RunInstallerRequestsAsync()
    {
        var startup = AppServices.Startup;
        AppServices.Startup = Core.Settings.StartupOptions.None;
        if (!startup.Any) return;
        var settings = AppServices.Settings.Current;
        if (startup.Role is not null || startup.InstallTailscale) OpenSettings(SettingsTab.Server);
        if (startup.InstallTailscale)
        {
            // No PC servidor, o Tailscale fica ligado mesmo sem ninguém logado no Windows.
            var unattended = settings.ServerRole == Core.Settings.ServerRole.Host;
            var status = await AppServices.Tailscale.RefreshAsync();
            if (!TailscaleSetup.IsInstalled()) await AppServices.Tailscale.InstallAsync(this, unattended);
            // Já instalado: só liga se nunca entrou na conta (desligado de propósito continua desligado).
            else if (status?.NeedsLogin == true) await AppServices.Tailscale.ConnectAsync(this, unattended);
        }
        if (startup.InstallRadmin && !RadminSetup.IsInstalled()) await AppServices.RadminSetup.InstallAsync(this);
    }

    /// <summary>O instalador já libera as portas; se faltar alguma regra (portas mudadas, instalação antiga), avisa pelo sininho.</summary>
    public async Task CheckFirewallAsync()
    {
        var s = AppServices.Settings.Current;
        var exists = await Task.Run(() => FirewallManager.RulesExist(s.MediaPort, s.ControlPort, s.DiscoveryPort, s.FilePort));
        // (Segurança) A regra geral das versões antigas libera qualquer porta para o ScreenFlow: recriar as regras a apaga.
        var legacy = exists && await Task.Run(FirewallManager.LegacyRuleExists);
        if (exists && !legacy)
        {
            if (!s.FirewallConfigured)
            {
                s.FirewallConfigured = true;
                AppServices.Settings.Save();
            }
            Notifications.Remove("firewall");
            return;
        }
        s.FirewallConfigured = false;
        AppServices.Settings.Save();
        Notifications.Post(legacy
            ? new Notice("firewall", NoticeKind.Firewall, "Regra antiga no firewall",
                "Uma regra de uma versão antiga libera qualquer porta para o ScreenFlow. Troque pelas regras de cada porta: o Windows pede permissão uma vez.",
                "Corrigir regras", () => _ = OpenFirewallAsync())
            : new Notice("firewall", NoticeKind.Firewall, "Portas fechadas no firewall",
                "Sem liberar as portas, quem está na sua rede Radmin não consegue assistir. O Windows pede permissão uma vez.",
                "Liberar portas", () => _ = OpenFirewallAsync()));
    }

    public async Task<bool> OpenFirewallAsync()
    {
        var s = AppServices.Settings.Current;
        // As do servidor embutido só entram (e continuam) com o servidor ligado neste PC.
        var server = AppServices.Server.Hosted is not null;
        var ok = await Task.Run(() => FirewallManager.CreateRules(s.MediaPort, s.ControlPort, s.DiscoveryPort, s.FilePort, server));
        s.FirewallConfigured = ok;
        AppServices.Settings.Save();
        if (ok)
        {
            Notifications.Remove("firewall");
            Toast("Portas liberadas no firewall.", ToastKind.Success);
        }
        else Toast("As regras do firewall não foram criadas (a permissão foi recusada?).", ToastKind.Warning);
        return ok;
    }

    // ───────────────────────── Atualizações ─────────────────────────

    private void OnUpdateFound(ReleaseInfo release)
    {
        var version = release.Version.ToString(3);
        Notifications.Post(new Notice("update", NoticeKind.Update, $"Versão {version} disponível",
            "Atualize com um clique: o ScreenFlow baixa o instalador oficial, confere e reabre sozinho.",
            "Atualizar agora", () => _ = InstallUpdateAsync(release)));
        SetNavBadge(NavUpdates, true);
        Toast($"Saiu a versão {version} do ScreenFlow.", ToastKind.Info, "Ver novidades", () => Navigate(UpdatesPage));
    }

    public async Task InstallUpdateAsync(ReleaseInfo release)
    {
        if (IsTransmitting && !ConfirmDialog.Ask(this, "Atualizar agora?", "A transmissão vai ser encerrada e o ScreenFlow reabre na versão nova em alguns segundos.", "Atualizar"))
            return;
        Navigate(UpdatesPage);
        var ok = await AppServices.Updates.InstallAsync(release, StopAllAsync);
        if (!ok) return;
        _cleanedUp = true;
        Application.Current.Shutdown();
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception exception) { Log.Warn($"Não foi possível abrir {url}: {exception.Message}"); }
    }

    // ───────────────────────── Rede e status ─────────────────────────

    private void OnNetworkChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(AfterNetworkChange);
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Dispatcher.BeginInvoke(AfterNetworkChange);

    /// <summary>A rede mudou: a linha da rede se atualiza e (1.5.0) os servidores chamam todo mundo de novo.</summary>
    private void AfterNetworkChange()
    {
        RefreshNetworkStatus();
        AppServices.Room.OnNetworkChanged();
    }

    public async void RefreshNetworkStatus()
    {
        try
        {
            var (radmin, installed, tailscale) = await Task.Run(() =>
            {
                var found = AppServices.FindRadmin();
                return (found, found is not null || RadminSetup.IsInstalled(), AppServices.FindTailscale());
            });
            _radmin = radmin;
            _radminInstalled = installed;
            _tailscale = tailscale;
        }
        catch (Exception exception)
        {
            Log.Warn($"Falha ao ler a rede: {exception.Message}");
        }
        ShowNetworkLine();
        RefreshStatus();
        NetworkStatusChanged?.Invoke();
    }

    /// <summary>
    /// A linha da rede embaixo do seu nome: o servidor (quando usa um), senão o Tailscale e o Radmin VPN. A dica mostra
    /// tudo junto.
    /// </summary>
    private void ShowNetworkLine()
    {
        var details = new List<string>();
        if (_tailscale is not null) details.Add($"Tailscale: {_tailscale.Address}");
        if (_radmin is not null) details.Add($"Radmin VPN: {_radmin.Address}");
        else if (_radminInstalled) details.Add("Radmin VPN instalado, sem rede ativa");
        string text;
        string dot;
        if (AppServices.Settings.Current.ServerRole != ServerRole.None && !AppServices.DemoMode)
        {
            var status = AppServices.Room.ServerStatus;
            var server = AppServices.Server;
            var connected = status?.State == RoomServerState.Connected;
            var name = status?.Name ?? server.Target?.Label;
            text = server.Role == ServerRole.Host
                ? connected ? $"Servidor neste PC · {Math.Max(1, status!.Members)}" : "Abrindo o servidor…"
                : connected ? $"Servidor · {name}" : server.Target is null ? "Servidor: procurando…" : "Servidor: conectando…";
            dot = connected ? "Success" : "Warning";
            details.Insert(0, status?.Text ?? server.Problem ?? "Conectando ao servidor…");
        }
        else if (_tailscale is not null)
        {
            text = $"Tailscale · {_tailscale.Address}";
            dot = "Success";
        }
        else if (_radmin is not null)
        {
            text = $"Radmin · {_radmin.Address}";
            dot = "Success";
        }
        else
        {
            text = _radminInstalled ? "Radmin sem rede ativa" : "Sem Radmin nem Tailscale";
            dot = "Warning";
        }
        RadminDot.SetResourceReference(Shape.FillProperty, dot);
        RadminText.Text = text;
        RadminText.ToolTip = details.Count == 0 ? null : string.Join(Environment.NewLine, details);
    }

    /// <summary>Pílula de status da barra superior: ao vivo, assistindo, disponível ou sem Radmin.</summary>
    public void RefreshStatus()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshStatus);
            return;
        }
        var (text, foreground, background, glow) = IsTransmitting
            ? (_transmit!.Viewers switch { 0 => "Ao vivo", 1 => "Ao vivo · 1 pessoa", var n => $"Ao vivo · {n} pessoas" }, "Pink", "PinkSoft", Color.FromRgb(0xFF, 0x4D, 0x8D))
            : IsWatching
                ? ("Assistindo", "Cyan", "CyanSoft", Color.FromRgb(0x22, 0xD3, 0xEE))
                : !HasNetwork
                    ? ("Sem VPN", "Amber", "AmberSoft", Color.FromRgb(0xFF, 0xB5, 0x47))
                    : ("Disponível", "AccentText", "AccentSoft", ThemeManager.ColorOf("Accent", Color.FromRgb(0x2E, 0xE6, 0xA6)));
        StatusText.Text = text;
        StatusPill.SetResourceReference(TextElement.ForegroundProperty, foreground);
        StatusPill.SetResourceReference(Border.BackgroundProperty, background);
        StatusPill.SetResourceReference(Border.BorderBrushProperty, background);
        StatusDot.SetResourceReference(Shape.FillProperty, foreground);
        StatusGlow.Color = glow;
        SetNavBadge(NavTransmit, IsTransmitting);
        UpdateTray();
    }

    // ───────────────────────── Janela ─────────────────────────

    private bool _sidebarChosen;
    private UserControl? _page;

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarChosen = true; // o menu agora é escolha sua
        SetCompact(!_compact);
    }

    private void SetCompact(bool compact)
    {
        _compact = compact;
        // (1.7.1) O menu antigo da esquerda não aparece mais (a navegação está na coluna de servidores, como na prévia).
        SidebarColumn.Width = new GridLength(0);
        BrandText.Visibility = MachinePanel.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        MachineCard.Padding = new Thickness(_compact ? 6 : 12); // só o ícone cabe no menu recolhido
        UpdateProfile();
        foreach (var (item, label) in _navLabels)
        {
            item.Content = _compact ? null : label;
            item.ToolTip = _compact ? label : null;
        }
        // Painel da voz recolhido: só os botões, um embaixo do outro.
        VoiceHeader.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        VoicePanel.Padding = new Thickness(_compact ? 5 : 10);
        VoiceButtons.Rows = _compact ? 0 : 1;
        VoiceButtons.Columns = _compact ? 1 : 0;
        VoiceButtons.Margin = _compact ? new Thickness(0, -3, 0, -3) : new Thickness(-3, 10, -3, 0);
        foreach (FrameworkElement child in VoiceButtons.Children) child.Margin = _compact ? new Thickness(0, 3, 0, 3) : new Thickness(3, 0, 3, 0);
        // Recolhido, o menu pode não caber em janelas baixas: continua rolando com a rodinha, sem a barra por cima dos ícones.
        NavScroll.VerticalScrollBarVisibility = _compact ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        UpdateVoicePanel();
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark;
        ThemeManager.Apply(next);
        AppServices.Settings.Current.Theme = next;
        AppServices.Settings.Save();
        UpdateThemeButton();
    }

    private void UpdateThemeButton() => ThemeButton.Content = ThemeManager.Current == AppTheme.Dark ? "" : "";

    /// <summary>
    /// (1.5.0) Minimizar deixa o ScreenFlow minimizado na barra de tarefas, como qualquer programa. Só fechar (X ou
    /// Alt+F4) leva para a bandeja, quando a opção está ligada.
    /// </summary>
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // Maximizada, a janela sem moldura passa um pouco das bordas da tela: compensa com margem.
        Root.Margin = WindowState == WindowState.Maximized && !_playerFullscreen ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "" : "";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restaurar" : "Maximizar";
        // Minimizada (botão, barra de tarefas ou Win+↓) fica na barra de tarefas: só fechar vai para a bandeja (1.5.0).
        if (WindowState != WindowState.Minimized) _restoreState = WindowState;
    }

    // ───────────────────────── Bandeja ─────────────────────────

    /// <summary>Fechar manda para a bandeja (configurável), desde que o ícone esteja lá. Minimizar fica na barra de tarefas.</summary>
    private bool TrayEnabled => _tray is { IsVisible: true } && AppServices.Settings.Current.MinimizeToTray;

    private void SetupTray()
    {
        try
        {
            _tray = new TrayIcon();
            _tray.Activated += () => ShowFromTray();
            _tray.MenuRequested += () => _tray?.ShowMenu(BuildTrayMenu());
            _tray.BalloonClicked += () =>
            {
                var action = _balloonAction;
                _balloonAction = null;
                ShowFromTray();
                action?.Invoke();
            };
            UpdateTray();
        }
        catch (Exception exception)
        {
            Log.Warn($"Ícone da bandeja indisponível: {exception.Message}");
            _tray?.Dispose();
            _tray = null;
        }
    }

    /// <summary>Some da tela e da barra de tarefas; o app continua rodando no ícone perto do relógio.</summary>
    public void HideToTray()
    {
        if (_tray is null)
        {
            WindowState = WindowState.Minimized;
            return;
        }
        if (WindowState != WindowState.Minimized) _restoreState = WindowState;
        NotificationsPopup.IsOpen = false;
        Hide();
        var settings = AppServices.Settings.Current;
        if (!settings.TrayHintShown)
        {
            settings.TrayHintShown = true;
            AppServices.Settings.Save();
            _tray.ShowBalloon("O ScreenFlow continua aberto aqui",
                "Clique no ícone para voltar. Para fechar de vez, clique com o botão direito no ícone e escolha Sair do ScreenFlow.", quiet: true);
        }
    }

    /// <summary>(1.7.0) Atalho global de transmissão: encerra a que está no ar, ou abre a tela de transmissão e começa com o que está escolhido nela.</summary>
    private void ToggleBroadcastFromHotkey()
    {
        if (_cleanedUp || AppServices.DemoMode) return;
        if (IsTransmitting)
        {
            _ = TransmitPage.StopAsync(TransmitPage.StopKind.Ended);
            Toast("Transmissão encerrada.", ToastKind.Info);
            return;
        }
        ShowFromTray(TransmitPage);
        // Espera a tela de transmissão carregar as escolhas (fonte, qualidade, rede) antes de começar.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, async () =>
        {
            if (!await TransmitPage.StartFromHotkeyAsync())
                Toast("Escolha o que transmitir e clique em Iniciar.", ToastKind.Info);
        });
    }

    /// <summary>Volta da bandeja (ou traz para a frente), opcionalmente já numa página.</summary>
    public void ShowFromTray(UserControl? page = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowFromTray(page));
            return;
        }
        if (_cleanedUp) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = _restoreState;
        Activate();
        // Garante que a janela venha para a frente mesmo quando outro app está em primeiro plano.
        Topmost = true;
        Topmost = false;
        Focus();
        if (page is not null) Navigate(page);
    }

    /// <summary>
    /// A transmissão acabou (pelo menu da bandeja, por erro) ou o player fechou: se o ScreenFlow estava na bandeja ou
    /// minimizado, a janela volta na página certa. Com a janela aberta nada muda; saindo do app, nada acontece.
    /// </summary>
    public void ShowAfterSessionEnded(UserControl page)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowAfterSessionEnded(page));
            return;
        }
        if (_exitRequested || _cleanedUp || !IsLoaded || !AppServices.Settings.Current.ShowWindowWhenSessionEnds) return;
        if (IsVisible && WindowState != WindowState.Minimized) return;
        ShowFromTray(page);
    }

    /// <summary>Notificação do Windows pelo ícone da bandeja; o clique nela abre o app e roda a ação.</summary>
    public void TrayNotify(string title, string message, Action? onClick = null, bool quiet = false)
    {
        if (_tray is null) return;
        _balloonAction = onClick;
        _tray.ShowBalloon(title, message, quiet);
    }

    /// <summary>true quando a janela está escondida na bandeja ou minimizada (quem usa decide se avisa pelo Windows).</summary>
    public bool IsInBackground => !IsVisible || WindowState == WindowState.Minimized || !IsActive;

    /// <summary>Fecha de verdade: para tudo e sai (menu da bandeja ou fechar com a bandeja desligada).</summary>
    public void ExitApplication()
    {
        _exitRequested = true;
        Close();
    }

    /// <summary>O Windows está desligando ou o usuário está saindo da conta: não esconde na bandeja.</summary>
    public void PrepareForSessionEnd() => _exitRequested = true;

    /// <summary>Dica e bolinha do ícone: ao vivo (o que está indo), assistindo, voz da rede.</summary>
    public void UpdateTray()
    {
        if (_tray is null) return;
        var lines = new List<string>(4);
        TrayBadge badge;
        if (IsTransmitting)
        {
            badge = TrayBadge.Live;
            lines.Add("ScreenFlow · AO VIVO");
            lines.Add($"Transmitindo {TransmitPage.LiveSummary}");
            lines.Add(TransmitPage.Viewers switch { 0 => "Ninguém assistindo ainda", 1 => "1 pessoa assistindo", var n => $"{n} pessoas assistindo" });
        }
        else if (IsWatching)
        {
            badge = TrayBadge.Watching;
            lines.Add("ScreenFlow · assistindo");
            if (WatchPage.WatchingSummary is { Length: > 0 } watching) lines.Add(watching);
        }
        else
        {
            badge = TrayBadge.None;
            lines.Add(_radmin is null ? "ScreenFlow · sem Radmin" : "ScreenFlow · disponível");
            lines.Add("Não está transmitindo");
        }
        if (VoiceTrayLine() is { } voice)
        {
            lines.Add(voice);
            if (badge == TrayBadge.None && AppServices.Room.InVoice) badge = TrayBadge.Voice;
        }
        _tray.Set(string.Join("\n", lines), badge);
    }

    private ContextMenu BuildTrayMenu()
    {
        var menu = new ContextMenu();
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "ScreenFlow", FontWeight = FontWeights.Bold, FontSize = 14.5 });
        var status = IsTransmitting
            ? $"Ao vivo: {TransmitPage.LiveSummary}"
            : IsWatching ? "Assistindo uma transmissão" : "Não está transmitindo";
        var line = new TextBlock { Text = status, FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0) };
        line.SetResourceReference(TextBlock.ForegroundProperty, IsTransmitting ? "Pink" : "TextMuted");
        header.Children.Add(line);
        menu.Items.Add(new MenuItem { Header = header, Style = (Style)FindResource("MenuHeader") });
        menu.Items.Add(new Separator());

        menu.Items.Add(TrayItem("Abrir o ScreenFlow", "\uE8A7", () => ShowFromTray()));
        if (IsTransmitting) menu.Items.Add(TrayItem("Encerrar a transmissão", "\uE71A", () => _ = TransmitPage.StopAsync(TransmitPage.StopKind.Ended)));
        else menu.Items.Add(TrayItem("Transmitir…", "\uE714", () => ShowFromTray(TransmitPage)));
        AddVoiceTrayItems(menu);
        menu.Items.Add(new Separator());
        var exit = TrayItem("Sair do ScreenFlow", "\uE7E8", ExitApplication);
        exit.SetResourceReference(ForegroundProperty, "Danger");
        menu.Items.Add(exit);
        return menu;
    }

    /// <summary>Linha da voz (ou das mensagens novas do chat) na dica da bandeja. Null quando não tem nada.</summary>
    private static string? VoiceTrayLine()
    {
        var room = AppServices.Room;
        var direct = AppServices.Direct.Unread;
        if (!room.InVoice && direct > 0)
            return direct == 1 ? "1 mensagem direta nova" : $"{direct} mensagens diretas novas";
        if (!room.InVoice)
            return room.Unread switch { 0 => null, 1 => "1 mensagem nova na sala", var n => $"{n} mensagens novas na sala" };
        var others = Math.Max(0, room.VoiceMembers.Count - 1);
        var channel = room.VoiceChannel ?? RoomChannels.DefaultVoiceName;
        var line = others switch { 0 => $"Na voz: {channel} (só você)", 1 => $"Na voz: {channel}, com 1 pessoa", var n => $"Na voz: {channel}, com {n} pessoas" };
        return room.Deafened ? line + " · sem som" : room.MicrophoneOff ? line + " · mudo" : line;
    }

    private void AddVoiceTrayItems(ContextMenu menu)
    {
        var room = AppServices.Room;
        if (!room.IsAvailable) return;
        menu.Items.Add(new Separator());
        if (room.InVoice)
        {
            menu.Items.Add(TrayItem("Microfone desligado", "\uE720", room.ToggleMute, room.MicrophoneOff));
            menu.Items.Add(TrayItem("Som desligado", "\uE7F6", room.ToggleDeafen, room.Deafened));
            menu.Items.Add(TrayItem("Sair da voz", "\uE778", () => _ = room.LeaveVoiceAsync()));
        }
        else menu.Items.Add(TrayItem($"Entrar na voz ({room.SuggestedVoiceChannel})", "\uE7F6", () => _ = JoinVoiceAsync()));
        var chat = room.Unread switch { 0 => "Abrir a sala da rede", 1 => "Abrir a sala da rede (1 nova)", var n => $"Abrir a sala da rede ({n} novas)" };
        menu.Items.Add(TrayItem(chat, "\uE8BD", () =>
        {
            AppServices.Direct.Showing = false;
            ShowFromTray(ChatPage);
        }));
    }

    // ───────────────────────── Voz e chat da rede ─────────────────────────

    /// <summary>Painel da voz no menu lateral: quem está na voz, entrar e sair, microfone, fone e o chat.</summary>
    private void UpdateVoicePanel()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateVoicePanel);
            return;
        }
        var room = AppServices.Room;
        var inVoice = room.InVoice;
        // Como no Discord: o canal em que você está (ou o que o Entrar escolhe) e quem está nele.
        var here = room.VoiceMembers.Count;
        var channel = room.VoiceChannel ?? room.SuggestedVoiceChannel;
        var others = room.People.Count;
        VoiceTitle.Text = inVoice ? "Voz conectada" : "Voz da rede";
        VoiceTitle.SetResourceReference(TextBlock.ForegroundProperty, inVoice ? "Success" : "Text");
        foreach (var bar in VoiceSignal.Children.OfType<Rectangle>()) bar.SetResourceReference(Shape.FillProperty, inVoice ? "Success" : "TextSubtle");
        VoiceSubtitle.Text = !room.IsAvailable ? "Sala da rede desligada"
            : room.IsJoining ? "Ligando o microfone…"
            : inVoice ? (here <= 1 ? $"{channel} · só você" : $"{channel} · {here} pessoas")
            : here > 0 ? (here == 1 ? $"1 pessoa em {channel}" : $"{here} pessoas em {channel}")
            : others switch { 0 => "Ninguém da rede ainda", 1 => "1 pessoa na rede", var n => $"{n} pessoas na rede" };
        VoiceSubtitle.ToolTip = room.Error ?? (inVoice ? $"Você está no canal de voz {channel}. Troque de canal na Sala da rede." : null);
        VoiceList.Visibility = here > 0 && !_compact ? Visibility.Visible : Visibility.Collapsed;
        LeaveVoiceButton.Visibility = inVoice ? Visibility.Visible : Visibility.Collapsed;
        JoinVoiceButton.Visibility = inVoice ? Visibility.Collapsed : Visibility.Visible;
        JoinVoiceButton.IsEnabled = room.IsAvailable && !room.IsJoining;
        JoinVoiceButton.ToolTip = here > 0 ? $"Entrar no canal de voz {channel} ({VoiceSubtitle.Text})" : $"Entrar no canal de voz {channel}";
        MuteToggle.Visibility = DeafenToggle.Visibility = inVoice ? Visibility.Visible : Visibility.Collapsed;
        CompactLeaveButton.Visibility = inVoice && _compact ? Visibility.Visible : Visibility.Collapsed;
        MuteToggle.IsChecked = room.MicrophoneOff;
        MuteToggle.ToolTip = room.MicrophoneOff ? "Ligar o microfone" : "Desligar o microfone";
        DeafenToggle.IsChecked = room.Deafened;
        DeafenToggle.ToolTip = room.Deafened ? "Ligar o som" : "Desligar o som de todo mundo";
        JoinVoiceLabel.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        ChatLabel.Visibility = inVoice || _compact ? Visibility.Collapsed : Visibility.Visible;
        // No menu recolhido o chat já está na lista (com a bolinha de não lidas): o painel fica só com a voz.
        ChatButtonBox.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        UpdateTray();
    }

    /// <summary>A sua foto e o seu nome no canto do menu.</summary>
    private void UpdateProfile()
    {
        var room = AppServices.Room;
        var name = AppServices.Settings.Current.DeviceName;
        ProfileAvatar.Colors = AvatarColors.For(room.SelfId);
        ProfileAvatar.Initial = AvatarColors.Initial(name);
        ProfileAvatar.Photo = room.SelfPhoto;
        ProfileName.Text = name;
        // (1.7.0) A bolinha do status na foto e o status (e o que você está usando) no lugar do nome do Windows, que fica na dica.
        var presence = AppServices.Presence;
        ProfileAvatar.Status = presence.Effective;
        MachineText.Text = presence.Summary;
        MachineText.ToolTip = $"{AppServices.OsName} · {presence.Summary}";
        MachineCard.ToolTip = _compact ? $"{name} · {presence.Summary} · escolher o status" : "Escolher o status, trocar o nome e a foto";
    }

    /// <summary>(1.7.0) Clicar no seu cartão abre o menu do perfil: status, atividade e avisos, e o nome e a foto.</summary>
    private void MachineCard_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => StatusMenu.Show(MachineCard, this, () => OpenSettings(SettingsTab.General));

    /// <summary>Para as capturas: abre o menu de status do canto do menu e devolve o que ficou aberto.</summary>
    internal System.Windows.Controls.Primitives.Popup ShowStatusMenuForCapture()
        => StatusMenu.Show(ChatPage.UserCardAnchor, this, () => { });

    /// <summary>Para as capturas: abre o cartão de perfil de alguém da sala e devolve o que ficou aberto.</summary>
    internal System.Windows.Controls.Primitives.Popup? ShowProfileCardForCapture(RoomPersonRow person)
        => ProfileCard.Show(ChatPage.MembersAnchor, ProfileCardData.From(person, () => { }, () => { }));

    /// <summary>Para as capturas: abre o chat ao lado da chamada.</summary>
    internal void ShowCallChatForCapture() => Call.ShowChatForCapture();

    /// <summary>(1.7.0) Clicar em alguém da voz abre o cartão de perfil (o botão direito segue sendo o volume).</summary>
    private void VoiceMember_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not VoiceMemberRow member) return;
        e.Handled = true;
        if (member.IsMe)
        {
            ProfileCard.Show(element, ProfileCardData.Self(), System.Windows.Controls.Primitives.PlacementMode.Right);
            return;
        }
        if (AppServices.Room.FindPerson(member.Id) is not { } person) return;
        ProfileCard.Show(element, ProfileCardData.From(person, () => OpenDirect(person.Id, person.Name), () => WatchPerson(person)),
            System.Windows.Controls.Primitives.PlacementMode.Right);
    }

    /// <summary>Botão direito em alguém da voz no menu lateral: o volume dessa pessoa só para você.</summary>
    private void VoiceMember_MouseRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not VoiceMemberRow member) return;
        e.Handled = true;
        VoiceMemberMenu.Open(element, member, this);
    }

    /// <summary>A tela do chat está aberta e na frente de quem usa.</summary>
    private bool ChatInFront() => _page is Pages.ChatPage && IsVisible && IsActive && WindowState != WindowState.Minimized;

    private void UpdateChatBadge()
    {
        var unread = AppServices.Room.Unread + AppServices.Direct.Unread;
        ChatBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatCount.Text = unread > 9 ? "9+" : unread.ToString();
        SetNavBadge(NavChat, unread > 0);
        UpdateTray();
    }

    private async void JoinVoice_Click(object sender, RoutedEventArgs e) => await JoinVoiceAsync();

    private async Task JoinVoiceAsync()
    {
        if (await AppServices.Room.JoinVoiceAsync() is not { } error) return;
        if (IsInBackground) TrayNotify("Não deu para entrar na voz", error, () => OpenSettings(SettingsTab.Voice));
        else Toast(error, ToastKind.Warning, "Escolher o microfone", () => OpenSettings(SettingsTab.Voice));
    }

    private async void LeaveVoice_Click(object sender, RoutedEventArgs e) => await AppServices.Room.LeaveVoiceAsync();

    private void Mute_Click(object sender, RoutedEventArgs e) => AppServices.Room.ToggleMute();

    private void Deafen_Click(object sender, RoutedEventArgs e) => AppServices.Room.ToggleDeafen();

    private void OpenChat_Click(object sender, RoutedEventArgs e) => Navigate(ChatPage);

    /// <summary>Abre o chat num servidor (null: a sala da rede) e num canal de texto (o da mensagem que chegou).</summary>
    public void OpenChannel(Guid? server, string? channel)
    {
        AppServices.Direct.Showing = false;
        AppServices.Room.OpenChannel(server, channel);
        Navigate(ChatPage);
    }

    /// <summary>(1.5.0) Abre (ou começa) a conversa privada com alguém que está num servidor.</summary>
    public void OpenDirect(Guid peer, string name)
    {
        if (AppServices.Direct.OpenWith(peer, name, out var problem) is null)
        {
            if (problem is not null) Toast(problem, ToastKind.Info);
            return;
        }
        Navigate(ChatPage);
    }

    /// <summary>(1.5.0) Abre uma conversa privada que já existe (o aviso de mensagem nova).</summary>
    public void OpenConversation(Guid peer)
    {
        AppServices.Direct.Show(peer);
        ShowFromTray(ChatPage);
    }

    /// <summary>(1.5.0) Mensagem direta nova sem ninguém ver: som, aviso e bandeja (como as do chat, com o som próprio).</summary>
    private void OnFileFinished(FileTransferItem item)
    {
        if (item.State == Core.Files.FileDownloadState.Completed)
            Toast($"\"{item.Name}\" baixado e conferido.", ToastKind.Success, "Mostrar na pasta", () => AppServices.Files.ShowInFolder(item));
        else if (item.Error is { } problem)
            Toast($"\"{item.Name}\": {problem}", ToastKind.Warning);
    }

    private void OnDirectMessage(DirectArrival arrival)
    {
        var now = DateTimeOffset.UtcNow;
        // (1.7.0) Não perturbar corta o som e o aviso; cada tipo de aviso também pode ser desligado nas configurações.
        var decision = AppServices.Presence.Decide(NoticeSource.DirectMessage);
        if (decision.Sound && now - _lastMessageSound > TimeSpan.FromSeconds(2))
        {
            _lastMessageSound = now;
            AppSoundPlayer.Shared.Play(AppSound.DirectMessage);
        }
        if (!decision.Toast) return;
        var peer = arrival.Peer;
        var preview = Preview(arrival.Preview, 110);
        if (IsInBackground)
        {
            if (now - _lastChatBalloon < TimeSpan.FromSeconds(10)) return;
            _lastChatBalloon = now;
            TrayNotify($"{arrival.Name} mandou uma mensagem direta", preview, () => OpenConversation(peer));
            return;
        }
        if (now - _lastChatToast < TimeSpan.FromSeconds(3)) return;
        _lastChatToast = now;
        Toast($"{arrival.Name} (mensagem direta): {preview}", ToastKind.Info, "Responder", () => OpenConversation(peer));
    }

    // ───────────────────────── Mixer rápido (1.5.0) ─────────────────────────

    /// <summary>(1.7.1) O mixer rápido aberto pelo botão do seu cartão, embaixo dos canais.</summary>
    internal void ToggleMixer(UIElement target)
    {
        MixerPopup.PlacementTarget = target;
        MixerPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        MixerPopup.HorizontalOffset = 0;
        MixerPopup.VerticalOffset = 0;
        MixerButton_Click(target, new RoutedEventArgs());
    }

    /// <summary>(1.7.1) Clicar no seu cartão (embaixo dos canais) abre o menu do status.</summary>
    internal void ShowStatusMenu(FrameworkElement target) => StatusMenu.Show(target, this, () => OpenSettings(SettingsTab.General));

    private void MixerButton_Click(object sender, RoutedEventArgs e)
    {
        MixerHost.Content ??= new MixerPanel(compact: true);
        ((MixerPanel)MixerHost.Content).Refresh();
        MixerPopup.IsOpen = !MixerPopup.IsOpen;
    }

    private void MixerMore_Click(object sender, RoutedEventArgs e)
    {
        MixerPopup.IsOpen = false;
        OpenSettings(SettingsTab.Voice);
    }

    /// <summary>
    /// Mensagem nova com a sala fechada: aviso rápido na janela, ou notificação do Windows com o app escondido. Com a sala
    /// aberta, a bolinha do canal já avisa.
    /// </summary>
    private void OnRoomMessage(ChatRow row)
    {
        if (AppServices.Room.IsChatInFront?.Invoke() == true) return;
        var now = DateTimeOffset.UtcNow;
        // (1.5.0) Som de mensagem nova (no volume "Sons do aplicativo"), no máximo um a cada 2 segundos.
        var decision = AppServices.Presence.Decide(NoticeSource.ChannelMessage);
        if (decision.Sound && now - _lastMessageSound > TimeSpan.FromSeconds(2))
        {
            _lastMessageSound = now;
            AppSoundPlayer.Shared.Play(AppSound.Message);
        }
        if (!decision.Toast) return;
        var preview = row.Transfer is { } file
            ? (row.HasText ? $"📎 {Preview(row.Text, 100)}" : $"📎 mandou {file.Name} ({file.File.SizeText})")
            : row.HasImage
                ? (row.HasText ? $"📷 {Preview(row.Text, 100)}" : "📷 mandou uma imagem")
                : Preview(row.Text, 110);
        // (1.5.0) Num servidor por rede, o aviso diz de qual servidor é (e o canal pelo nome que aparece).
        var channelName = RoomChannels.IsDefaultText(row.ChannelName) ? null : $"#{(row.ChannelDisplay is { Length: > 0 } shown ? shown : row.ChannelName)}";
        var where = (channelName, row.ServerName) switch
        {
            (null, null) => null,
            ({ } name, null) => name,
            (null, { } server) => server,
            ({ } name, { } server) => $"{name} · {server}",
        };
        var channel = row.ChannelName;
        var serverId = row.ServerId;
        if (IsInBackground)
        {
            if (now - _lastChatBalloon < TimeSpan.FromSeconds(20)) return;
            _lastChatBalloon = now;
            TrayNotify(where is null ? $"{row.Author} na sala da rede" : $"{row.Author} em {where}", preview, () => OpenChannel(serverId, channel));
            return;
        }
        if (now - _lastChatToast < TimeSpan.FromSeconds(4)) return;
        _lastChatToast = now;
        Toast(where is null ? $"{row.Author}: {preview}" : $"{row.Author} em {where}: {preview}", ToastKind.Info, "Responder", () => OpenChannel(serverId, channel));
    }

    /// <summary>O chat guardado não conseguiu gravar na pasta (o Drive fechou, a pasta sumiu): avisa uma vez por problema.</summary>
    private void OnArchiveFailed(string error)
    {
        if (_lastArchiveError == error) return;
        _lastArchiveError = error;
        Notifications.Post(new Notice("chat-archive", NoticeKind.Info, "O chat não está sendo guardado",
            $"{error} As conversas continuam na sala; quando a pasta voltar, as novas são guardadas de novo.",
            "Configurações", () => OpenSettings(SettingsTab.Voice)));
        Toast($"O chat não foi guardado na pasta: {error}", ToastKind.Warning, "Configurações", () => OpenSettings(SettingsTab.Voice));
    }

    private void OnPersonWentLive(RoomPersonRow person)
    {
        if (!AppServices.Presence.Decide(NoticeSource.PersonLive).Toast) return;
        var what = person.LiveDescription;
        if (IsInBackground) TrayNotify($"{person.Name} está ao vivo", $"Transmitindo {what}. Clique para {person.ActionText.ToLowerInvariant()}.", () => WatchPerson(person));
        else Toast($"{person.Name} começou a transmitir: {what}.", ToastKind.Info, person.ActionText, () => WatchPerson(person));
    }

    /// <summary>Abre o player na transmissão de alguém da sala (direto no PC dela, ou pelo servidor ScreenFlow).</summary>
    public void WatchPerson(RoomPersonRow person)
    {
        if (!person.IsLive) return;
        if (person.ViaServer)
        {
            if (AppServices.Server.Target is not { } server)
            {
                Toast($"{person.Name} está transmitindo pelo servidor. Entre no mesmo servidor em Configurações › Servidor para assistir.", ToastKind.Info,
                    "Configurações", () => OpenSettings(SettingsTab.Server));
                return;
            }
            ShowForWatching();
            WatchPage.ConnectToServer(server, person.Id, person.Name, person.LiveMode);
            return;
        }
        if (person.WatchAddress is not { } address) return;
        ShowForWatching();
        WatchPage.ConnectTo(address, person.LiveMode, person.WatchPort, person.Id);
    }

    /// <summary>
    /// (1.7.1) Assistir não tira você da chamada: a transmissão entra no quadro da pessoa. Fora da chamada (e com o player
    /// numa janela própria), a tela Assistir mostra o andamento da conexão.
    /// </summary>
    private void ShowForWatching()
    {
        if (PlayersShown || (AppServices.Room.InVoice && !AppServices.Settings.Current.PlayerInOwnWindow))
        {
            ShowFromTray();
            if (!AppServices.Settings.Current.PlayerInOwnWindow) OpenCall();
        }
        else ShowFromTray(WatchPage);
    }

    /// <summary>O servidor em uso mudou: a linha da rede, a pílula e o que a sala sabe da transmissão.</summary>
    private void OnServerChanged()
    {
        ShowNetworkLine();
        RefreshStatus();
        PushRoomState();
        NetworkStatusChanged?.Invoke();
    }

    /// <summary>Corta o texto num limite sem partir um emoji no meio.</summary>
    private static string Preview(string text, int max)
    {
        text = text.ReplaceLineEndings(" ");
        if (text.Length <= max) return text;
        var cut = max;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    /// <summary>Conta para a sala o que este PC está fazendo (transmitindo o quê, assistindo).</summary>
    private void PushRoomState()
    {
        if (AppServices.DemoMode) return;
        var transmit = _transmit;
        var live = transmit?.IsRunning == true;
        var settings = AppServices.Settings.Current;
        // Pelo servidor (1.4.1), quem está nele pede a transmissão ao servidor (com a senha dele, sem o PIN). Só depois que
        // ela já chegou lá: antes disso, quem assiste entra direto no IP deste PC.
        var viaServer = live && transmit!.LiveViaServer;
        AppServices.Room.UpdateLocal(new RoomLocalState(
            settings.DeviceName,
            Live: live,
            LiveMode: transmit?.LiveMode ?? StreamMode.Screen,
            LiveAudio: live && transmit!.LiveAudio,
            LiveCamera: live && transmit!.LiveCamera,
            Viewers: live ? transmit!.Viewers : 0,
            PinRequired: live && !viaServer && transmit!.LivePinRequired,
            LiveAddress: live ? transmit!.LiveAddress : null,
            Watching: IsWatching,
            ControlPort: settings.ControlPort,
            LiveViaServer: viaServer,
            // (1.6.0) Todos os IPs da transmissão (quem assiste escolhe a rede) e, se for só para membros, de qual servidor.
            LiveAddresses: live ? transmit!.LiveAddresses : null), live ? transmit!.LiveScope : null);
    }

    private static MenuItem TrayItem(string text, string glyph, Action action, bool? isChecked = null)
    {
        var item = new MenuItem { Header = text, Tag = glyph };
        if (isChecked is not null) item.IsChecked = isChecked.Value;
        item.Click += (_, _) => action();
        return item;
    }

    public async Task StopAllAsync()
    {
        if (_transmit is not null) await _transmit.StopAsync();
        if (_watch is not null) await _watch.ShutdownAsync();
        await AppServices.Room.StopAsync();
        await AppServices.Server.StopAsync();
    }

    /// <summary>Encerramento limpo: para captura, encoder, sockets e áudio antes de fechar.</summary>
    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_cleanedUp) return;
        e.Cancel = true;
        if (!_exitRequested && TrayEnabled)
        {
            // Fechar pelo X (ou Alt+F4) só esconde: a transmissão, a voz e o chat continuam.
            HideToTray();
            return;
        }
        _exitRequested = true; // a transmissão e o player que fecham agora não trazem a janela de volta
        IsEnabled = false;
        _networkTimer.Stop();
        _updateTimer.Stop();
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        try { await StopAllAsync(); }
        catch (Exception exception) { Log.Error("Falha ao encerrar", exception); }
        _cleanedUp = true;
        Close();
    }
}
