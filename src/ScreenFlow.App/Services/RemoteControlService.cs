using System.Windows.Threading;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Control;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) O controle remoto do PC no lado de quem transmite: liga o <see cref="RemoteControlHost"/> à transmissão em
/// andamento, guarda os pedidos de quem quer controlar e registra a tecla de pânico enquanto há transmissão. Nada é
/// liberado sozinho: só as ações de quem transmite (<see cref="Approve"/>, <see cref="Grant"/>, <see cref="SetGamepad"/>)
/// ligam alguma coisa, e mouse, teclado e controle de jogo são escolhidos um a um.
/// </summary>
/// <remarks>
/// (Segurança) Os pedidos esperam até <see cref="RemoteControlRequests.PendingTimeout"/>; quem foi recusado
/// (<see cref="Deny"/>) não pede de novo por <see cref="RemoteControlRequests.DenyCooldown"/>; uma liberação pode ter prazo;
/// e pedidos, liberações, cortes e recusas ficam num registro na memória (<see cref="History"/>), além do Log.
/// </remarks>
public sealed class RemoteControlService(Dispatcher dispatcher)
{
    private readonly ViGEmGamepadFactory _pads = new();
    private readonly RemoteControlRequests _requests = new();
    private RemoteControlHost? _host;
    private HostSession? _session;
    private PanicHotkey? _panic;
    private Windows.RemotePointerOverlay? _pointers;
    private DispatcherTimer? _holdWatch;

    /// <summary>Ponto de integração com os cargos do servidor: a permissão "liberar controle remoto". O padrão deixa o host decidir.</summary>
    public IRemoteControlAuthority Authority { get; set; } = new HostOnlyAuthority();

    /// <summary>Mudou quem está liberado, quem pediu ou a transmissão. Na thread da interface.</summary>
    public event Action? Changed;

    /// <summary>O host apertou a tecla de pânico: tudo foi cortado. Na thread da interface.</summary>
    public event Action? PanicPressed;

    public bool Active => _session is not null;
    public bool PanicRegistered => _panic?.Registered == true;
    public bool DriverInstalled => GamepadDriverInstaller.IsInstalled();

    /// <summary>Quem controla o mouse ou o teclado agora.</summary>
    public IReadOnlyList<ControlGrantInfo> Grants => _host?.Grants ?? [];

    /// <summary>Todo mundo com alguma coisa liberada, inclusive quem só tem o controle de jogo.</summary>
    public IReadOnlyList<ControlGrantInfo> AllGrants => _host?.AllGrants ?? [];

    /// <summary>Os pedidos esperando resposta (do mais antigo para o mais novo).</summary>
    public IReadOnlyList<RemoteControlRequest> Pending => _requests.Pending;

    /// <summary>O registro de pedidos, liberações, cortes e recusas desde que o app abriu (do mais antigo para o mais novo).</summary>
    public IReadOnlyList<RemoteControlLogEntry> History => _requests.History;

    public IReadOnlyList<ViewerInfo> Viewers => _session?.Viewers.Where(v => !v.IsServer && v.State == ViewerState.Streaming).ToArray() ?? [];

    public RemoteControlScope ScopeOf(Guid id) => _host?.ScopeOf(id) ?? RemoteControlScope.None;

