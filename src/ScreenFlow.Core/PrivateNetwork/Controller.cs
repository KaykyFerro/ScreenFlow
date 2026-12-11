using System.Net;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.Core.PrivateNetwork;

/// <summary>Quem a máquina é na rede privada neste momento. Uma rede por vez: ou hospeda uma, ou entra na de outra pessoa.</summary>
public enum NetworkRole { None, Host, Guest }

/// <summary>O que o controlador precisa do sistema (no Windows: UDP, Wintun e UPnP; nos testes: memória).</summary>
public interface INetworkPlatform
{
    /// <summary>Abre o socket UDP do túnel. Porta 0 = qualquer porta livre.</summary>
    IDatagramTransport OpenTransport(int port);

    /// <summary>Cria a interface virtual com o endereço dado dentro do prefixo. Lança se o sistema recusar.</summary>
    IPacketDevice OpenDevice(Ipv4Prefix prefix, uint address, int mtu);

    /// <summary>Os endereços que o convite anuncia (IPv6 estável, porta mapeada confirmada, IPv4 público, LAN), na ordem de tentativa.</summary>
    IReadOnlyList<IPEndPoint> InviteEndpoints(int port, IPEndPoint? mapped, Ipv4Prefix ownPrefix);

    /// <summary>Redes que este PC já usa (para o prefixo virtual não colidir com elas).</summary>
    IReadOnlyList<Ipv4Prefix> LocalNetworks();

    /// <summary>Tenta mapear a porta UDP no roteador (UPnP) e devolve o endereço público só se o mapeamento foi confirmado.</summary>
    Task<IPEndPoint?> MapPortAsync(int port, CancellationToken cancellation);

    /// <summary>Desfaz o mapeamento de porta (se houve) e para a renovação. Seguro de chamar sem mapeamento.</summary>
    Task ReleasePortAsync();
}

public sealed record MemberView(
    string Id, string Name, string Fingerprint, PeerState State, string Address, PathKind Path, double? RttMs,
    DateTimeOffset? LastSeen, long BytesIn, long BytesOut, MemberPermissions Permissions);

public sealed record InviteView(string Id, DateTimeOffset Created, DateTimeOffset Expires, int MaxUses, int Uses, bool Revoked, bool RequiresApproval, bool Valid);

public sealed record RemotePeerView(string Name, bool Online, string Address);

/// <summary>Tudo que a tela mostra, já em texto e sem segredos (nenhum token, chave privada ou segredo de convite).</summary>
public sealed record NetworkSnapshot(
    NetworkRole Role,
    string? NetworkName,
    string? Prefix,
    string? OwnAddress,
    string? HostFingerprint,
    ConnectionState Connection,
    PathKind Path,
    double? RttMs,
    long BytesIn,
    long BytesOut,
    bool Paused,
    int Port,
    bool PortMapped,
    IReadOnlyList<MemberView> Members,
    IReadOnlyList<InviteView> Invites,
    IReadOnlyList<RemotePeerView> RemotePeers,
    string? Notice = null,
    /// <summary>O endereço do anfitrião dentro da rede virtual: é ele que os outros recursos do ScreenFlow (servidor, sala, transmissão) usam para chegar no anfitrião.</summary>
    string? HostAddress = null)
{
    public static NetworkSnapshot Idle { get; } = new(NetworkRole.None, null, null, null, null, ConnectionState.Stopped, PathKind.None, null, 0, 0, false, 0, false, [], [], []);
}

public enum ControllerError { None, Busy, NoIdentity, PrefixUnavailable, DeviceFailed, InvalidInvite, NotHosting, NotFound, InviteLimit, Failed }

public sealed record ControllerResult(bool Ok, ControllerError Error = ControllerError.None, string? Message = null)
{
    public static readonly ControllerResult Success = new(true);
    public static ControllerResult Fail(ControllerError error, string message) => new(false, error, message);
}

