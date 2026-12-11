using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Settings;
using ScreenFlow.Infrastructure.Hardware;
using ScreenFlow.Infrastructure.Network;
using ScreenFlow.Core.Security;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Pages;

/// <summary>
/// Um pedido para assistir: direto num PC (<see cref="StreamId"/> null) ou, pelo servidor ScreenFlow (1.4.1), a
/// transmissão de alguém nele (o id da pessoa na sala) com a senha do servidor.
/// </summary>
public sealed record WatchRequest(string Host, int Port, string? StreamId = null, string? ServerPassword = null, string? Name = null, StreamMode? Mode = null, Guid? Person = null,
    string? SelfViewToken = null)
{
    /// <summary>(1.7.2) É a sua própria transmissão, vista deste PC (sem som, para não voltar o som do PC).</summary>
    public bool IsSelf => SelfViewToken is not null;

    public bool ViaServer => StreamId is not null;

    /// <summary>Identifica a transmissão (o mesmo PC pode ter várias pelo servidor).</summary>
    public string Key => StreamId is null ? $"{Host}:{Port}" : $"{Host}:{Port}/{StreamId}";

    /// <summary>Como aparece nos textos: o nome de quem transmite (pelo servidor) ou o endereço.</summary>
    public string Label => Name is { Length: > 0 } name ? name : Host;
}

/// <summary>Assistir: transmissões encontradas na rede (e no servidor), conexão pelo endereço e o resumo do que você está assistindo.</summary>
public partial class WatchPage : UserControl, IShellPage
{
    private readonly MainWindow _shell;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly ObservableCollection<SessionCard> _sessions = [];
    private DiscoveryListener? _discovery;
    /// <summary>Quantas transmissões podem ficar abertas juntas, em grade (cada uma tem seu decoder e sua conexão).</summary>
    public const int MaxGrid = 6;

    /// <summary>(1.5.0) As transmissões abertas ao mesmo tempo. A última é a que toca o som (<see cref="_active"/>).</summary>
    private readonly List<Watched> _watched = [];
    private Watched? _active;
    private UniformGrid? _sessionGrid;
    private bool _connecting;
    private bool _pulsing;

    public WatchPage(MainWindow shell)
    {
        _shell = shell;
        InitializeComponent();
        SessionList.ItemsSource = _sessions;
        _refresh.Tick += (_, _) => RefreshSessions();
        AppServices.Room.HostsChanged += () =>
        {
            if (IsLoaded) RefreshSessions();
        };
        Unloaded += async (_, _) => await StopDiscoveryAsync();
        SizeChanged += (_, _) => UpdateColumns();
        Telemetry.Updated += () =>
        {
            if (_active is not null && IsLoaded) UpdateNowCard();
        };
    }

    /// <summary>Tem um player aberto (conectando, assistindo ou tentando reconectar).</summary>
    public bool IsWatching => _watched.Count > 0;

    /// <summary>Quem e o que você está assistindo, para a dica do ícone da bandeja. Vazio sem player.</summary>
    public string WatchingSummary
    {
        get
        {
            if (_active is null) return string.Empty;
            if (_watched.Count > 1) return $"{_watched.Count} transmissões em grade";
            var player = _active.Player;
            var session = player.Session;
            var name = session.HostName.Length > 0 ? session.HostName : _active.Request.Label;
            if (session.State != ConnectionState.Connected) return $"Conectando em {name}";
            var config = session.Config;
            var mode = config?.Mode ?? player.ExpectedMode ?? StreamMode.Screen;
            return $"{name}: {StreamModes.Summary(mode, config?.AudioEnabled ?? true, config?.CameraOverlay ?? false)}";
        }
    }

    private AppSettings Settings => AppServices.Settings.Current;

    public void OnShown()
    {
        RefreshRecent();
        StartDiscovery();
        RefreshSessions();
        UpdateNowCard();
    }

    // ───────────────────────── Descoberta ─────────────────────────

