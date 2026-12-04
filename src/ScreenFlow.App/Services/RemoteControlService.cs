using System.Windows.Threading;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Control;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) O controle remoto do PC no lado de quem transmite: liga o <see cref="RemoteControlHost"/> à transmissão em
/// andamento, guarda os pedidos de quem quer controlar e registra a tecla de pânico enquanto há transmissão. Nada é
/// liberado sozinho: só os botões da janela "Controle remoto" (ações de quem transmite) chamam <see cref="Grant"/>.
/// </summary>
public sealed class RemoteControlService(Dispatcher dispatcher)
{
    private readonly ViGEmGamepadFactory _pads = new();
    private RemoteControlHost? _host;
    private HostSession? _session;
    private PanicHotkey? _panic;
    private Windows.RemotePointerOverlay? _pointers;
    private DispatcherTimer? _holdWatch;
    private readonly Dictionary<Guid, (string Name, bool Gamepad)> _requests = [];

    /// <summary>Ponto de integração com os cargos do servidor: a permissão "liberar controle remoto". O padrão deixa o host decidir.</summary>
    public IRemoteControlAuthority Authority { get; set; } = new HostOnlyAuthority();

    /// <summary>Mudou quem está liberado, quem pediu ou a transmissão. Na thread da interface.</summary>
    public event Action? Changed;

    /// <summary>O host apertou a tecla de pânico: tudo foi cortado. Na thread da interface.</summary>
    public event Action? PanicPressed;

    public bool Active => _session is not null;
    public bool PanicRegistered => _panic?.Registered == true;
    public bool DriverInstalled => GamepadDriverInstaller.IsInstalled();
    public IReadOnlyList<ControlGrantInfo> Grants => _host?.Grants ?? [];
    public IReadOnlyDictionary<Guid, (string Name, bool Gamepad)> Requests => _requests;
    public IReadOnlyList<ViewerInfo> Viewers => _session?.Viewers.Where(v => !v.IsServer && v.State == ViewerState.Streaming).ToArray() ?? [];

    public RemoteControlScope ScopeOf(Guid id) => _host?.ScopeOf(id) ?? RemoteControlScope.None;

    /// <summary>A transmissão começou: o controle remoto passa a existir (tudo desligado) e a tecla de pânico vale.</summary>
    public void Attach(HostSession session)
    {
        Detach();
        // (Segurança) O mouse só anda dentro do que está sendo transmitido.
        _host = new RemoteControlHost(new SendInputInjector(), _pads, Authority, () => session.InputArea);
        _host.Changed += () => dispatcher.BeginInvoke(() => Changed?.Invoke());
        _session = session;
        // (1.7.5) Cada pessoa que controla o mouse ganha uma seta própria por cima da tela (o ponteiro de quem transmite não é usado).
        _pointers = new Windows.RemotePointerOverlay(_host);
        session.RemoteInput = _host;
        // (1.7.6) Uma vez por segundo: quem ficou com o ponteiro real de quem transmite por um botão que nunca foi solto perde a vez.
        var host = _host;
        _holdWatch = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _holdWatch.Tick += (_, _) => host.Tick(Environment.TickCount64);
        _holdWatch.Start();
        session.ControlRequested += OnRequested;
        session.ViewersChanged += OnViewersChanged;
        try { _panic = new PanicHotkey(Panic); }
        catch (Exception exception) { Log.Warn($"Tecla de pânico indisponível: {exception.Message}"); }
        Changed?.Invoke();
    }

    /// <summary>A transmissão acabou (ou o app vai fechar): corta tudo e solta a tecla de pânico.</summary>
    public void Detach()
    {
        if (_session is { } session)
        {
            session.ControlRequested -= OnRequested;
            session.ViewersChanged -= OnViewersChanged;
            session.RevokeAllControl();
            session.RemoteInput = null;
        }
        _session = null;
        _holdWatch?.Stop();
        _holdWatch = null;
        _panic?.Dispose();
        _panic = null;
        _pointers?.Dispose();
        _pointers = null;
        _host?.Dispose();
        _host = null;
        _requests.Clear();
        Changed?.Invoke();
    }

    private void OnRequested(Guid id, string name, bool gamepad) => dispatcher.BeginInvoke(() =>
    {
        if (_session is null) return;
        var fresh = !_requests.ContainsKey(id);
        _requests[id] = (name, gamepad);
        Changed?.Invoke();
        if (fresh) RequestArrived?.Invoke(name);
    });

    /// <summary>
    /// (1.6.3) Alguém pediu para controlar o PC (uma vez por pedido novo). Antes o pedido só aparecia com a janela do
    /// controle remoto aberta: quem transmitia nem ficava sabendo. Na thread da interface.
    /// </summary>
    public event Action<string>? RequestArrived;

    /// <summary>A transmissão em andamento é de tela (só nela o mouse tem onde andar).</summary>
    public bool ScreenLive => _session?.Mode == Core.Media.StreamMode.Screen;

    private void OnViewersChanged() => dispatcher.BeginInvoke(() =>
    {
        var present = Viewers.Select(v => v.Id).ToHashSet();
        foreach (var id in _requests.Keys.Where(id => !present.Contains(id)).ToList()) _requests.Remove(id);
        Changed?.Invoke();
    });

    /// <summary>Quem transmite libera (ou muda) o controle de uma pessoa.</summary>
    public GrantOutcome? Grant(Guid viewerId, RemoteControlScope scope)
    {
        var outcome = _session?.GrantControl(viewerId, scope);
        _requests.Remove(viewerId);
        Changed?.Invoke();
        return outcome;
    }

    /// <summary>(1.7.7) Liga ou desliga só o controle de jogo de uma pessoa (a janela do controle remoto, ao liberar o acesso).</summary>
    public GrantOutcome? SetGamepad(Guid viewerId, bool enabled)
    {
        var outcome = _session?.SetGamepadControl(viewerId, enabled);
        Changed?.Invoke();
        return outcome;
    }

    /// <summary>Corta o mouse e o teclado de uma pessoa; com <paramref name="includeGamepad"/>, também o controle de jogo dela.</summary>
    public void Revoke(Guid viewerId, bool includeGamepad = false)
    {
        _session?.RevokeControl(viewerId, includeGamepad);
        Changed?.Invoke();
    }

    /// <summary>A tecla de pânico desligou o controle de jogo de quem assiste (até quem transmite religar).</summary>
    public bool GamepadsPaused => _host?.GamepadsPaused == true;

    /// <summary>Quem transmite religa o controle de jogo de quem assiste depois do pânico.</summary>
    public void ResumeGamepads()
    {
        _session?.ResumeGamepads();
        Changed?.Invoke();
    }

    /// <summary>Corta todo o controle na hora (botão da janela ou tecla de pânico).</summary>
    public void RevokeAll()
    {
        _session?.RevokeAllControl();
        Changed?.Invoke();
    }

    private void Panic() => dispatcher.BeginInvoke(() =>
    {
        RevokeAll();
        PanicPressed?.Invoke();
    }, DispatcherPriority.Send);
}