public sealed record InviteCreated(bool Ok, string? Link, DateTimeOffset? Expires, string? Message);

public sealed record JoinResult(bool Ok, JoinOutcomeKind Outcome, string Message);

/// <summary>
/// O cérebro que o serviço do Windows hospeda: abre uma rede (anfitrião) ou entra na de outra pessoa (convidado),
/// e responde com o estado <b>medido</b>. Não conhece Windows: o sistema entra por <see cref="INetworkPlatform"/>, então
/// tudo aqui roda e é testado no Linux com adaptadores em memória. Uma rede por vez.
/// </summary>
public sealed class NetworkController : IAsyncDisposable
{
    private readonly INetworkPlatform _platform;
    private readonly NetworkStore _store;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SpaceSigner? _signer;

    private NetworkHost? _host;
    private IDatagramTransport? _hostTransport;
    private IDisposable? _autosave;
    private HostSettings? _hostSettings;
    private IPEndPoint? _mapped;

    private NetworkGuest? _guest;
    private IPacketDevice? _guestDevice;

    public NetworkController(INetworkPlatform platform, NetworkStore store, TimeProvider? time = null)
    {
        _platform = platform;
        _store = store;
        _time = time ?? TimeProvider.System;
    }

    public event Action? Changed;

    public NetworkRole Role => _host is not null ? NetworkRole.Host : _guest is not null ? NetworkRole.Guest : NetworkRole.None;

    private SpaceSigner Identity() => _signer ??= _store.LoadOrCreateIdentity();

    // ───────────────────────── anfitrião ─────────────────────────

    /// <summary>Abre a rede. <paramref name="prefix"/> null = escolhe um livre dentro de 10.0.0.0/8 (sem colidir com redes do PC e do Radmin/Tailscale).</summary>
    /// <param name="publicAddress">O IPv4 público que a pessoa informou (porta encaminhada no modem): entra no convite depois dos endereços já conhecidos.</param>
    /// <param name="useUpnp">Pedir ao roteador (UPnP) para abrir a porta UDP. Desligado por padrão: abrir porta no roteador é uma escolha da pessoa.</param>
    public async Task<ControllerResult> StartHostAsync(string? name, Ipv4Prefix? prefix, int port, CancellationToken cancellation, bool useUpnp = false, System.Net.IPAddress? publicAddress = null)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (Role != NetworkRole.None) return ControllerResult.Fail(ControllerError.Busy, "Já existe uma rede aberta neste PC. Feche-a antes de abrir outra.");
            SpaceSigner signer;
            try { signer = Identity(); }
            catch (IdentityUnreadableException e) { return ControllerResult.Fail(ControllerError.NoIdentity, e.Message); }

            var settings = _store.LoadHostSettings();
            var chosen = prefix ?? settings?.Prefix ?? PrefixPicker.Pick(_platform.LocalNetworks());
            if (chosen is not { } finalPrefix) return ControllerResult.Fail(ControllerError.PrefixUnavailable, "Não achei uma faixa de endereços livre para a rede virtual.");
            if (!IsAcceptablePrefix(finalPrefix, _platform.LocalNetworks(), out var why)) return ControllerResult.Fail(ControllerError.PrefixUnavailable, why);

            var cleanName = Invite.CleanNetworkName(name ?? settings?.NetworkName);
            var networkId = settings?.NetworkId ?? System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            var wantedPort = settings?.Port is > 0 and < 65536 ? settings.Port : port;