    /// <summary>
    /// A sala da rede já escuta a porta de descoberta e guarda os anúncios das transmissões. Só quando ela não abriu
    /// (porta ocupada) é que esta tela tenta escutar sozinha, como nas versões 1.0.
    /// </summary>
    private void StartDiscovery()
    {
        if (_discovery is null && !AppServices.DemoMode && !AppServices.Room.IsAvailable)
        {
            var discovery = new DiscoveryListener(Settings.DiscoveryPort);
            discovery.Changed += () => Dispatcher.BeginInvoke(RefreshSessions);
            discovery.Start();
            _discovery = discovery;
        }
        _refresh.Start();
    }

    private async Task StopDiscoveryAsync()
    {
        _refresh.Stop();
        var discovery = _discovery;
        _discovery = null;
        if (discovery is not null) await discovery.DisposeAsync();
    }

    /// <summary>Atualiza os cartões no lugar (sem recriar), para não piscar a cada segundo.</summary>
    private void RefreshSessions()
    {
        IReadOnlyList<DiscoveryAnnouncement> found = AppServices.DemoMode
            ? DemoData.Sessions
            : (AppServices.Room.IsAvailable ? AppServices.Room.Hosts : _discovery?.Hosts ?? []).Select(h => h.Announcement).ToList();
        foreach (var gone in _sessions.Where(s => found.All(f => f.Key != s.Key)).ToList()) _sessions.Remove(gone);
        foreach (var announcement in found)
        {
            var card = _sessions.FirstOrDefault(s => s.Key == announcement.Key);
            if (card is null)
            {
                card = new SessionCard(announcement.Key, announcement.Address);
                var index = 0;
                while (index < _sessions.Count && string.Compare(_sessions[index].Name, announcement.HostName, StringComparison.CurrentCultureIgnoreCase) < 0) index++;
                _sessions.Insert(index, card);
            }
            card.Update(announcement, _watched.Any(w => w.Request.Key == RequestFor(announcement).Key));
        }

        var any = _sessions.Count > 0;
        SessionList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        NoSessions.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        ScanText.Text = _sessions.Count switch
        {
            0 => _discovery is null && !AppServices.Room.IsAvailable && !AppServices.DemoMode ? "Busca parada" : "Procurando…",
            1 => "1 transmissão ao vivo",
            var n => $"{n} transmissões ao vivo",
        };
        SetPulse(!any && !AppServices.DemoMode);
    }

    private void SetPulse(bool on)
    {
        if (on == _pulsing) return;
        _pulsing = on;
        ScanDot.BeginAnimation(OpacityProperty, on
            ? new DoubleAnimation(1, 0.2, TimeSpan.FromSeconds(0.8)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null);
        ScanDot.SetResourceReference(Shape.FillProperty, on ? "Accent" : "Pink");
    }

    private void SessionGrid_Loaded(object sender, RoutedEventArgs e)
    {
        _sessionGrid = sender as UniformGrid;
        UpdateColumns();
    }

    private void UpdateColumns()
    {
        if (_sessionGrid is null) return;
        _sessionGrid.Columns = ActualWidth >= 1060 ? 3 : ActualWidth >= 720 ? 2 : 1;
    }

    // ───────────────────────── Conectar ─────────────────────────

    /// <summary>Usado pela Visão geral e pelo chat da rede: conecta direto num PC (IP, ou nome do Tailscale).</summary>
    public void ConnectTo(string host, StreamMode? expectedMode = null, int? port = null, Guid? person = null)
    {
        HostBox.Text = host.Trim();
        _ = ConnectTextAsync(host, expectedMode, port, person);
    }

    /// <summary>(1.4.1) A transmissão de alguém pelo servidor ScreenFlow em uso.</summary>
    public void ConnectToServer(Services.ServerTarget server, Guid person, string name, StreamMode? expectedMode = null)
        => _ = ConnectAsync(new WatchRequest(server.Address.ToString(), server.ControlPort, person.ToString("N"), server.Password, name, expectedMode, person));

    /// <summary>
    /// (1.7.2) Ver a sua própria transmissão no seu quadro da chamada, como quem assiste vê: conecta na transmissão deste PC
    /// com a chave dela (sem PIN nem aprovação, sem contar como alguém assistindo) e sem som.
    /// </summary>
    public void WatchSelf()
    {
        var transmit = _shell.TransmitPage;
        if (!transmit.IsRunning || transmit.LiveAddress is not { } address) return;
        if (transmit.LiveMode == StreamMode.AudioOnly)
        {
            _shell.Toast("Na festa de música não há imagem para ver: quem entra ouve o som do seu PC.", ToastKind.Info);
            return;
        }
        _ = ConnectAsync(new WatchRequest(address.ToString(), transmit.ControlPort, Name: "Sua transmissão", Mode: transmit.LiveMode,
            Person: AppServices.Room.SelfId, SelfViewToken: transmit.SelfViewToken));
    }

    /// <summary>A sua transmissão acabou: fecha o player dela.</summary>
    public async Task CloseSelfViewAsync()
    {
        foreach (var watched in _watched.Where(w => w.Request.IsSelf).ToList()) await watched.Player.ShutdownAsync();
    }

    /// <summary>Você está vendo a sua própria transmissão.</summary>
    public bool WatchingSelf => _watched.Any(w => w.Request.IsSelf);

    private void Connect_Click(object sender, RoutedEventArgs e) => _ = ConnectTextAsync(HostBox.Text);

    private void HostBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = ConnectTextAsync(HostBox.Text);
    }

