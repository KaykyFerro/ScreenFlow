using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ScreenFlow.Core.PrivateNetwork.Rendezvous;
using ScreenFlow.Core.Room;
using ScreenFlow.Rendezvous;
using Xunit;
using P = ScreenFlow.Core.PrivateNetwork.Rendezvous.RendezvousProtocol;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

public sealed class RendezvousHubTests
{
    private sealed class FakePeer(string id, string ip = "203.0.113.5") : IRvPeer
    {
        public string Id { get; } = id;
        public IPAddress Address { get; } = IPAddress.Parse(ip);
        public ConcurrentQueue<RvMessage> Sent { get; } = new();
        public string? ClosedWith { get; private set; }
        public ValueTask SendAsync(RvMessage message) { Sent.Enqueue(message); return ValueTask.CompletedTask; }
        public void Close(string reason) => ClosedWith = reason;
        public RvMessage Last => Sent.Last();
    }

    private static readonly RendezvousOptions Options = new()
    {
        StunUrls = ["stun:stun.exemplo.com.br:3478"],
        TurnUrls = [("turn:turn.exemplo.com.br:3478", "sa-east")],
        TurnSecret = Encoding.UTF8.GetBytes("segredo-de-teste-com-mais-de-32-caracteres"),
    };

    private static async Task<(RendezvousHub Hub, FakePeer Host, SpaceSigner Signer, string Room)> WithHost(RendezvousOptions? options = null)
    {
        var hub = new RendezvousHub(options ?? Options);
        var signer = SpaceSigner.Create();
        var host = new FakePeer("h1");
        var challenge = hub.Connect(host);
        var nonce = Convert.FromBase64String(challenge.Nonce!);
        await hub.HandleAsync(host, new RvMessage { T = P.Types.Host, Key = signer.PublicKeyText, Sig = Convert.ToBase64String(signer.Sign(P.HostProof(nonce))) });
        Assert.Equal(P.Types.Ready, host.Last.T);
        return (hub, host, signer, host.Last.Room!);
    }

    [Fact]
    public async Task Host_proves_its_key_and_gets_the_room_derived_from_it()
    {
        var (_, host, signer, room) = await WithHost();
        Assert.Equal(P.RoomOf(signer.PublicKey), room);
        var turn = Assert.Single(host.Last.Ice!.Turn);
        Assert.Equal("sa-east", turn.Region);
        // Credencial no formato do coturn (use-auth-secret): base64(HMAC-SHA1(segredo, "validade:id")).
        var expected = Convert.ToBase64String(HMACSHA1.HashData(Options.TurnSecret!, Encoding.UTF8.GetBytes(turn.Username)));
        Assert.Equal(expected, turn.Credential);
        Assert.EndsWith(":h1", turn.Username);
    }

    [Fact]
    public async Task A_signature_over_another_nonce_is_rejected()
    {
        var hub = new RendezvousHub(Options);
        using var signer = SpaceSigner.Create();
        var host = new FakePeer("h1");
        hub.Connect(host);
        await hub.HandleAsync(host, new RvMessage { T = P.Types.Host, Key = signer.PublicKeyText, Sig = Convert.ToBase64String(signer.Sign(P.HostProof(new byte[32]))) });
        Assert.Equal(P.Errors.Unauthorized, host.Last.Code);
        Assert.NotNull(host.ClosedWith);
        Assert.Equal(0, hub.Hosts);
    }

    [Fact]
    public async Task Guest_of_an_offline_host_is_told_so()
    {
        var hub = new RendezvousHub(Options);
        var guest = new FakePeer("g1");
        hub.Connect(guest);
        await hub.HandleAsync(guest, new RvMessage { T = P.Types.Guest, Room = new string('a', 32) });
        Assert.Equal(P.Errors.HostOffline, guest.Last.Code);
    }

    [Fact]
    public async Task Signals_only_flow_inside_the_room()
    {
        var (hub, host, _, room) = await WithHost();
        var guest = new FakePeer("g1");
        hub.Connect(guest);
        await hub.HandleAsync(guest, new RvMessage { T = P.Types.Guest, Room = room });
        Assert.Equal(P.Types.Ready, guest.Last.T);

        await hub.HandleAsync(guest, new RvMessage { T = P.Types.Signal, To = "host", Data = "b2ZlcnRh" });
        Assert.Equal(P.Types.Signal, host.Last.T);
        Assert.Equal("g1", host.Last.From);

        await hub.HandleAsync(host, new RvMessage { T = P.Types.Signal, To = "g1", Data = "cmVzcG9zdGE=" });
        Assert.Equal("host", guest.Last.From);

        // Outro host não alcança o convidado desta sala.
        using var otherSigner = SpaceSigner.Create();
        var other = new FakePeer("h2");
        var nonce = Convert.FromBase64String(hub.Connect(other).Nonce!);
        await hub.HandleAsync(other, new RvMessage { T = P.Types.Host, Key = otherSigner.PublicKeyText, Sig = Convert.ToBase64String(otherSigner.Sign(P.HostProof(nonce))) });
        var before = guest.Sent.Count;
        await hub.HandleAsync(other, new RvMessage { T = P.Types.Signal, To = "g1", Data = "aW50cnVzbw==" });
        Assert.Equal(before, guest.Sent.Count);
        Assert.Equal(P.Types.Error, other.Last.T);
    }