            IDatagramTransport? transport = null;
            IPacketDevice? device = null;
            try
            {
                transport = OpenPreferredTransport(wantedPort);
                var leases = new LeaseTable(finalPrefix);
                device = _platform.OpenDevice(finalPrefix, leases.HostAddress, NetProtocol.DefaultMtu);
                var members = new MemberBook(leases);
                var invites = new InviteBook();
                _store.LoadInto(invites);
                _store.LoadInto(members);
                var actualPort = transport.LocalEndPoint.Port;
                _mapped = useUpnp ? await _platform.MapPortAsync(actualPort, cancellation).ConfigureAwait(false) : null;
                var mapped = _mapped;
                var host = new NetworkHost(new HostOptions
                {
                    Signer = signer, Transport = transport, Device = device, NetworkName = cleanName, NetworkId = networkId, Leases = leases,
                    Members = members, Invites = invites, Time = _time,
                    Candidates = () => CandidateGatherer.WithManualPublic(_platform.InviteEndpoints(actualPort, mapped, finalPrefix), publicAddress, actualPort),
                });
                _hostSettings = new HostSettings(cleanName, networkId, finalPrefix, actualPort, settings?.Created ?? _time.GetUtcNow());
                _store.SaveHostSettings(_hostSettings);
                _autosave = _store.AutoSave(invites, members);
                host.PeersChanged += RaiseChanged;
                host.Start();
                _host = host;
                _hostTransport = transport;
                transport = null;
                device = null; // a posse passou para o host
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return ControllerResult.Fail(ControllerError.DeviceFailed, e.Message);
            }
            finally
            {
                device?.Dispose();
                transport?.Dispose();
            }
            RaiseChanged();
            return ControllerResult.Success;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// A porta UDP que o anfitrião tenta primeiro quando ninguém escolheu uma (e a rede nunca foi aberta): fixa, para o guia do modem poder
    /// mostrar o número antes de abrir a rede. Se estiver ocupada, o sistema escolhe outra (o convite e a tela mostram a porta real).
    /// </summary>
    public const int DefaultHostPort = 47820;