    private void Join_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SessionCard { Announcement: { } announcement } card) return;
        var request = RequestFor(announcement);
        if (!request.ViaServer) HostBox.Text = card.Address;
        _ = ConnectAsync(request);
    }

    /// <summary>
    /// Como conectar numa transmissão anunciada: as do servidor vão pelo servidor (o endereço já é o dele, e a senha é a
    /// do servidor em uso); as outras, direto no PC de quem transmite.
    /// </summary>
    private WatchRequest RequestFor(DiscoveryAnnouncement announcement)
        => announcement.Stream is { Length: > 0 } stream
            ? new WatchRequest(announcement.Address, announcement.ControlPort, stream, AppServices.Server.Target?.Password, announcement.HostName, announcement.Mode)
            : new WatchRequest(announcement.Address, Settings.ControlPort, Mode: announcement.Mode);

    /// <summary>O que foi digitado: um IP ou o nome de um PC (Tailscale), com ":porta" se não for a de sempre.</summary>
    private Task ConnectTextAsync(string text, StreamMode? expectedMode = null, int? port = null, Guid? person = null)
    {
        if (!LocalNetworks.TrySplitHostPort(text, port ?? Settings.ControlPort, out var host, out var parsedPort))
        {
            ShowState("Digite o IP de quem transmite (por exemplo 26.12.34.56 ou 100.64.1.2) ou o nome do PC no Tailscale.", "Danger", canCancel: false);
            HostBox.Focus();
            return Task.CompletedTask;
        }
        return ConnectAsync(new WatchRequest(host, parsedPort, Mode: expectedMode, Person: person));
    }

    private async Task ConnectAsync(WatchRequest request, bool ownWindow = false)
    {
        var host = request.Host;
        var expectedMode = request.Mode;
        if (_watched.FirstOrDefault(w => w.Request.Key == request.Key) is { } already)
        {
            already.BringToFront(_shell);
            return;
        }
        if (_watched.Count >= MaxGrid)
        {
            ShowState($"Você já está assistindo {MaxGrid} transmissões ao mesmo tempo. Feche uma para abrir outra.", "Warning", canCancel: true);
            return;
        }
        if (_connecting) return;
        _connecting = true;
        ConnectButton.IsEnabled = false;
        try
        {
            if (!request.ViaServer && !request.IsSelf)
            {
                Settings.RememberHost(request.Port == Settings.ControlPort ? host : $"{host}:{request.Port}");
                AppServices.Settings.Save();
                RefreshRecent();
            }
            ShowState(request.ViaServer ? $"Conectando em {request.Label} pelo servidor…" : $"Conectando em {host}…", "Warning", canCancel: false);

            var hardware = await AppServices.Hardware;
            var decoders = await Task.Run(HardwareDetector.SupportedDecoders);
            if (decoders.Length == 0 && expectedMode is not StreamMode.AudioOnly)
            {
                const string missing = "Nenhum decoder de vídeo foi encontrado: confira se a pasta 'ffmpeg' está junto do ScreenFlow.exe. Festas de música funcionam mesmo assim.";
                if (expectedMode is not null)
                {
                    ShowState(missing, "Danger", canCancel: false);
                    return;
                }
                _shell.Toast(missing, ToastKind.Warning);
            }

            // A grade nunca baixa a qualidade pedida ao host: o host usa o menor pedido de todos, então isso pioraria a
            // transmissão de quem mais assiste. O custo da grade é reduzido só aqui (veja ApplyGridDisplayLimit).
            // (1.6.0) Quem transmite está na sala ou num servidor seu: tenta todos os IPs dele (a rede que funcionar) e, se
            // a transmissão for só para membros, prova que você está no servidor (a chave dele e a sua assinatura).
            var live = request.ViaServer || request.IsSelf ? null : AppServices.Room.FindLiveStream(host);
            var selfId = AppServices.Room.SelfId;
            var options = new ViewerOptions(host, request.Port, Settings.DeviceName, request.ServerPassword, (float)Settings.Volume, decoders,
                // (1.7.2) Vendo a própria tela: pede o máximo, para não baixar a qualidade de quem assiste (o host usa o
                // menor pedido de todos, e o monitor transmitido pode ser maior que o principal deste PC).
                request.IsSelf ? 7680 : Math.Max(1280, hardware.MonitorWidth), request.IsSelf ? 4320 : Math.Max(720, hardware.MonitorHeight),
                request.IsSelf ? 480 : Math.Max(60, hardware.MonitorRefreshHz),
                StreamId: request.StreamId, ViaServer: request.ViaServer,
                AlternateHosts: live?.Addresses.Select(a => a.ToString()).Where(a => a != host).ToList(),
                ServerAccess: live?.ServerAccess,
                MemberProof: live?.ServerAccess is null ? null : transcript => StreamAccess.CreateMemberProof(AppServices.Signer, selfId, transcript),
                // (1.7.2) A sua transmissão: sem som (o som do PC voltaria nele mesmo) e com a chave dela.
                AudioOutput: !request.IsSelf, SelfViewToken: request.SelfViewToken,
                SpeakerId: Settings.ResolveStreamSpeaker());
            var session = new ViewerSession(options);
            var player = new PlayerView(session, request.Label, expectedMode);
            // (1.7.1) O padrão é o player dentro da chamada, no quadro de quem transmite; numa janela própria só se a pessoa
            // escolheu nas configurações ou pediu "Abrir numa janela separada" no player.
            player.PersonId = request.Person ?? live?.Person;
            var window = Settings.PlayerInOwnWindow || ownWindow ? new PlayerWindow(player) : null;
            if (window is null) player.PopOutRequested += () => _ = PopOutAsync(player);
            session.PinProvider = request.ViaServer
                ? wrong => Dispatcher.InvokeAsync(() => AskServerPassword(player, wrong)).Task
                : wrong => Dispatcher.InvokeAsync(() => PinDialog.Ask(Window.GetWindow(player) is { IsVisible: true } owner ? owner : Window.GetWindow(this), host, wrong)).Task;
            // (Segurança) Quem transmite prova quem é antes do PIN: a chave esperada é a da presença da pessoa (quando a conexão
            // vem dela) ou a fixada na primeira conexão com este endereço; a decisão de quem assiste vem pela mesma via do PIN.
            session.HostKeys = AppServices.HostKeys;
            session.ExpectedHostKey = PresenceKeyOf(request.Person ?? live?.Person);
            session.HostIdentityProvider = check => Dispatcher.InvokeAsync(() => AskHostIdentity(player, check)).Task;
            var watched = new Watched(player, window, request);
            session.StateChanged += (state, message) => Dispatcher.BeginInvoke(() => OnStateChanged(watched, state, message));
            session.StatisticsUpdated += stats => Dispatcher.BeginInvoke(() =>
            {
                if (_active == watched) Telemetry.Record(stats, session.HostName.Length > 0 ? session.HostName : host);
            });
            player.AudioFocusRequested += _ => SetActive(watched);
            player.Closed += () => Dispatcher.BeginInvoke(() => OnPlayerClosed(watched));

            _watched.Add(watched);
            // A sua própria transmissão não tira o som de quem você já está assistindo.
            if (!request.IsSelf || _active is null) SetActive(watched);
            if (window is null) _shell.AddPlayer(player);
            else window.Show();
            if (_watched.Count > 1) ArrangeGrid();
            session.Start();
            UpdateNowCard();
            RefreshSessions();
            _shell.NotifyLiveStateChanged();
        }
        catch (Exception exception)
        {
            Log.Error("Falha ao conectar", exception);
            ShowState(exception.Message, "Danger", canCancel: false);
        }
        finally
        {
            _connecting = false;
            ConnectButton.IsEnabled = true;
        }
    }

    private void OnStateChanged(Watched watched, ConnectionState state, string message)
    {
        if (!_watched.Contains(watched)) return;
        if (_active != watched)
        {
            // Uma transmissão sem som da grade caiu ou deu erro: avisa aqui, dizendo qual foi.
            var label = watched.Request.Label;
            if (state == ConnectionState.Error) ShowState($"{label}: {message}", "Danger", canCancel: false);
            else if (state == ConnectionState.Reconnecting) ShowState($"{label}: {message}", "Warning", canCancel: false);
            return;
        }
        switch (state)
        {
            case ConnectionState.Connected:
                ShowState(message, "Success", canCancel: true);
                _shell.NotifyLiveStateChanged();
                break;
            case ConnectionState.Error:
                ShowState(message, "Danger", canCancel: true);
                break;
            case ConnectionState.Closed:
                break;
            default:
                ShowState(message, "Warning", canCancel: true);
                break;
        }
        UpdateNowCard();
    }

    /// <summary>(Segurança) A chave de assinatura que a presença da pessoa anuncia (em qualquer servidor ou na sala da rede).</summary>
    /// <summary>
    /// (Revisão 1.8.0) A chave esperada do host só vem do cadastro do servidor (chave fixada do membro), nunca do que a
    /// presença anuncia: na sala da rede qualquer um pode anunciar o id de outra pessoa com a própria chave.
    /// </summary>
    private static byte[]? PresenceKeyOf(Guid? person)
        => person is { } id && id != AppServices.Room.SelfId ? AppServices.Room.AllServers.Select(s => s.PinnedSigningKeyOf(id)).FirstOrDefault(k => k is not null) : null;

    /// <summary>(Segurança) Chave nova: só avisa (e guarda). Chave trocada ou host antigo: pergunta, e o padrão é não seguir.</summary>
    private bool AskHostIdentity(PlayerView player, HostIdentityCheck check)
    {
        if (check.Decision == HostTrustDecision.New)
        {
            _shell.Toast($"Primeira conexão com {check.HostName}: a chave dele ({check.Fingerprint}) ficou guardada neste PC.", ToastKind.Info);
            return true;
        }
        return HostIdentityDialog.Ask(Window.GetWindow(player) is { IsVisible: true } owner ? owner : Window.GetWindow(this), check);
    }

    /// <summary>A senha do servidor (pedida quando faltou ou estava errada). Fica salva para as próximas vezes.</summary>
    private string? AskServerPassword(PlayerView player, bool wrong)
    {
        var target = AppServices.Server.Target;
        var password = PinDialog.Ask(Window.GetWindow(player) is { IsVisible: true } owner ? owner : Window.GetWindow(this), target?.Label ?? "ScreenFlow", wrong, server: true);
        if (password is not null && target is { ThisPc: false } && Settings.ServerRole == ServerRole.Join && Settings.ServerPassword != password)
        {
            Settings.ServerPassword = password;
            AppServices.Settings.Save();
        }
        return password;
    }

    /// <summary>
    /// (1.7.1) "Abrir numa janela separada": fecha o player da chamada e abre a mesma transmissão numa janela própria
    /// (reconecta em alguns segundos; mover o vídeo nativo de uma janela para outra não é seguro).
    /// </summary>
    private async Task PopOutAsync(PlayerView player)
    {
        if (_watched.FirstOrDefault(w => w.Player == player) is not { } watched) return;
        var request = watched.Request;
        var closed = new TaskCompletionSource();
        player.Closed += () => closed.TrySetResult();
        await player.ShutdownAsync();
        await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        // O OnPlayerClosed roda pelo Dispatcher: espera ele tirar a transmissão da lista antes de abrir de novo.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        _watched.Remove(watched);
        await ConnectAsync(request, ownWindow: true);
    }

    private void OnPlayerClosed(Watched watched)
    {
        if (!_watched.Remove(watched)) return;
        if (_watched.Count > 0)
        {
            // Sobraram outras: o som vai para a última e as que restam se reacomodam na grade.
            var next = _watched.LastOrDefault(w => !w.Request.IsSelf) ?? _watched[^1];
            if (_active == watched) SetActive(next);
            else SetActive(_active ?? next);
            if (_watched.Count > 1) ArrangeGrid();
            else ApplyGridDisplayLimit();
            UpdateNowCard();
            RefreshSessions();
            _shell.NotifyLiveStateChanged();
            return;
        }
        _active = null;
        Telemetry.EndViewer();
        StatePanel.Visibility = Visibility.Collapsed;
        UpdateNowCard();
        RefreshSessions();
        _shell.NotifyLiveStateChanged();
        _shell.ShowAfterSessionEnded(this);
    }

    /// <summary>
    /// Dá o som a uma transmissão (só uma toca por vez) e o resumo da tela passa a ser dela. Com uma só aberta ela sempre toca.
    /// </summary>
    private void SetActive(Watched watched)
    {
        if (!_watched.Contains(watched)) return;
        var changed = _active != watched;
        _active = watched;
        foreach (var other in _watched) other.Player.SetGridAudio(other == watched || _watched.Count == 1);
        if (!changed) return;
        Telemetry.EndViewer();
        UpdateNowCard();
        RefreshSessions();
    }

    /// <summary>
    /// Organiza as transmissões abertas em grade, lado a lado, na área útil do monitor onde estão (o do ScreenFlow, se
    /// as janelas ainda não tinham lugar). Cada uma recebe uma célula do mesmo tamanho.
    /// </summary>
    private void ArrangeGrid()
    {
        ApplyGridDisplayLimit();
        // (1.6.0) Na janela única a grade já é montada dentro do ScreenFlow (PlayerPane); só as janelas próprias precisam de lugar.
        var players = _watched.Where(w => w.Window is not null).Select(w => w.Window!).ToList();
        if (players.Count == 0) return;
        var anchor = Window.GetWindow(this);
        var area = ScreenArea.WorkAreaOf(anchor);
        var cells = GridLayout.Cells(players.Count, area.Width, area.Height);
        for (var i = 0; i < players.Count; i++)
        {
            var cell = cells[i];
            players[i].PlaceInGrid(new Rect(area.X + cell.X, area.Y + cell.Y, cell.Width, cell.Height));
        }
    }

    /// <summary>
    /// Com várias transmissões, cada player mostra no máximo o FPS que a grade comporta (60 até 4 telas, 30 com mais),
    /// só na exibição local: nada é pedido ao host, que continua com a qualidade escolhida para todos os espectadores.
    /// </summary>
    private void ApplyGridDisplayLimit()
    {
        var fps = _watched.Count switch { <= 1 => 0, <= 4 => 60, _ => 30 };
        foreach (var watched in _watched) watched.Player.DisplayFpsLimit = fps;
    }

    private void ArrangeGrid_Click(object sender, RoutedEventArgs e) => ArrangeGrid();

    private async void LeaveAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var watched in _watched.ToList()) await watched.Player.ShutdownAsync();
    }

    private void ShowState(string message, string brush, bool canCancel)
    {
        StatePanel.Visibility = Visibility.Visible;
        StateText.Text = message;
        StateDot.SetResourceReference(Shape.FillProperty, brush);
        CancelButton.Visibility = canCancel && _active is not null ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Content = _active?.Player.Session.State == ConnectionState.Connected ? "Sair" : "Cancelar";
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_active is { } active) await active.Player.ShutdownAsync();
    }

    private void OpenPlayer_Click(object sender, RoutedEventArgs e) => _active?.BringToFront(_shell);

    public async Task ShutdownAsync()
    {
        foreach (var watched in _watched.ToList()) await watched.Player.ShutdownAsync();
        await StopDiscoveryAsync();
    }

    private void RefreshRecent()
    {
        RecentPanel.Children.Clear();
        foreach (var host in Settings.RecentHosts.Take(6))
        {
            var chip = new Button { Content = host, Style = (Style)FindResource("ChipButton"), FontFamily = (System.Windows.Media.FontFamily)FindResource("FontMono"), ToolTip = $"Conectar em {host}" };
            chip.Click += (_, _) =>
            {
                HostBox.Text = host;
                _ = ConnectTextAsync(host);
            };
            RecentPanel.Children.Add(chip);
        }
        RecentLabel.Visibility = RecentPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (HostBox.Text.Length == 0 && Settings.RecentHosts.Count > 0) HostBox.Text = Settings.RecentHosts[0];
    }

    // ───────────────────────── Assistindo agora ─────────────────────────

    private void UpdateNowCard()
    {
        var watching = _active is not null;
        NowCard.Visibility = watching ? Visibility.Visible : Visibility.Collapsed;
        TipsCard.Visibility = watching ? Visibility.Collapsed : Visibility.Visible;
        GridActions.Visibility = GridHint.Visibility = _watched.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (_active is null) return;

        var player = _active.Player;
        var currentHost = _active.Request.Label;
        var session = player.Session;
        var mode = session.Config?.Mode ?? player.ExpectedMode ?? StreamMode.Screen;
        var name = session.HostName.Length > 0 ? session.HostName : currentHost;
        NowTitle.Text = _watched.Count > 1 ? $"{name} (+{_watched.Count - 1} em grade)" : name;
        (NowGlyph.Text, NowTile.Style) = mode switch
        {
            StreamMode.Camera => ("", (Style)FindResource("IconTileCyan")),
            StreamMode.AudioOnly => ("", (Style)FindResource("IconTilePink")),
            _ => ("", (Style)FindResource("IconTile")),
        };

        var stats = Telemetry.Viewer;
        var config = session.Config;
        NowDetail.Text = session.State switch
        {
            ConnectionState.Connected when mode == StreamMode.AudioOnly => $"Festa de música · {currentHost}",
            ConnectionState.Connected when config is not null => $"{StreamModes.Label(mode, config.CameraOverlay)} · {config.Width} × {config.Height} · {Quality.CodecLabel(config.Codec)} · {currentHost}",
            ConnectionState.Connected => $"{StreamModes.Label(mode)} · {currentHost}",
            ConnectionState.WaitingApproval => "Esperando o anfitrião aprovar a entrada…",
            ConnectionState.Reconnecting => "A conexão caiu, reconectando…",
            ConnectionState.Error => "Não foi possível conectar. Veja o aviso no player.",
            _ => $"Conectando em {currentHost}…",
        };

        if (mode == StreamMode.AudioOnly)
        {
            NowStat1Label.Text = "Buffer";
            NowStat1.Text = stats is null ? "—" : $"{stats.AudioBufferMs:0} ms";
            NowStat2Label.Text = "Áudio";
            NowStat2.Text = stats is null ? "—" : $"{stats.AudioKbps:0}k";
        }
        else
        {
            NowStat1Label.Text = "FPS";
            NowStat1.Text = stats is null ? "—" : $"{stats.Fps:0}";
            NowStat2Label.Text = "Mbps";
            NowStat2.Text = stats is null ? "—" : $"{stats.BitrateMbps:0.#}";
        }
        NowStat3.Text = stats is null ? "—" : $"{stats.RoundTripMs:0} ms";
    }

    /// <summary>Uma transmissão aberta: a janela do player e o pedido que a abriu.</summary>
    private sealed class Watched(PlayerView player, PlayerWindow? window, WatchRequest request)
    {
        public PlayerView Player { get; } = player;
        /// <summary>A janela própria do player (null no modo janela única: ele está dentro do ScreenFlow).</summary>
        public PlayerWindow? Window { get; } = window;
        public WatchRequest Request { get; } = request;

        public void BringToFront(MainWindow shell)
        {
            if (Window is not null) Window.BringToFront();
            else shell.ShowPlayers();
        }
    }

    /// <summary>Cartão de uma transmissão encontrada na rede (ou no servidor).</summary>
    public sealed class SessionCard(string key, string address) : INotifyPropertyChanged
    {
        private string _name = address;
        private bool _viaServer;
        private StreamMode _mode;
        private int _viewers;
        private bool _pin;
        private bool _camera;
        private bool _current;

        public string Key { get; } = key;
        public string Address { get; } = address;
        public DiscoveryAnnouncement? Announcement { get; private set; }
        /// <summary>(1.4.1) A transmissão está no servidor ScreenFlow.</summary>
        public bool ViaServer { get => _viaServer; private set => Set(ref _viaServer, value, nameof(ViaServer), nameof(PlaceText), nameof(PinLabel), nameof(NetworkLabel), nameof(HasNetwork)); }
        /// <summary>Onde está: o servidor (pelo nome dele) ou o endereço do PC.</summary>
        /// <summary>(1.5.1) Por qual rede a transmissão está: Tailscale, Radmin VPN ou rede local (vazio pelo servidor ou em outra rede).</summary>
        public string NetworkLabel
        {
            get
            {
                if (_viaServer || !System.Net.IPAddress.TryParse(Address, out var ip)) return string.Empty;
                var kind = LocalNetworks.Classify(null, null, ip);
                return kind == NetworkKind.Other ? string.Empty : LocalNetworks.Label(kind);
            }
        }
        public bool HasNetwork => NetworkLabel.Length > 0;
        public string PlaceText => _viaServer ? $"pelo servidor {Announcement?.Via ?? Address}" : Address;
        /// <summary>O que protege a transmissão: a senha do servidor ou o PIN de quem transmite.</summary>
        public string PinLabel => _viaServer ? "Senha" : "PIN";
        public string Name { get => _name; private set => Set(ref _name, value, nameof(Name)); }
        public StreamMode Mode { get => _mode; private set => Set(ref _mode, value, nameof(Mode), nameof(IsScreen), nameof(IsCamera), nameof(IsParty), nameof(ModeLabel), nameof(ActionText)); }
        public bool PinRequired { get => _pin; private set => Set(ref _pin, value, nameof(PinRequired)); }
        public bool IsScreen => Mode == StreamMode.Screen;
        public bool IsCamera => Mode == StreamMode.Camera;
        public bool IsParty => Mode == StreamMode.AudioOnly;
        public string ModeLabel => StreamModes.Label(Mode, _camera);
        public string ViewersText => _viewers switch { 0 => "ninguém ainda", 1 => "1 assistindo", var n => $"{n} assistindo" };
        public string ActionText => _current ? "Abrir o player" : Mode == StreamMode.AudioOnly ? "Entrar na festa" : "Assistir";

        public void Update(DiscoveryAnnouncement announcement, bool current)
        {
            Announcement = announcement;
            ViaServer = announcement.Stream is { Length: > 0 };
            Name = announcement.HostName;
            Mode = announcement.Mode;
            Set(ref _camera, announcement.CameraOverlay, nameof(ModeLabel));
            PinRequired = announcement.PinRequired;
            Set(ref _viewers, announcement.Viewers, nameof(ViewersText));
            Set(ref _current, current, nameof(ActionText));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set<T>(ref T field, T value, params string[] names)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
