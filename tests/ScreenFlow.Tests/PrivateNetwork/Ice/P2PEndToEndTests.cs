using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using ScreenFlow.Core.PrivateNetwork.Rendezvous;
using ScreenFlow.Core.Room;
using ScreenFlow.Rendezvous;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

/// <summary>
/// Ponta a ponta: servidor de sinalização real (Kestrel/WebSocket no loopback), convite SFN2, credenciais TURN temporárias,
/// P2PHost/P2PGuest, NATs simulados e o túnel SF-NET de verdade. Só a rede UDP é simulada.
/// </summary>
public sealed class P2PEndToEndTests
{
    private static readonly Ipv4Prefix Net = new(0x0A4D0300, 24);
    private static readonly byte[] TurnSecret = Encoding.UTF8.GetBytes("segredo-turn-de-teste-com-mais-de-32-caracteres");

    private sealed class Rig : IAsyncDisposable
    {
        public required WebApplication Server { get; init; }
        public required RendezvousHub Hub { get; init; }
        public required string Url { get; init; }
        public required IceAgentNatTests.World World { get; init; }
        public required SimTurnServer Turn { get; init; }
        public List<IAsyncDisposable> Owned { get; } = [];

        public async ValueTask DisposeAsync()
        {
            for (var i = Owned.Count - 1; i >= 0; i--) await Owned[i].DisposeAsync();
            await Server.StopAsync();
            await Server.DisposeAsync();
        }
    }

    private static async Task<Rig> StartRig()
    {
        var world = new IceAgentNatTests.World();
        var turn = new SimTurnServer(world.Internet, new IPEndPoint(IPAddress.Parse("198.51.100.9"), 3478), IPAddress.Parse("198.51.100.10"), null, "-", "-")
        {
            RestSecret = TurnSecret,
        };
        var options = new RendezvousOptions
        {
            StunUrls = ["stun:198.51.100.1:3478", "stun:198.51.100.2:3478"],
            TurnUrls = [("turn:198.51.100.9:3478", "sim")],
            TurnSecret = TurnSecret,
        };
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseWebSockets();
        var hub = new RendezvousHub(options);
        RendezvousEndpoints.Map(app, hub, options);
        await app.StartAsync();
        var url = app.Urls.First().Replace("http://", "ws://") + "/v1";
        return new Rig { Server = app, Hub = hub, Url = url, World = world, Turn = turn };
    }

    private static IceSettings Settings(SimSocket socket) => new()
    {
        Locals = () => socket.Locals,
        Agent = IceAgentNatTests.Fast,
        StunTimeout = TimeSpan.FromMilliseconds(80),
        AnswerTimeout = TimeSpan.FromSeconds(3),
        ConnectTimeout = TimeSpan.FromSeconds(8),
    };

    private sealed record HostSide(NetworkHost Host, P2PHost P2P, MemoryDevice Device, SpaceSigner Signer);

    private static async Task<HostSide> StartHost(Rig rig, SimSocket socket)
    {
        var mux = new IceTransport(socket);
        var signer = SpaceSigner.Create();
        var device = new MemoryDevice();
        var host = new NetworkHost(new HostOptions
        {
            Signer = signer, Transport = mux, Paths = mux, Device = device, NetworkName = "Rede P2P", NetworkId = new byte[16],
            Leases = new LeaseTable(Net, 20), PingInterval = TimeSpan.FromMilliseconds(200),
            Candidates = () => [new IPEndPoint(socket.Addresses[0], socket.Port)],
            Rendezvous = () => rig.Url,
        });
        host.Start();
        var p2p = new P2PHost(mux, signer, decoded =>
        {
            var now = DateTimeOffset.UtcNow;
            if (host.Members.Find(decoded.Signal.SenderKey) is { State: MemberState.Active }) return true;
            return decoded.Signal.InviteId is { } id && decoded.Mac is { } mac && host.Invites.VerifyOfferMac(id, decoded.MacCoveredBody, mac, now);
        }, Settings(socket), new Uri(rig.Url));
        p2p.Start();
        rig.Owned.Add(host);
        rig.Owned.Add(p2p);
        Assert.True(await Wait.Until(() => p2p.SignalingOnline, 5000), $"host não entrou na sinalização: {p2p.Status}");
        return new HostSide(host, p2p, device, signer);
    }

