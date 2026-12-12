using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

/// <summary>
/// O agente ICE de ponta a ponta numa rede simulada: dois PCs atrás de NATs de vários tipos, servidores STUN e um TURN mínimo.
/// Cada teste confere o caminho escolhido <b>e</b> que um datagrama do túnel atravessa esse caminho (não basta achar candidato).
/// É simulação: comprova a lógica, não o comportamento de um roteador de verdade.
/// </summary>
public sealed class IceAgentNatTests
{
    internal static readonly IceAgentOptions Fast = new()
    {
        Pacing = TimeSpan.FromMilliseconds(5),
        CheckRto = TimeSpan.FromMilliseconds(50),
        NominationWindow = TimeSpan.FromMilliseconds(250),
        ConsentInterval = TimeSpan.FromMilliseconds(200),
        ConsentTimeout = TimeSpan.FromSeconds(2),
        BackupProbeInterval = TimeSpan.FromMilliseconds(300),
    };

    private static readonly IPAddress StunA = IPAddress.Parse("198.51.100.1");
    private static readonly IPAddress StunB = IPAddress.Parse("198.51.100.2");
    private static readonly IPAddress StunV6 = IPAddress.Parse("2804:1::1");
    private static readonly IPAddress TurnV4 = IPAddress.Parse("198.51.100.9");
    private static readonly IPAddress TurnRelayV4 = IPAddress.Parse("198.51.100.10");
    private static readonly IPAddress TurnRelayV6 = IPAddress.Parse("2804:1::10");

    internal sealed class World
    {
        public SimInternet Internet { get; } = new();
        public List<IPEndPoint> Stun { get; } = [];
        public SimTurnServer? Turn { get; private set; }
        public List<TurnServer> TurnServers { get; } = [];

        public World(bool v6Stun = false)
        {
            Stun.Add(new SimStunServer(Internet, new IPEndPoint(StunA, 3478)).Endpoint);
            Stun.Add(new SimStunServer(Internet, new IPEndPoint(StunB, 3478)).Endpoint);
            if (v6Stun) Stun.Add(new SimStunServer(Internet, new IPEndPoint(StunV6, 3478)).Endpoint);
        }

        public World WithTurn(bool dual = true)
        {
            Turn = new SimTurnServer(Internet, new IPEndPoint(TurnV4, 3478), TurnRelayV4, dual ? TurnRelayV6 : null, "usuario-teste", "senha-teste");
            TurnServers.Add(new TurnServer(Turn.Endpoint, "usuario-teste", "senha-teste", "sim"));
            return this;
        }

        public SimNat Nat(string publicIp, SimMapping mapping, SimFiltering filtering, ISimNetwork? outer = null)
            => new(outer ?? Internet, IPAddress.Parse(publicIp), mapping, filtering);
    }

    internal sealed class Peer : IDisposable
    {
        public required SimSocket Socket { get; init; }
        public required IceTransport Mux { get; init; }
        public required IceGathering Gathering { get; init; }
        public required IceAgent Agent { get; init; }
        public IcePair? Selected;

        public static async Task<Peer> Create(World world, SimSocket socket, IceRole role, IceAgentOptions? options = null)
        {
            var mux = new IceTransport(socket);
            var gathering = await IceGatherer.GatherAsync(mux, socket.Locals, world.Stun, world.TurnServers, null, CancellationToken.None, TimeSpan.FromMilliseconds(80));
            var agent = new IceAgent(mux, role, gathering.Candidates, gathering.Relays, options ?? Fast);
            return new Peer { Socket = socket, Mux = mux, Gathering = gathering, Agent = agent };
        }

        /// <summary>Aplica a escolha do ICE como a integração faz: rota direta ou pelo relay.</summary>
        public void Route(IcePair pair) => Mux.SetRoute(pair.Remote.Endpoint, pair.Relay, pair.Remote.Type == IceCandidateType.Relayed);

        public void Dispose()
        {
            Agent.Dispose();
            foreach (var relay in Gathering.Relays) relay.Dispose();
            Mux.Dispose();
        }
    }

    internal static async Task<(IcePair? A, IcePair? B)> Connect(Peer a, Peer b, int seconds = 10)
    {
        a.Agent.SetRemote(b.Agent.LocalUfrag, b.Agent.LocalPassword, b.Gathering.Candidates);
        b.Agent.SetRemote(a.Agent.LocalUfrag, a.Agent.LocalPassword, a.Gathering.Candidates);
        var results = await Task.WhenAll(
            a.Agent.ConnectAsync(TimeSpan.FromSeconds(seconds), CancellationToken.None),
            b.Agent.ConnectAsync(TimeSpan.FromSeconds(seconds), CancellationToken.None));
        a.Selected = results[0];
        b.Selected = results[1];
        return (results[0], results[1]);
    }