    private IDatagramTransport OpenPreferredTransport(int wanted)
    {
        if (wanted != 0) return _platform.OpenTransport(wanted);
        try { return _platform.OpenTransport(DefaultHostPort); }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException)
        {
            return _platform.OpenTransport(0);
        }
    }

    /// <summary>Prefixos aceitos: dentro de 10.0.0.0/8, tamanho entre /8 e /30 (a máscara que o serviço aceita) e sem colidir com redes do PC.</summary>
    public static bool IsAcceptablePrefix(Ipv4Prefix prefix, IEnumerable<Ipv4Prefix> localNetworks, out string reason)
    {
        reason = "";
        if (prefix.Length is < 8 or > 30) { reason = "A máscara da rede virtual precisa estar entre /8 e /30."; return false; }
        var ten = new Ipv4Prefix(0x0A000000, 8);
        if (!ten.Contains(prefix.Network) || !ten.Contains(prefix.Last)) { reason = "A rede virtual só pode usar endereços 10.x.x.x."; return false; }
        if (PrefixPicker.FindConflict(prefix, localNetworks) is { } conflict) { reason = $"A faixa {prefix} colide com uma rede deste PC ({conflict})."; return false; }
        return true;
    }

    public async Task<ControllerResult> StopHostAsync(bool forget)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_host is null) return ControllerResult.Fail(ControllerError.NotHosting, "Nenhuma rede aberta como anfitrião.");
            await TearDownHostAsync().ConfigureAwait(false);
            if (forget) _store.DeleteHost();
            RaiseChanged();
            return ControllerResult.Success;
        }
        finally { _gate.Release(); }
    }

    private async Task TearDownHostAsync()
    {
        var host = _host;
        _host = null;
        if (host is not null)
        {
            host.PeersChanged -= RaiseChanged;
            await host.DisposeAsync().ConfigureAwait(false);
        }
        _autosave?.Dispose();
        _autosave = null;
        _hostTransport?.Dispose();
        _hostTransport = null;
        _mapped = null;
        try { await _platform.ReleasePortAsync().ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log.Warn($"Rede privada: não consegui desfazer o mapeamento de porta ({e.GetType().Name})."); }
    }

    public InviteCreated CreateInvite(TimeSpan lifetime, int maxUses, bool requiresApproval)
    {
        if (_host is null) return new InviteCreated(false, null, null, "Abra a rede antes de criar um convite.");
        if (lifetime < TimeSpan.FromMinutes(1) || lifetime > TimeSpan.FromDays(30) || maxUses is < 1 or > 100)
            return new InviteCreated(false, null, null, "Validade de 1 minuto a 30 dias e de 1 a 100 usos.");
        var created = _host.CreateInvite(lifetime, maxUses, requiresApproval);
        if (created is null) return new InviteCreated(false, null, null, "Há convites demais ativos: revogue algum antes de criar outro.");
        RaiseChanged();
        return new InviteCreated(true, created.Value.Link, created.Value.Invite.Expires, null);
    }

    public ControllerResult RevokeInvite(string id)
        => _host is null ? ControllerResult.Fail(ControllerError.NotHosting, "Nenhuma rede aberta.")
            : _host.Invites.Revoke(id) ? Done() : ControllerResult.Fail(ControllerError.NotFound, "Convite não encontrado.");

    public ControllerResult RevokeAllInvites()
    {
        if (_host is null) return ControllerResult.Fail(ControllerError.NotHosting, "Nenhuma rede aberta.");
        _host.Invites.RevokeAll();
        return Done();
    }

    public ControllerResult Approve(string memberId) => OnHost(h => h.Approve(memberId));
    public ControllerResult Decline(string memberId) => OnHost(h => h.Decline(memberId));
    public ControllerResult RevokeMember(string memberId) => OnHost(h => h.Revoke(memberId));
    public ControllerResult SetPermissions(string memberId, MemberPermissions permissions) => OnHost(h => h.SetPermissions(memberId, permissions));

    public ControllerResult Pause(bool paused)
    {
        if (_host is null) return ControllerResult.Fail(ControllerError.NotHosting, "Nenhuma rede aberta.");
        _host.Paused = paused;
        return ControllerResult.Success;
    }

    private ControllerResult OnHost(Func<NetworkHost, bool> action)
    {
        if (_host is null) return ControllerResult.Fail(ControllerError.NotHosting, "Nenhuma rede aberta.");
        return action(_host) ? Done() : ControllerResult.Fail(ControllerError.NotFound, "Dispositivo não encontrado.");
    }

    private ControllerResult Done() { RaiseChanged(); return ControllerResult.Success; }

    // ───────────────────────── convidado ─────────────────────────

    /// <summary>Quanto o convidado espera, em segundo plano, o anfitrião aprovar (o anfitrião esquece pendentes depois de 10 min).</summary>
    public static readonly TimeSpan ApprovalWait = TimeSpan.FromMinutes(10);

    private CancellationTokenSource? _joinCancel;
    private Task? _joinWatcher;

    /// <summary>
    /// Entra na rede do convite. Devolve assim que o resultado é conhecido: conectado, recusado, inalcançável (depois de
    /// <paramref name="maxWait"/>) ou aguardando aprovação — neste caso a tentativa continua em segundo plano até o
    /// anfitrião aprovar, recusar ou a pessoa sair.
    /// </summary>
    public async Task<JoinResult> JoinAsync(string? inviteText, TimeSpan maxWait, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (Role != NetworkRole.None) return new JoinResult(false, JoinOutcomeKind.Refused, "Já existe uma rede aberta neste PC. Feche-a antes de entrar em outra.");
            _notice = null;
            var token = InviteLink.ExtractToken(inviteText);
            // Mensagem única: quem digita não descobre se o convite expirou, foi adulterado ou não existe.
            if (token is null || Invite.TryDecode(token, _time.GetUtcNow(), out var invite, allowLoopback: _store.AllowLoopback) != InviteError.None || invite is null)
                return new JoinResult(false, JoinOutcomeKind.InvalidInvite, "Convite inválido ou vencido.");
            SpaceSigner signer;
            try { signer = Identity(); }
            catch (IdentityUnreadableException e) { return new JoinResult(false, JoinOutcomeKind.Refused, e.Message); }

            var transport = _platform.OpenTransport(0);
            IPacketDevice? device = null;
            var guest = new NetworkGuest(new GuestOptions
            {
                Signer = signer, Transport = transport, DeviceName = Environment.MachineName, Time = _time,
                LocalNetworks = _platform.LocalNetworks,
                CreateDevice = decision => device = _platform.OpenDevice(decision.Prefix ?? throw new InvalidOperationException("Resposta sem prefixo."), decision.LeaseAddress, decision.Mtu),
            });
            var approvalSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Watch()
            {
                if (guest.State == ConnectionState.WaitingApproval) approvalSeen.TrySetResult();
                RaiseChanged();
            }
            guest.Changed += Watch;
            var joinCancel = new CancellationTokenSource();
            var connect = guest.ConnectAsync(invite, ApprovalWait, joinCancel.Token);

            // A espera pelo resultado: o que vier primeiro entre conectar/recusar, "aguardando aprovação" e o prazo de alcance.
            var limit = Task.Delay(maxWait, cancellation);
            var first = await Task.WhenAny(connect, approvalSeen.Task, limit).ConfigureAwait(false);
            if (!connect.IsCompleted && first == approvalSeen.Task)
            {
                _guest = guest;
                _guestDevice = device;
                _joinCancel = joinCancel;
                _joinWatcher = FinishJoinAsync(guest, connect, joinCancel);
                RaiseChanged();
                return new JoinResult(true, JoinOutcomeKind.WaitingApproval, "Aguardando o anfitrião aprovar este PC.");
            }
            JoinOutcome outcome;
            if (connect.IsCompleted) outcome = await connect.ConfigureAwait(false);
            else
            {
                // Prazo esgotado (ou pedido cancelado) sem resposta do anfitrião.
                joinCancel.Cancel();
                try { await connect.ConfigureAwait(false); } catch (OperationCanceledException) { }
                cancellation.ThrowIfCancellationRequested();
                outcome = new JoinOutcome(JoinOutcomeKind.Unreachable);
            }
            if (outcome.Kind == JoinOutcomeKind.Connected)
            {
                _guest = guest;
                _guestDevice = device;
                _joinCancel = joinCancel;
                RaiseChanged();
                return new JoinResult(true, JoinOutcomeKind.Connected, "Conectado.");
            }
            guest.Changed -= Watch;
            await guest.DisposeAsync().ConfigureAwait(false);
            transport.Dispose();
            device?.Dispose();
            joinCancel.Dispose();
            return new JoinResult(false, outcome.Kind, JoinMessage(outcome));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Depois de "aguardando aprovação": espera o fim da tentativa e arruma o estado (conectou, ou foi recusado e libera tudo).</summary>
    private async Task FinishJoinAsync(NetworkGuest guest, Task<JoinOutcome> connect, CancellationTokenSource cancel)
    {
        JoinOutcome outcome;
        try { outcome = await connect.ConfigureAwait(false); }
        catch (OperationCanceledException) { return; } // a pessoa saiu: LeaveAsync cuida de tudo
        catch (Exception e)
        {
            outcome = new JoinOutcome(JoinOutcomeKind.Unreachable, Detail: e.Message);
        }
        if (outcome.Kind == JoinOutcomeKind.Connected) { RaiseChanged(); return; }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_guest, guest)) return; // já saiu
            _notice = outcome.Kind == JoinOutcomeKind.WaitingApproval ? "O anfitrião não respondeu a tempo. Peça um convite novo." : JoinMessage(outcome);
            await TearDownGuestAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        RaiseChanged();
    }

    private string? _notice;

    private static string JoinMessage(JoinOutcome outcome) => outcome.Kind switch
    {
        JoinOutcomeKind.Refused => outcome.Reason switch
        {
            JoinReason.Revoked => "O anfitrião revogou o acesso deste PC.",
            JoinReason.NetworkFull => "A rede está cheia.",
            JoinReason.NetworkPaused => "O anfitrião pausou a rede: ninguém novo entra por enquanto.",
            _ => "Convite inválido ou vencido.", // não revela se foi expirado, adulterado ou usado
        },
        JoinOutcomeKind.PrefixConflict => "A faixa de endereços da rede colide com uma rede deste PC. O anfitrião precisa trocar a faixa.",
        JoinOutcomeKind.Incompatible => "Esta versão do ScreenFlow não fala o mesmo protocolo que o anfitrião.",
        JoinOutcomeKind.HostMismatch => "O anfitrião que respondeu não é o do convite. Por segurança, não entrei.",
        JoinOutcomeKind.Unreachable => "Não consegui falar com o anfitrião por nenhum dos endereços do convite.",
        _ => "Não consegui entrar na rede.",
    };

    public async Task<ControllerResult> LeaveAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_guest is null) return ControllerResult.Fail(ControllerError.NotFound, "Este PC não está em nenhuma rede.");
            await TearDownGuestAsync().ConfigureAwait(false);
            RaiseChanged();
            return ControllerResult.Success;
        }
        finally { _gate.Release(); }
    }

    private async Task TearDownGuestAsync()
    {
        var guest = _guest;
        _guest = null;
        _joinCancel?.Cancel();
        _joinCancel = null;
        if (guest is not null)
        {
            guest.Changed -= RaiseChanged;
            await guest.DisposeAsync().ConfigureAwait(false);
        }
        _guestDevice?.Dispose();
        _guestDevice = null;
    }

    // ───────────────────────── estado ─────────────────────────

    public NetworkSnapshot Snapshot()
    {
        if (_host is { } host)
        {
            var prefix = host.Leases.Prefix;
            var members = host.Peers().Select(p => new MemberView(p.Id, p.Name, p.Fingerprint, p.State, p.Address == 0 ? "-" : Ipv4Prefix.ToIPAddress(p.Address).ToString(),
                p.Path, p.RttMs, p.LastSeen, p.BytesIn, p.BytesOut, p.Permissions)).ToList();
            var invites = host.Invites.List().Select(i => new InviteView(i.Id, i.Created, i.Expires, i.MaxUses, i.Uses, i.Revoked, i.RequiresApproval, i.IsValid(_time.GetUtcNow()))).ToList();
            return new NetworkSnapshot(NetworkRole.Host, host.NetworkName, prefix.ToString(), Ipv4Prefix.ToIPAddress(host.Leases.HostAddress).ToString(), host.HostFingerprint,
                ConnectionState.Connected, PathKind.None, null, 0, 0, host.Paused, _hostSettings?.Port ?? 0, _mapped is not null, members, invites, [],
                HostAddress: Ipv4Prefix.ToIPAddress(host.Leases.HostAddress).ToString());
        }
        if (_guest is { } guest)
        {
            var lease = guest.Lease;
            return new NetworkSnapshot(NetworkRole.Guest, guest.Invite?.NetworkName, lease?.Prefix?.ToString(), lease is null ? null : Ipv4Prefix.ToIPAddress(lease.LeaseAddress).ToString(),
                guest.HostFingerprint, guest.State, guest.Path, guest.RttMs, guest.BytesIn, guest.BytesOut, false, 0, false, [], [],
                guest.RemotePeers.Select(p => new RemotePeerView(p.Name, p.Online, Ipv4Prefix.ToIPAddress(p.Address).ToString())).ToList(),
                HostAddress: lease is { HostAddress: not 0 } ? Ipv4Prefix.ToIPAddress(lease.HostAddress).ToString() : null);
        }
        return _notice is null ? NetworkSnapshot.Idle : NetworkSnapshot.Idle with { Notice = _notice };
    }

    private void RaiseChanged() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await TearDownHostAsync().ConfigureAwait(false);
            await TearDownGuestAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