    private static (NetworkGuest Guest, P2PGuest P2P, MemoryDevice Device) StartGuest(Rig rig, SimSocket socket)
    {
        var mux = new IceTransport(socket);
        var signer = SpaceSigner.Create();
        var device = new MemoryDevice();
        var p2p = new P2PGuest(mux, signer, Settings(socket));
        var guest = new NetworkGuest(new GuestOptions
        {
            Signer = signer, Transport = mux, Paths = mux, CreateDevice = _ => device, DeviceName = "PC remoto",
            PingInterval = TimeSpan.FromMilliseconds(200), HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50),
            PreferredEndpoints = p2p.FindAsync,
        });
        rig.Owned.Add(guest);
        rig.Owned.Add(p2p);
        return (guest, p2p, device);
    }

    private static Invite NewInvite(NetworkHost host)
    {
        var created = host.CreateInvite(TimeSpan.FromHours(1), 5, false)!.Value;
        Assert.Equal(InviteError.None, Invite.TryDecode(InviteLink.ExtractToken(created.Link)!, DateTimeOffset.UtcNow, out var invite, allowLoopback: true));
        return invite!;
    }

    [Fact]
    public async Task Guest_behind_symmetric_nat_joins_a_host_behind_symmetric_nat_through_signaling_and_relay()
    {
        await using var rig = await StartRig();
        var natHost = rig.World.Nat("203.0.113.10", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var natGuest = rig.World.Nat("203.0.113.20", SimMapping.EndpointDependent, SimFiltering.PortRestricted);
        var host = await StartHost(rig, IceAgentNatTests.Host(natHost, "192.168.1.10"));
        var (guest, p2p, guestDevice) = StartGuest(rig, IceAgentNatTests.Host(natGuest, "192.168.0.20"));
        var invite = NewInvite(host.Host);
        Assert.Equal(rig.Url, invite.Rendezvous);

        var outcome = await guest.ConnectAsync(invite, TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.True(guest.Path is PathKind.RelayIpv4 or PathKind.RelayIpv6, guest.Path.ToString());
        Assert.Equal(P2PStage.Connected, p2p.Report.Stage);
        Assert.Equal(guest.Path, p2p.Report.Path);
        Assert.Equal(NatBehavior.EndpointDependent, p2p.Report.Ipv4Nat);
        Assert.True(await Wait.Until(() => host.Host.Peers().Any(p => p.State == PeerState.Online)));
        Assert.True(host.Host.Peers().Single().Path is PathKind.RelayIpv4 or PathKind.RelayIpv6);
        Assert.True(rig.Hub.SignalsRelayed >= 2);

        guestDevice.Inject(Packets.Ipv4(Net.Address(2), Net.Address(1), "pela internet"));
        var atHost = await host.Device.NextWritten(TimeSpan.FromSeconds(3));
        Assert.Equal("pela internet", atHost is null ? null : Packets.Text(atHost));
    }

    [Fact]
    public async Task Cone_nats_connect_directly_and_the_relay_is_not_used()
    {
        await using var rig = await StartRig();
        var natHost = rig.World.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natGuest = rig.World.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var host = await StartHost(rig, IceAgentNatTests.Host(natHost, "192.168.1.10"));
        var (guest, p2p, _) = StartGuest(rig, IceAgentNatTests.Host(natGuest, "192.168.0.20"));

        var outcome = await guest.ConnectAsync(NewInvite(host.Host), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.Equal(PathKind.Ipv4Direct, guest.Path);
        Assert.Equal(PathKind.Ipv4Direct, p2p.Report.Path);
    }

    [Fact]
    public async Task An_offer_without_a_valid_invite_gets_no_answer_and_no_relay()
    {
        await using var rig = await StartRig();
        var natHost = rig.World.Nat("203.0.113.10", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var natGuest = rig.World.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var host = await StartHost(rig, IceAgentNatTests.Host(natHost, "192.168.1.10"));
        var (guest, p2p, _) = StartGuest(rig, IceAgentNatTests.Host(natGuest, "192.168.0.20"));
        var forged = NewInvite(host.Host) with { Secret = new byte[16] };
        var allocationsBefore = rig.Turn.Allocations;

        var outcome = await guest.ConnectAsync(forged, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotEqual(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.Equal(P2PStage.Failed, p2p.Report.Stage);
        Assert.Contains("não respondeu", p2p.Report.Text);
        Assert.Equal(0, host.P2P.Sessions);
        // O host não abriu relay para quem não provou o convite (o convidado abre o dele, que é dele).
        Assert.True(rig.Turn.Allocations - allocationsBefore <= 1);
    }

    [Fact]
    public async Task Host_offline_is_reported_as_such()
    {
        await using var rig = await StartRig();
        var natGuest = rig.World.Nat("203.0.113.20", SimMapping.EndpointIndependent, SimFiltering.PortRestricted);
        var (guest, p2p, _) = StartGuest(rig, IceAgentNatTests.Host(natGuest, "192.168.0.20"));
        using var absentHost = SpaceSigner.Create();
        var invite = new Invite(new byte[16], new byte[16], new byte[16], DateTimeOffset.UtcNow.AddHours(1), absentHost.PublicKey, "Rede", [], false, rig.Url);

        var outcome = await guest.ConnectAsync(invite, TimeSpan.FromSeconds(3), CancellationToken.None);

        Assert.NotEqual(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.True(RendezvousFailure.HostOffline == p2p.Report.Signaling, $"{p2p.Report}");
    }
}