    [Fact]
    public async Task Messages_before_authentication_are_refused()
    {
        var hub = new RendezvousHub(Options);
        var peer = new FakePeer("x");
        hub.Connect(peer);
        await hub.HandleAsync(peer, new RvMessage { T = P.Types.Signal, To = "host", Data = "eA==" });
        Assert.Equal(P.Errors.BadRequest, peer.Last.Code);
        Assert.NotNull(peer.ClosedWith);
    }

    [Fact]
    public async Task Flooding_is_rate_limited_and_then_closed()
    {
        var (hub, _, _, room) = await WithHost(Options with { BurstMessages = 5, MessagesPerSecond = 0.01 });
        var guest = new FakePeer("g1");
        hub.Connect(guest);
        await hub.HandleAsync(guest, new RvMessage { T = P.Types.Guest, Room = room });
        for (var i = 0; i < 12; i++) await hub.HandleAsync(guest, new RvMessage { T = P.Types.Ping });
        Assert.Contains(guest.Sent, m => m.Code == P.Errors.RateLimited);
        Assert.Equal(P.Errors.RateLimited, guest.ClosedWith);
    }

    [Fact]
    public void Connections_per_address_are_capped()
    {
        var hub = new RendezvousHub(Options with { MaxConnectionsPerAddress = 2 });
        var ip = IPAddress.Parse("198.51.100.7");
        Assert.True(hub.TryAdmit(ip));
        Assert.True(hub.TryAdmit(ip));
        Assert.False(hub.TryAdmit(ip));
        hub.Release(ip);
        Assert.True(hub.TryAdmit(ip));
    }

    [Fact]
    public async Task Reconnecting_host_replaces_the_old_connection()
    {
        var (hub, oldHost, signer, room) = await WithHost();
        var fresh = new FakePeer("h1b");
        var nonce = Convert.FromBase64String(hub.Connect(fresh).Nonce!);
        await hub.HandleAsync(fresh, new RvMessage { T = P.Types.Host, Key = signer.PublicKeyText, Sig = Convert.ToBase64String(signer.Sign(P.HostProof(nonce))) });
        Assert.Equal(room, fresh.Last.Room);
        Assert.Equal(P.Errors.Replaced, oldHost.Last.Code);
        Assert.NotNull(oldHost.ClosedWith);
        Assert.Equal(1, hub.Hosts);
    }

    [Fact]
    public async Task Wrong_protocol_version_is_explained()
    {
        var hub = new RendezvousHub(Options);
        var peer = new FakePeer("x");
        hub.Connect(peer);
        await hub.HandleAsync(peer, new RvMessage { V = 99, T = P.Types.Guest, Room = new string('a', 32) });
        Assert.Equal(P.Errors.Version, peer.Last.Code);
    }

    [Fact]
    public void Config_reads_turn_with_region_and_refuses_weak_secrets()
    {
        var env = new Dictionary<string, string?>
        {
            ["RV_TURN_URLS"] = "turn:turn1.exemplo.com.br:3478#sa-east, turns:tcp.exemplo.com.br:5349#x",
            ["RV_TURN_SECRET"] = "curto",
            ["RV_STUN_URLS"] = "stun:stun.exemplo.com.br:3478",
        };
        var options = RendezvousConfig.FromEnvironment(k => env.GetValueOrDefault(k), out var problems);
        Assert.Single(options.TurnUrls);
        Assert.Equal("sa-east", options.TurnUrls[0].Region);
        Assert.Null(options.TurnSecret);
        Assert.Contains(problems, p => p.Contains("curto"));
        Assert.Contains(problems, p => p.Contains("turns:"));
        Assert.True(options.Misconfigured); // segredo fraco: o servidor não sobe
    }

    [Fact]
    public void Unreadable_secret_file_stops_the_server_instead_of_running_without_relay_protection()
    {
        var env = new Dictionary<string, string?>
        {
            ["RV_TURN_URLS"] = "turn:turn1.exemplo.com.br:3478",
            ["RV_TURN_SECRET_FILE"] = Path.Combine(Path.GetTempPath(), "nao-existe-" + Guid.NewGuid().ToString("N")),
        };
        var options = RendezvousConfig.FromEnvironment(k => env.GetValueOrDefault(k), out var problems);
        Assert.True(options.Misconfigured);
        Assert.Null(options.TurnSecret);
        Assert.Contains(problems, p => p.Contains("RV_TURN_SECRET_FILE"));
    }

    [Fact]
    public void Missing_secret_without_file_is_only_a_warning()
    {
        var options = RendezvousConfig.FromEnvironment(_ => null, out _);
        Assert.False(options.Misconfigured); // sem TURN configurado: sinalização só com STUN é válida
    }

    [Theory]
    [InlineData("turn:turn.exemplo.com.br", "turn.exemplo.com.br", 3478)]
    [InlineData("turn:turn.exemplo.com.br:3479", "turn.exemplo.com.br", 3479)]
    [InlineData("turn:[2804:1::10]:3478", "2804:1::10", 3478)]
    [InlineData("turn:turn.exemplo.com.br:3478?transport=udp", "turn.exemplo.com.br", 3478)]
    public void Turn_urls_parse(string url, string host, int port) => Assert.Equal((host, port), TurnRestCredentials.ParseUrl(url));

    [Theory]
    [InlineData("turns:turn.exemplo.com.br:5349")]
    [InlineData("turn:turn.exemplo.com.br:3478?transport=tcp")]
    [InlineData("turn:")]
    [InlineData("turn:host:99999")]
    public void Unsupported_turn_urls_are_refused(string url) => Assert.Null(TurnRestCredentials.ParseUrl(url));
}