    /// <summary>Manda um datagrama "do túnel" de um lado ao outro pelo caminho escolhido e confere que chegou.</summary>
    private static async Task AssertTunnelData(Peer from, Peer to, string text)
    {
        Assert.NotNull(from.Selected);
        Assert.NotNull(to.Selected);
        from.Route(from.Selected!);
        to.Route(to.Selected!);
        var payload = System.Text.Encoding.ASCII.GetBytes(text);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var buffer = new byte[2048];
        var receive = to.Mux.ReceiveAsync(buffer, timeout.Token).AsTask();
        from.Mux.Send(payload, from.Selected!.Remote.Endpoint);
        var (length, _) = await receive;
        Assert.Equal(text, System.Text.Encoding.ASCII.GetString(buffer, 0, length));
    }

    internal static SimSocket Host(ISimNetwork network, string address, int port = 47820, ISimNetwork? v6Network = null, string? v6 = null)
        => v6 is null
            ? new SimSocket(port, (network, IPAddress.Parse(address)))
            : new SimSocket(port, (network, IPAddress.Parse(address)), (v6Network!, IPAddress.Parse(v6)));

    // ───────────────────────── Cenários ─────────────────────────

    [Theory]
    [InlineData(SimFiltering.Open)]
    [InlineData(SimFiltering.AddressRestricted)]
    [InlineData(SimFiltering.PortRestricted)]
    public async Task Cone_nats_on_both_sides_connect_directly(SimFiltering filtering)
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, filtering);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, filtering);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        Assert.Equal(NatBehavior.EndpointIndependent, a.Gathering.Ipv4Mapping);
        var (pa, pb) = await Connect(a, b);

        Assert.NotNull(pa);
        Assert.NotNull(pb);
        Assert.Equal(PathKind.Ipv4Direct, pa!.Path);
        Assert.Equal(PathKind.Ipv4Direct, pb!.Path);
        Assert.Equal(IPAddress.Parse("203.0.113.20"), pa.Remote.Endpoint.Address);
        await AssertTunnelData(a, b, "do A para o B");
        await AssertTunnelData(b, a, "do B para o A");
    }

    [Fact]
    public async Task Symmetric_nat_against_address_restricted_connects_through_a_peer_reflexive_candidate()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.AddressRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        Assert.Equal(NatBehavior.EndpointDependent, a.Gathering.Ipv4Mapping);
        var (pa, pb) = await Connect(a, b);

        Assert.Equal(PathKind.Ipv4Direct, pa?.Path);
        Assert.Equal(IceCandidateType.PeerReflexive, pb?.Remote.Type);
        await AssertTunnelData(a, b, "simetrico");
        await AssertTunnelData(b, a, "volta");
    }

    [Fact]
    public async Task Symmetric_nats_on_both_sides_without_relay_fail_with_a_clear_reason()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        var (pa, pb) = await Connect(a, b, seconds: 4);

        Assert.Null(pa);
        Assert.Null(pb);
        Assert.Equal(IceState.Failed, a.Agent.State);
        Assert.Equal(IceFailure.ChecksTimedOut, a.Agent.Failure);
    }

    [Fact]
    public async Task Symmetric_nats_on_both_sides_use_the_relay_and_say_so()
    {
        var world = new World().WithTurn();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        Assert.NotEmpty(a.Gathering.Relays);
        var (pa, pb) = await Connect(a, b);

        Assert.True(pa!.UsesRelay);
        Assert.True(pb!.UsesRelay);
        // O relay tem endereço IPv4 e IPv6: o par relay↔relay pode sair em qualquer das duas famílias. O que importa é dizer "relay".
        Assert.True(pa.Path is PathKind.RelayIpv4 or PathKind.RelayIpv6, pa.Path.ToString());
        Assert.Equal(pa.Path, pb.Path);
        a.Route(pa);
        Assert.Equal(pa.Path, a.Mux.Classify(pa.Remote.Endpoint));
        var before = world.Turn!.Forwarded.Count;
        await AssertTunnelData(a, b, "pelo relay");
        Assert.True(world.Turn.Forwarded.Count > before, "os dados não passaram pelo relay");
    }

    [Fact]
    public async Task A_dead_turn_server_is_skipped_and_the_other_region_is_used()
    {
        var world = new World();
        // Primeiro da lista: um TURN que não responde (região fora do ar). Depois, o que funciona.
        world.TurnServers.Add(new TurnServer(new IPEndPoint(IPAddress.Parse("198.51.100.200"), 3478), "usuario-teste", "senha-teste", "fora-do-ar"));
        world.WithTurn();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"a coleta esperou o TURN morto: {clock.Elapsed.TotalSeconds:0.0} s");
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        Assert.NotEmpty(a.Gathering.Relays);
        Assert.Single(a.Mux.Relays); // a alocação que falhou foi liberada do transporte
        Assert.All(a.Gathering.Relays, r => Assert.Equal(world.Turn!.Endpoint, r.Server));
        var (pa, pb) = await Connect(a, b);
        Assert.True(pa!.UsesRelay);
        Assert.True(pb!.UsesRelay);
        await AssertTunnelData(a, b, "pela outra regiao");
    }

    [Fact]
    public async Task A_working_direct_path_wins_over_the_relay()
    {
        var world = new World().WithTurn();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        var (pa, pb) = await Connect(a, b);

        Assert.False(pa!.UsesRelay);
        Assert.False(pb!.UsesRelay);
        await AssertTunnelData(a, b, "direto");
    }

    [Fact]
    public async Task Cgnat_without_relay_still_connects_over_ipv6_through_stateful_firewalls()
    {
        // O caso do usuário: IPv4 atrás de CGNAT simétrico, IPv6 global com firewall de estado nos dois roteadores.
        var world = new World(v6Stun: true);
        var cgnat = world.Nat("198.51.100.77", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var homeA = world.Nat("100.64.12.34", SimMapping.EndpointIndependent, SimFiltering.PortRestricted, cgnat);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var fwA = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        var fwB = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        using var a = await Peer.Create(world, Host(homeA, "192.168.1.10", v6Network: fwA, v6: "2804:14c:5a:1::10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20", v6Network: fwB, v6: "2804:7f4:a:2::20"), IceRole.Controlled);

        // O endereço 100.64 da CGNAT nunca vira candidato: só o público que o STUN viu.
        Assert.DoesNotContain(a.Gathering.Candidates, c => c.Endpoint.Address.ToString().StartsWith("100.64."));
        Assert.Equal(NatBehavior.EndpointDependent, a.Gathering.Ipv4Mapping);
        var (pa, pb) = await Connect(a, b);

        Assert.Equal(PathKind.Ipv6Direct, pa?.Path);
        Assert.Equal(PathKind.Ipv6Direct, pb?.Path);
        await AssertTunnelData(a, b, "ipv6");
    }

    [Fact]
    public async Task Double_nat_with_endpoint_independent_layers_connects_directly()
    {
        var world = new World();
        var isp = world.Nat("198.51.100.77", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var home = world.Nat("100.64.12.34", SimMapping.EndpointIndependent, SimFiltering.PortRestricted, isp);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(home, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        var (pa, _) = await Connect(a, b);

        Assert.Equal(PathKind.Ipv4Direct, pa?.Path);
        Assert.Equal(IPAddress.Parse("198.51.100.77"), b.Selected!.Remote.Endpoint.Address);
        await AssertTunnelData(b, a, "nat duplo");
    }

    [Fact]
    public async Task Ipv4_only_and_ipv6_only_peers_meet_through_a_dual_stack_relay()
    {
        var world = new World(v6Stun: true).WithTurn(dual: true);
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var fwB = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, new SimSocket(47820, (fwB, IPAddress.Parse("2804:7f4:a:2::20"))), IceRole.Controlled);

        Assert.Contains(a.Gathering.Candidates, c => c.Type == IceCandidateType.Relayed && c.Endpoint.Address.Equals(TurnRelayV6));
        var (pa, pb) = await Connect(a, b);

        Assert.Equal(PathKind.RelayIpv6, pa?.Path);
        Assert.Equal(PathKind.RelayIpv6, pb?.Path);
        await AssertTunnelData(a, b, "v4 para v6");
        await AssertTunnelData(b, a, "v6 para v4");
    }

    [Fact]
    public async Task Blocked_udp_is_reported_by_gathering_and_ends_in_failure()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        natA.Blocked = true;
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        Assert.Equal(NatBehavior.Unknown, a.Gathering.Ipv4Mapping);
        Assert.Contains(a.Gathering.Problems, p => p.Contains("STUN"));
        var (pa, _) = await Connect(a, b, seconds: 3);

        Assert.Null(pa);
        Assert.Equal(IceFailure.ChecksTimedOut, a.Agent.Failure);
    }

    [Fact]
    public async Task Packet_loss_is_survived_by_retransmissions()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);
        world.Internet.Loss = 0.25;

        var (pa, pb) = await Connect(a, b, seconds: 15);

        Assert.NotNull(pa);
        Assert.NotNull(pb);
        world.Internet.Loss = 0;
        await AssertTunnelData(a, b, "com perda");
    }

    [Fact]
    public async Task Both_sides_controlling_resolve_the_role_conflict()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.Open);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.Open);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlling);

        var (pa, pb) = await Connect(a, b);

        Assert.NotNull(pa);
        Assert.NotNull(pb);
        Assert.NotEqual(a.Agent.Role, b.Agent.Role);
    }

    [Fact]
    public async Task Losing_the_peer_ends_consent_and_reports_disconnection()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);
        var (pa, _) = await Connect(a, b);
        Assert.NotNull(pa);
        var lost = new TaskCompletionSource();
        a.Agent.SelectionChanged += pair => { if (pair is null) lost.TrySetResult(); };

        natB.Blocked = true;

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(IceState.Disconnected, a.Agent.State);
        Assert.Equal(IceFailure.ConsentLost, a.Agent.Failure);
    }

    [Fact]
    public async Task A_broken_direct_path_fails_over_to_the_relay()
    {
        var world = new World().WithTurn();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);
        var (pa, _) = await Connect(a, b);
        Assert.False(pa!.UsesRelay);
        var switched = new TaskCompletionSource<IcePair>();
        b.Agent.SelectionChanged += pair => { if (pair?.UsesRelay == true) switched.TrySetResult(pair); };

        // Corta só o caminho direto entre os dois NATs; o relay continua alcançável.
        var publicA = IPAddress.Parse("203.0.113.10");
        var publicB = IPAddress.Parse("203.0.113.20");
        world.Internet.Drop = (from, to) => from.Address.Equals(publicA) && to.Address.Equals(publicB) || from.Address.Equals(publicB) && to.Address.Equals(publicA);

        var relayed = await switched.Task.WaitAsync(TimeSpan.FromSeconds(15));
        // O controlado troca ao receber a nomeação; o controlador, quando chega a resposta dela.
        Assert.True(await Wait.Until(() => a.Agent.Selected?.UsesRelay == true, 3000));
        b.Selected = relayed;
        a.Selected = a.Agent.Selected;
        await AssertTunnelData(a, b, "depois da troca");
    }

    [Fact]
    public async Task Checks_with_the_wrong_password_are_ignored()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.Open);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.Open);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);

        // A recebe a senha errada do B: nenhuma resposta do B é aceita e nenhum pedido do A é atendido pelo B.
        a.Agent.SetRemote(b.Agent.LocalUfrag, new string('x', 24), b.Gathering.Candidates);
        b.Agent.SetRemote(a.Agent.LocalUfrag, a.Agent.LocalPassword, a.Gathering.Candidates);
        var results = await Task.WhenAll(
            a.Agent.ConnectAsync(TimeSpan.FromSeconds(3), CancellationToken.None),
            b.Agent.ConnectAsync(TimeSpan.FromSeconds(3), CancellationToken.None));

        Assert.Null(results[0]);
        Assert.Null(results[1]);
    }

    [Fact]
    public async Task A_router_that_changes_the_port_is_followed_without_a_false_connected_state()
    {
        var world = new World();
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.AddressRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.AddressRestricted);
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);
        var (pa, pb) = await Connect(a, b);
        var oldPort = pb!.Remote.Endpoint.Port;

        natA.Rebind();

        // B passa a usar a porta nova do A (nomeada de novo pelo A), e nunca fica "conectado" sem caminho.
        var states = new List<(IceState State, bool HasSelection)>();
        var followed = await Wait.Until(() =>
        {
            lock (states) states.Add((b.Agent.State, b.Agent.Selected is not null));
            return b.Agent.Selected is { } s && s.Remote.Endpoint.Port != oldPort && b.Agent.State == IceState.Connected;
        }, 10000);
        Assert.True(followed, $"B não seguiu a porta nova (estado {b.Agent.State}, par {b.Agent.Selected})");
        lock (states) Assert.DoesNotContain(states, s => s.State == IceState.Connected && !s.HasSelection);
        b.Selected = b.Agent.Selected;
        a.Selected = a.Agent.Selected;
        await AssertTunnelData(a, b, "porta nova");
        await AssertTunnelData(b, a, "volta pela porta nova");
    }

    private static async Task<(Peer A, Peer B)> DualStack(World world, IceAgentOptions? options = null)
    {
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var fwA = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        var fwB = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        var a = await Peer.Create(world, Host(natA, "192.168.1.10", v6Network: fwA, v6: "2804:14c:5a:1::10"), IceRole.Controlling, options);
        var b = await Peer.Create(world, Host(natB, "192.168.0.20", v6Network: fwB, v6: "2804:7f4:a:2::20"), IceRole.Controlled, options);
        return (a, b);
    }

    [Fact]
    public async Task The_path_with_the_lowest_measured_rtt_is_chosen_even_against_candidate_priority()
    {
        var world = new World(v6Stun: true);
        // IPv6 tem prioridade maior pelo RFC, mas aqui ele é bem mais lento: vence o IPv4, que foi medido mais rápido.
        world.Internet.LinkLatency = (from, to) => from.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && to.Port == 47820 || from.Port == 47820 && to.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? TimeSpan.FromMilliseconds(40) : TimeSpan.FromMilliseconds(5);
        var (a, b) = await DualStack(world);
        using var _a = a;
        using var _b = b;

        var (pa, pb) = await Connect(a, b);

        Assert.Equal(PathKind.Ipv4Direct, pa?.Path);
        Assert.Equal(PathKind.Ipv4Direct, pb?.Path);
    }

    [Fact]
    public async Task A_faster_path_takes_over_only_after_several_new_measurements()
    {
        var world = new World(v6Stun: true);
        var v4Slow = false;
        world.Internet.LinkLatency = (from, to) =>
        {
            var tunnel = from.Port != 3478 && to.Port != 3478;
            if (!tunnel) return TimeSpan.FromMilliseconds(2);
            var v6 = to.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            return v6 ? TimeSpan.FromMilliseconds(30) : TimeSpan.FromMilliseconds(v4Slow ? 80 : 3);
        };
        var (a, b) = await DualStack(world);
        using var _a = a;
        using var _b = b;
        var (pa, _) = await Connect(a, b);
        Assert.Equal(PathKind.Ipv4Direct, pa?.Path);
        var v6Pair = a.Agent.Pairs.First(p => p.Path == PathKind.Ipv6Direct && p.State == IcePairState.Succeeded);
        var samplesBefore = v6Pair.Metrics.Snapshot().Samples;

        v4Slow = true;

        Assert.True(await Wait.Until(() => a.Agent.Selected?.Path == PathKind.Ipv6Direct, 10000), "não trocou para o caminho mais rápido");
        // Trocou só depois de medidas novas do caminho candidato, não por voltas do laço sobre a mesma medida.
        Assert.True(v6Pair.Metrics.Snapshot().Samples >= samplesBefore + 3);
    }

    [Fact]
    public async Task With_production_timings_a_punched_direct_path_is_chosen_without_flipping()
    {
        var world = new World().WithTurn();
        world.Internet.Latency = TimeSpan.FromMilliseconds(15);
        var natA = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var defaults = new IceAgentOptions();
        using var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling, defaults);
        using var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled, defaults);
        var changes = 0;
        b.Agent.SelectionChanged += _ => Interlocked.Increment(ref changes);

        var (pa, pb) = await Connect(a, b);
        await Task.Delay(1500);

        Assert.False(pa!.UsesRelay);
        Assert.False(pb!.UsesRelay);
        Assert.Equal(1, Volatile.Read(ref changes));
    }

    [Fact]
    public void Signaled_candidates_pointing_at_this_pc_or_reserved_ranges_are_dropped()
    {
        var world = new World();
        using var socket = Host(world.Internet, "203.0.113.30");
        using var mux = new IceTransport(socket);
        using var agent = new IceAgent(mux, IceRole.Controlling, [new IceCandidate(IceCandidateType.Host, new IPEndPoint(IPAddress.Parse("203.0.113.30"), 47820), 100, "h")], [], Fast);

        agent.SetRemote("abcd", new string('p', 24), [
            new IceCandidate(IceCandidateType.Host, new IPEndPoint(IPAddress.Loopback, 47820), 1, "a"),
            new IceCandidate(IceCandidateType.Host, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), 1, "b"),
            new IceCandidate(IceCandidateType.Host, new IPEndPoint(IPAddress.Parse("169.254.1.1"), 47820), 1, "c"),
            new IceCandidate(IceCandidateType.Host, new IPEndPoint(IPAddress.Parse("100.100.1.1"), 47820), 1, "d"),
            new IceCandidate(IceCandidateType.ServerReflexive, new IPEndPoint(IPAddress.Parse("203.0.113.40"), 47820), 1, "e"),
        ]);

        var remote = Assert.Single(agent.Pairs);
        Assert.Equal(IPAddress.Parse("203.0.113.40"), remote.Remote.Endpoint.Address);
    }
}
