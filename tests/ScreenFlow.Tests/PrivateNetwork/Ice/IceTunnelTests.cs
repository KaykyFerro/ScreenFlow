using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

/// <summary>
/// O túnel SF-NET de verdade (handshake ECDH/ECDSA, AES-GCM, adaptador em memória) por cima do caminho que o ICE escolheu, na
/// rede simulada. O critério é o do produto: o convidado só fica "Conectado" depois de um pacote autenticado, e a tela recebe o
/// caminho real (relay nunca aparece como direto). Ainda é simulação: não substitui o teste entre dois PCs de verdade.
/// </summary>
public sealed class IceTunnelTests
{
    private static readonly Ipv4Prefix Net = new(0x0A4D0300, 24);

    private sealed class Pair : IAsyncDisposable
    {
        public required IceAgentNatTests.Peer HostPeer { get; init; }
        public required IceAgentNatTests.Peer GuestPeer { get; init; }
        public required NetworkHost Host { get; init; }
        public required NetworkGuest Guest { get; init; }
        public required MemoryDevice HostDevice { get; init; }
        public required MemoryDevice GuestDevice { get; init; }
        public required SpaceSigner HostSigner { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Guest.DisposeAsync();
            await Host.DisposeAsync();
            GuestPeer.Dispose();
            HostPeer.Dispose();
        }
    }