    /// <summary>Quando a liberação desta pessoa vence (null: sem prazo).</summary>
    public DateTimeOffset? ExpiresAt(Guid id)
        => _host?.ExpiresAt(id) is { } until ? DateTimeOffset.Now + TimeSpan.FromMilliseconds(until - Environment.TickCount64) : null;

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
        // (1.7.6) Uma vez por segundo: quem ficou com o ponteiro real de quem transmite por um botão que nunca foi solto perde a
        // vez. (Segurança) No mesmo tique vencem as liberações com prazo e os pedidos sem resposta.
        _holdWatch = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _holdWatch.Tick += (_, _) => Tick();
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
        _requests.ClearPending();
        Changed?.Invoke();
    }

    private void Tick()
    {
        if (_host is not { } host) return;
        var now = DateTimeOffset.Now;
        var changed = false;
        foreach (var expired in host.Tick(Environment.TickCount64))
        {
            // O host já cortou: só falta a pessoa ficar sabendo.
            _session?.RevokeControl(expired.ViewerId, includeGamepad: true);
            _requests.Record(now, expired.ViewerId, expired.Name, expired.Scope, RemoteControlAction.GrantExpired);
            changed = true;
        }
        foreach (var request in _requests.Tick(now))
        {
            Log.Info($"Controle remoto: o pedido de {request.Name} ficou sem resposta e expirou.");
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    private void OnRequested(RemoteControlRequest request) => dispatcher.BeginInvoke(() =>
    {
        if (_session is null) return;
        switch (_requests.Submit(request))
        {
            case RequestOutcome.Blocked:
                // (Segurança) Recusado há pouco: nem aparece; a pessoa recebe "recusado" de novo.
                _session.DenyControl(request.ViewerId);
                return;
            case RequestOutcome.New:
                Log.Info($"Controle remoto: {request.Name} ({request.Address}, {(request.IdentityVerified ? "identidade conferida" : "nome não conferido")}) pediu {request.Scopes}.");
                Changed?.Invoke();
                // Vai mesmo com a janela do controle remoto aberta: quem assina decide se mostra.
                RequestArrived?.Invoke(request);
                return;
            default:
                Changed?.Invoke();
                return;
        }
    });

    /// <summary>
    /// (1.6.3) Alguém pediu para controlar o PC (uma vez por pedido novo; repetidos e reconexões dentro do prazo não avisam de
    /// novo). Dispara mesmo com a janela do controle remoto aberta: quem assina decide se mostra. Na thread da interface.
    /// </summary>
    public event Action<RemoteControlRequest>? RequestArrived;

    /// <summary>A transmissão em andamento é de tela (só nela o mouse tem onde andar).</summary>
    public bool ScreenLive => _session?.Mode == Core.Media.StreamMode.Screen;

    private void OnViewersChanged() => dispatcher.BeginInvoke(() =>
    {
        var present = Viewers.Select(v => v.Id).ToHashSet();
        foreach (var request in _requests.Pending.Where(r => !present.Contains(r.ViewerId))) _requests.Forget(request.ViewerId);
        Changed?.Invoke();
    });

    private string NameOf(Guid viewerId)
        => Viewers.FirstOrDefault(v => v.Id == viewerId)?.Name ?? _requests.Find(viewerId)?.Name ?? string.Empty;

    /// <summary>
    /// Quem transmite aprova um pedido (ou libera sem pedido): vale exatamente <paramref name="scopes"/> (mouse, teclado e
    /// controle de jogo, cada um à parte), com prazo opcional. Vazio é o mesmo que cortar tudo.
    /// </summary>
    public GrantOutcome? Approve(Guid viewerId, RemoteControlScope scopes, TimeSpan? duration = null)
    {
        scopes &= RemoteControlScope.All;
        var name = NameOf(viewerId);
        long? expires = duration is { } d && d > TimeSpan.Zero ? Environment.TickCount64 + (long)d.TotalMilliseconds : null;
        var outcome = _session?.GrantControl(viewerId, scopes, expires);
        var now = DateTimeOffset.Now;
        if (outcome is GrantOutcome.Granted or GrantOutcome.GrantedWithoutGamepad)
        {
            if (scopes == RemoteControlScope.None)
            {
                _requests.Forget(viewerId);
                _requests.Record(now, viewerId, name, RemoteControlScope.None, RemoteControlAction.Revoked);
            }
            else _requests.Approve(viewerId, name, scopes, now);
        }
        Changed?.Invoke();
        return outcome;
    }

    /// <summary>Quem transmite libera (ou muda) o controle de uma pessoa: o mesmo que <see cref="Approve"/> sem prazo.</summary>
    public GrantOutcome? Grant(Guid viewerId, RemoteControlScope scope) => Approve(viewerId, scope);

    /// <summary>
    /// (Segurança) Quem transmite recusa o pedido: quem pediu fica sabendo e não pode pedir de novo por
    /// <see cref="RemoteControlRequests.DenyCooldown"/>. O que já estava liberado não muda.
    /// </summary>
    public void Deny(Guid viewerId)
    {
        var request = _requests.Deny(viewerId, NameOf(viewerId), DateTimeOffset.Now);
        _session?.DenyControl(viewerId);
        Log.Info($"Controle remoto: pedido de {request?.Name ?? NameOf(viewerId)} recusado.");
        Changed?.Invoke();
    }

    /// <summary>(1.7.7) Liga ou desliga só o controle de jogo de uma pessoa (mouse e teclado ficam como estão).</summary>
    public GrantOutcome? SetGamepad(Guid viewerId, bool enabled)
    {
        var outcome = _session?.SetGamepadControl(viewerId, enabled);
        if (outcome is GrantOutcome.Granted or GrantOutcome.GrantedWithoutGamepad)
            _requests.Record(DateTimeOffset.Now, viewerId, NameOf(viewerId), RemoteControlScope.Gamepad, enabled ? RemoteControlAction.Granted : RemoteControlAction.Revoked);
        Changed?.Invoke();
        return outcome;
    }

    /// <summary>Corta o mouse e o teclado de uma pessoa; com <paramref name="includeGamepad"/>, também o controle de jogo dela.</summary>
    public void Revoke(Guid viewerId, bool includeGamepad = false)
    {
        var before = ScopeOf(viewerId);
        _session?.RevokeControl(viewerId, includeGamepad);
        var cut = before & ~ScopeOf(viewerId);
        if (cut != RemoteControlScope.None) _requests.Record(DateTimeOffset.Now, viewerId, NameOf(viewerId), cut, RemoteControlAction.Revoked);
        Changed?.Invoke();
    }

    /// <summary>Corta todo o controle na hora (botão da janela ou tecla de pânico).</summary>
    public void RevokeAll()
    {
        var had = AllGrants;
        _session?.RevokeAllControl();
        var now = DateTimeOffset.Now;
        foreach (var grant in had) _requests.Record(now, grant.ViewerId, grant.Name, grant.Scope, RemoteControlAction.CutAll);
        Changed?.Invoke();
    }

    private void Panic() => dispatcher.BeginInvoke(() =>
    {
        RevokeAll();
        PanicPressed?.Invoke();
    }, DispatcherPriority.Send);
}