    private static async Task<Pair> Build(IceAgentNatTests.World world, SimSocket hostSocket, SimSocket guestSocket,
        Func<Invite, CancellationToken, Task<IReadOnlyList<IPEndPoint>>>? preferred = null)
    {
        var hostPeer = await IceAgentNatTests.Peer.Create(world, hostSocket, IceRole.Controlled);
        var guestPeer = await IceAgentNatTests.Peer.Create(world, guestSocket, IceRole.Controlling);
        var signer = SpaceSigner.Create();
        var hostDevice = new MemoryDevice();
        var guestDevice = new MemoryDevice();
        var host = new NetworkHost(new HostOptions
        {
            Signer = signer, Transport = hostPeer.Mux, Paths = hostPeer.Mux, Device = hostDevice, NetworkName = "Rede ICE", NetworkId = new byte[16],
            Leases = new LeaseTable(Net, 20),
            // O endereço do convite é o da LAN do host: de fora ele não chega (como no caso real com CGNAT).
            Candidates = () => [new IPEndPoint(hostSocket.Addresses[0], hostSocket.Port)],
            PingInterval = TimeSpan.FromMilliseconds(200),
        });
        host.Start();
        var guest = new NetworkGuest(new GuestOptions
        {
            Signer = SpaceSigner.Create(), Transport = guestPeer.Mux, Paths = guestPeer.Mux, CreateDevice = _ => guestDevice, DeviceName = "PC remoto",
            PingInterval = TimeSpan.FromMilliseconds(200), HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50),
            PreferredEndpoints = preferred ?? (async (_, _) =>
            {
                // Aqui a troca de candidatos seria pela sinalização; no teste ela é direta.
                var (selected, _) = await IceAgentNatTests.Connect(guestPeer, hostPeer);
                return selected is null ? [] : [selected.Remote.Endpoint];
            }),
        });
        return new Pair { HostPeer = hostPeer, GuestPeer = guestPeer, Host = host, Guest = guest, HostDevice = hostDevice, GuestDevice = guestDevice, HostSigner = signer };
    }

    private static Invite NewInvite(NetworkHost host)
    {
        var created = host.CreateInvite(TimeSpan.FromHours(1), 5, false)!.Value;
        Assert.Equal(InviteError.None, Invite.TryDecode(InviteLink.ExtractToken(created.Link)!, DateTimeOffset.UtcNow, out var invite, allowLoopback: true));
        return invite!;
    }

    private static async Task AssertPacketsFlow(Pair pair)
    {
        pair.GuestDevice.Inject(Packets.Ipv4(Net.Address(2), Net.Address(1), "do convidado"));
        var atHost = await pair.HostDevice.NextWritten(TimeSpan.FromSeconds(3));
        Assert.Equal("do convidado", atHost is null ? null : Packets.Text(atHost));
        pair.HostDevice.Inject(Packets.Ipv4(Net.Address(1), Net.Address(2), "do host"));
        var atGuest = await pair.GuestDevice.NextWritten(TimeSpan.FromSeconds(3));
        Assert.Equal("do host", atGuest is null ? null : Packets.Text(atGuest));
    }

    [Fact]
    public async Task Symmetric_nats_join_through_the_relay_and_both_sides_show_relay()
    {
        var world = new IceAgentNatTests.World().WithTurn();
        var natHost = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natGuest = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        await using var pair = await Build(world, IceAgentNatTests.Host(natHost, "192.168.1.10"), IceAgentNatTests.Host(natGuest, "192.168.0.20"));

        var outcome = await pair.Guest.ConnectAsync(NewInvite(pair.Host), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        // Relay com IPv4 e IPv6: a família do par relay↔relay pode variar; o que não pode é aparecer como direto.
        Assert.True(pair.Guest.Path is PathKind.RelayIpv4 or PathKind.RelayIpv6, pair.Guest.Path.ToString());
        Assert.True(await Wait.Until(() => pair.Host.Peers().Any(p => p.State == PeerState.Online)));
        Assert.True(pair.Host.Peers().Single().Path is PathKind.RelayIpv4 or PathKind.RelayIpv6, pair.Host.Peers().Single().Path.ToString());
        Assert.False(pair.Host.Peers().Single().FromInternet); // pelo relay não comprova alcance direto
        await AssertPacketsFlow(pair);

        // O relay só viu bytes cifrados: nenhum dos textos dos pacotes IP aparece no que ele repassou.
        var seen = world.Turn!.Forwarded.Select(f => System.Text.Encoding.ASCII.GetString(f)).ToList();
        Assert.DoesNotContain(seen, s => s.Contains("do convidado") || s.Contains("do host"));
    }

    [Fact]
    public async Task Cgnat_host_with_ipv6_is_reached_directly_over_ipv6()
    {
        var world = new IceAgentNatTests.World(v6Stun: true);
        var cgnat = world.Nat("198.51.100.77", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var home = world.Nat("100.64.12.34", SimMapping.EndpointIndependent, SimFiltering.PortRestricted, cgnat);
        var natGuest = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var fwHost = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        var fwGuest = new SimNat(world.Internet, IPAddress.IPv6None, SimMapping.EndpointIndependent, SimFiltering.PortRestricted, translate: false);
        await using var pair = await Build(world,
            IceAgentNatTests.Host(home, "192.168.1.10", v6Network: fwHost, v6: "2804:14c:5a:1::10"),
            IceAgentNatTests.Host(natGuest, "192.168.0.20", v6Network: fwGuest, v6: "2804:7f4:a:2::20"));

        var outcome = await pair.Guest.ConnectAsync(NewInvite(pair.Host), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.Equal(PathKind.Ipv6Direct, pair.Guest.Path);
        Assert.True(await Wait.Until(() => pair.Host.Peers().Any(p => p.State == PeerState.Online)));
        Assert.Equal(PathKind.Ipv6Direct, pair.Host.Peers().Single().Path);
        Assert.True(pair.Host.Peers().Single().FromInternet); // chegou direto de um IPv6 global: alcance de fora comprovado
        await AssertPacketsFlow(pair);
    }

    [Fact]
    public async Task Without_any_working_path_the_guest_never_claims_to_be_connected()
    {
        var world = new IceAgentNatTests.World();
        var natHost = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natGuest = world.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        await using var pair = await Build(world, IceAgentNatTests.Host(natHost, "192.168.1.10"), IceAgentNatTests.Host(natGuest, "192.168.0.20"));

        var outcome = await pair.Guest.ConnectAsync(NewInvite(pair.Host), TimeSpan.FromSeconds(6), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Unreachable, outcome.Kind);
        Assert.NotEqual(ConnectionState.Connected, pair.Guest.State);
        Assert.Equal(PathKind.None, pair.Guest.Path);
        Assert.DoesNotContain(pair.Host.Peers(), p => p.State == PeerState.Online);
    }

    [Fact]
    public async Task A_slow_failing_p2p_does_not_delay_the_invite_addresses()
    {
        // Radmin, Tailscale ou a mesma LAN: o endereço do convite funciona, e o P2P (sinalização fora do ar, ICE sem caminho) demora a
        // desistir. O convidado não pode ficar esperando o P2P para tentar o endereço do convite.
        var world = new IceAgentNatTests.World();
        var lan = world.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var p2pCalls = 0;
        await using var pair = await Build(world, IceAgentNatTests.Host(lan, "192.168.1.10"), IceAgentNatTests.Host(lan, "192.168.1.20"),
            preferred: async (_, ct) =>
            {
                Interlocked.Increment(ref p2pCalls);
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                return [];
            });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await pair.Guest.ConnectAsync(NewInvite(pair.Host), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"levou {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(PathKind.Ipv4Direct, pair.Guest.Path);
        Assert.Equal(1, p2pCalls);
        Assert.True(await Wait.Until(() => pair.Host.Peers().Any(p => p.State == PeerState.Online)));
        Assert.False(pair.Host.Peers().Single().FromInternet); // mesma LAN não comprova nada sobre a internet
        await AssertPacketsFlow(pair);
    }

    [Fact]
    public async Task P2p_address_that_arrives_later_still_wins_when_the_invite_addresses_are_dead()
    {
        var world = new IceAgentNatTests.World();
        var natHost = world.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natGuest = world.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        IceAgentNatTests.Peer? guestPeer = null, hostPeer = null;
        await using var pair = await Build(world, IceAgentNatTests.Host(natHost, "192.168.1.10"), IceAgentNatTests.Host(natGuest, "192.168.0.20"),
            preferred: async (_, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3)); // mais que o tempo de handshake: o P2P chega depois que o convite já falhou
                var (selected, _) = await IceAgentNatTests.Connect(guestPeer!, hostPeer!);
                return selected is null ? [] : [selected.Remote.Endpoint];
            });
        guestPeer = pair.GuestPeer;
        hostPeer = pair.HostPeer;

        var outcome = await pair.Guest.ConnectAsync(NewInvite(pair.Host), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.Equal(PathKind.Ipv4Direct, pair.Guest.Path);
        await AssertPacketsFlow(pair);
    }
}
