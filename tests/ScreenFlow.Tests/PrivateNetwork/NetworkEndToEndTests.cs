using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>Dois nós de verdade (UDP no 127.0.0.1, criptografia real) com adaptadores virtuais em memória.</summary>
public class NetworkEndToEndTests
{
    private static readonly Ipv4Prefix Net = new(0x0A4D0300, 24);

    [Fact]
    public async Task Guest_joins_with_an_invite_and_ip_packets_flow_both_ways()
    {
        await using var host = new TestHost();
        await using var guest = new TestGuest("PC da Ana");
        var outcome = await guest.Join(host.NewInvite());
        Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.Equal(ConnectionState.Connected, guest.Guest.State);
        Assert.Equal(Net.Address(2), guest.Guest.Lease!.LeaseAddress);
        Assert.Equal(Net.Address(1), guest.Guest.Lease.HostAddress);

        guest.Device.Inject(Packets.Ipv4(Net.Address(2), Net.Address(1), "do convidado"));
        var atHost = await host.Device.NextWritten(TimeSpan.FromSeconds(3));
        Assert.NotNull(atHost);
        Assert.Equal("do convidado", Packets.Text(atHost!));

        host.Device.Inject(Packets.Ipv4(Net.Address(1), Net.Address(2), "do host"));
        var atGuest = await guest.Device.NextWritten(TimeSpan.FromSeconds(3));
        Assert.NotNull(atGuest);
        Assert.Equal("do host", Packets.Text(atGuest!));
    }

    [Fact]
    public async Task Host_lists_the_member_with_real_state_path_and_latency()
    {
        await using var host = new TestHost();
        await using var guest = new TestGuest("PC da Ana");
        // Antes de entrar não há ninguém na lista.
        Assert.Empty(host.Host.Peers());
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
        Assert.True(await Wait.Until(() => host.Host.Peers().Any(p => p.State == PeerState.Online && p.RttMs is not null)));
        var peer = host.Host.Peers().Single();
        Assert.Equal("PC da Ana", peer.Name);
        Assert.Equal(Net.Address(2), peer.Address);
        Assert.Equal(PathKind.Ipv4Direct, peer.Path);
        Assert.True(peer.RttMs is >= 0 and < 1000);
        Assert.True(peer.BytesIn > 0 && peer.BytesOut > 0);
        Assert.True(await Wait.Until(() => guest.Guest.RttMs is not null));
        Assert.Equal(PathKind.Ipv4Direct, guest.Guest.Path);
        Assert.Equal(host.Host.HostFingerprint, guest.Guest.HostFingerprint);
    }

    [Fact]
    public async Task Single_use_invite_cannot_be_reused_by_another_device()
    {
        await using var host = new TestHost();
        await using var first = new TestGuest();
        await using var second = new TestGuest();
        var invite = host.NewInvite(maxUses: 1);
        Assert.Equal(JoinOutcomeKind.Connected, (await first.Join(invite)).Kind);
        var outcome = await second.Join(invite, seconds: 5);
        Assert.Equal(JoinOutcomeKind.Refused, outcome.Kind);
        Assert.Equal(JoinReason.InviteRejected, outcome.Reason);
        Assert.Single(host.Host.Peers());
    }

    [Fact]
    public async Task Same_device_reconnects_without_spending_another_invite_use()
    {
        await using var host = new TestHost();
        var signer = SpaceSigner.Create();
        var invite = host.NewInvite(maxUses: 1);
        for (var i = 0; i < 2; i++)
        {
            var transport = new SwitchableTransport();
            var device = new MemoryDevice();
            await using var guest = new NetworkGuest(new GuestOptions { Signer = signer, Transport = transport, CreateDevice = _ => device, HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50) });
            Assert.Equal(JoinOutcomeKind.Connected, (await guest.ConnectAsync(invite, TimeSpan.FromSeconds(8), CancellationToken.None)).Kind);
            Assert.Equal(Net.Address(2), guest.Lease!.LeaseAddress);
        }
        Assert.Single(host.Host.Peers());
    }

    [Fact]
    public async Task Expired_and_revoked_invites_are_refused()
    {
        await using var host = new TestHost();
        var invite = host.NewInvite();
        Assert.Equal(1, host.Host.Invites.RevokeAll());
        await using var guest = new TestGuest();
        var outcome = await guest.Join(invite, seconds: 5);
        Assert.Equal(JoinOutcomeKind.Refused, outcome.Kind);
        Assert.Equal(JoinReason.InviteRejected, outcome.Reason);

        // Expirado de verdade: o convite carrega a data e o decodificador recusa.
        var created = host.Host.CreateInvite(TimeSpan.FromSeconds(1), 1, false)!.Value;
        var token = InviteLink.ExtractToken(created.Link)!;
        Assert.Equal(InviteError.Expired, Invite.TryDecode(token, DateTimeOffset.UtcNow.AddSeconds(5), out _, allowLoopback: true));
    }

    [Fact]
    public async Task Manual_approval_keeps_the_guest_waiting_until_the_admin_approves()
    {
        await using var host = new TestHost();
        Member? requested = null;
        host.Host.JoinRequested += m => requested = m;
        await using var guest = new TestGuest("PC do Beto");
        var joining = guest.Join(host.NewInvite(approval: true), seconds: 20);
        Assert.True(await Wait.Until(() => requested is not null));
        Assert.True(await Wait.Until(() => guest.Guest.State == ConnectionState.WaitingApproval));
        var pending = host.Host.Peers().Single();
        Assert.Equal(PeerState.WaitingApproval, pending.State);
        host.Device.Inject(Packets.Ipv4(Net.Address(1), Net.Address(2), "cedo demais"));
        Assert.True(host.Host.Approve(pending.Id));
        Assert.Equal(JoinOutcomeKind.Connected, (await joining).Kind);
        Assert.Equal(PeerState.Online, (await WaitFor(host, PeerState.Online)).State);
    }

    private static async Task<PeerStatus> WaitFor(TestHost host, PeerState state)
    {
        Assert.True(await Wait.Until(() => host.Host.Peers().Any(p => p.State == state)));
        return host.Host.Peers().First(p => p.State == state);
    }

    [Fact]
    public async Task Declined_request_never_connects()
    {
        await using var host = new TestHost();
        await using var guest = new TestGuest();
        var joining = guest.Join(host.NewInvite(approval: true), seconds: 3);
        Assert.True(await Wait.Until(() => host.Host.Peers().Any(p => p.State == PeerState.WaitingApproval)));
        Assert.True(host.Host.Decline(host.Host.Peers().Single().Id));
        var outcome = await joining;
        Assert.NotEqual(JoinOutcomeKind.Connected, outcome.Kind);
        Assert.DoesNotContain(host.Host.Peers(), p => p.State == PeerState.Online);
    }

    [Fact]
    public async Task Revoked_member_is_cut_immediately_and_cannot_come_back()
    {
        await using var host = new TestHost();
        await using var guest = new TestGuest();
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
        var id = host.Host.Peers().Single().Id;
        Assert.True(host.Host.Revoke(id));
        Assert.True(await Wait.Until(() => guest.Guest.State == ConnectionState.Refused), "o convidado soube que foi removido");
        guest.Device.Inject(Packets.Ipv4(Net.Address(2), Net.Address(1), "depois de revogado"));
        Assert.Null(await host.Device.NextWritten(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(PeerState.Revoked, host.Host.Peers().Single().State);

        // Mesmo com um convite novo, a mesma chave continua revogada.
        await using var again = new NetworkGuest(new GuestOptions { Signer = guest.Signer, Transport = new SwitchableTransport(), CreateDevice = _ => new MemoryDevice(), HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50) });
        var outcome = await again.ConnectAsync(host.NewInvite(), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(JoinOutcomeKind.Refused, outcome.Kind);
        Assert.Equal(JoinReason.Revoked, outcome.Reason);
    }

    [Fact]
    public async Task Paused_network_refuses_new_devices()
    {
        await using var host = new TestHost();
        host.Host.Paused = true;
        await using var guest = new TestGuest();
        var outcome = await guest.Join(host.NewInvite(), seconds: 5);
        Assert.Equal(JoinOutcomeKind.Refused, outcome.Kind);
        Assert.Equal(JoinReason.NetworkPaused, outcome.Reason);
    }

    [Fact]
    public async Task Guests_cannot_reach_each_other_by_default_and_can_when_both_are_allowed()
    {
        await using var host = new TestHost();
        await using var a = new TestGuest("A");
        await using var b = new TestGuest("B");
        Assert.Equal(JoinOutcomeKind.Connected, (await a.Join(host.NewInvite())).Kind);
        Assert.Equal(JoinOutcomeKind.Connected, (await b.Join(host.NewInvite())).Kind);
        var peers = host.Host.Peers();
        var ida = peers.Single(p => p.Name == "A").Id;
        var idb = peers.Single(p => p.Name == "B").Id;

        a.Device.Inject(Packets.Ipv4(Net.Address(2), Net.Address(3), "a para b"));
        Assert.Null(await b.Device.NextWritten(TimeSpan.FromMilliseconds(600)));

        Assert.True(host.Host.SetPermissions(ida, MemberPermissions.ReachHost | MemberPermissions.ReachPeers));
        Assert.True(host.Host.SetPermissions(idb, MemberPermissions.ReachHost | MemberPermissions.ReachPeers));
        // O convidado só passa a aceitar tráfego de outros membros depois de uma nova decisão do host (nova sessão).
        await a.DisposeAsync();
        await b.DisposeAsync();
        var aDevice = new MemoryDevice();
        await using var a2 = new NetworkGuest(new GuestOptions { Signer = a.Signer, Transport = new SwitchableTransport(), CreateDevice = _ => aDevice, HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50) });
        var bDevice = new MemoryDevice();
        await using var b2 = new NetworkGuest(new GuestOptions { Signer = b.Signer, Transport = new SwitchableTransport(), CreateDevice = _ => bDevice, HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50) });
        var invite = host.NewInvite();
        Assert.Equal(JoinOutcomeKind.Connected, (await a2.ConnectAsync(invite, TimeSpan.FromSeconds(8), CancellationToken.None)).Kind);
        Assert.Equal(JoinOutcomeKind.Connected, (await b2.ConnectAsync(invite, TimeSpan.FromSeconds(8), CancellationToken.None)).Kind);
        Assert.True(a2.Lease!.PeersAllowed);
        aDevice.Inject(Packets.Ipv4(a2.Lease.LeaseAddress, b2.Lease!.LeaseAddress, "a para b, agora"));
        var arrived = await bDevice.NextWritten(TimeSpan.FromSeconds(3));
        Assert.NotNull(arrived);
        Assert.Equal("a para b, agora", Packets.Text(arrived!));
    }

    [Fact]
    public async Task Guest_never_sends_anything_outside_the_virtual_prefix()
    {
        await using var host = new TestHost();
        await using var guest = new TestGuest();
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
        var before = host.Host.Peers().Single().BytesIn;
        // Internet, LAN do host e endereço de outro prefixo: nada disso entra no túnel.
        guest.Device.Inject(Packets.Ipv4(Net.Address(2), 0x08080808, "internet"));
        guest.Device.Inject(Packets.Ipv4(Net.Address(2), 0xC0A80101, "lan do host"));
        guest.Device.Inject(Packets.Ipv4(Net.Address(2), 0xFFFFFFFF, "broadcast"));
        guest.Device.Inject(Packets.Ipv4(Net.Address(9), Net.Address(1), "origem falsa"));
        Assert.Null(await host.Device.NextWritten(TimeSpan.FromMilliseconds(600)));
    }

    [Fact]
    public async Task Prefix_that_conflicts_with_a_local_network_is_not_accepted()
    {
        await using var host = new TestHost();
        await using var guest = new TestGuest(localNetworks: [new Ipv4Prefix(0x0A4D0000, 16)]);
        var outcome = await guest.Join(host.NewInvite(), seconds: 5);
        Assert.Equal(JoinOutcomeKind.PrefixConflict, outcome.Kind);
        Assert.Contains("conflita", outcome.Detail);
    }

    [Fact]
    public async Task Guest_refuses_a_host_that_is_not_the_one_in_the_invite()
    {
        await using var real = new TestHost();
        await using var impostor = new TestHost();
        var invite = real.NewInvite();
        // Mesmo convite, mas apontando para o endereço do impostor: o MAC nem passa (ele não tem a chave do host).
        var forged = invite with { Endpoints = [impostor.Transport.LocalEndPoint] };
        await using var guest = new TestGuest();
        var outcome = await guest.Join(forged, seconds: 3);
        Assert.Equal(JoinOutcomeKind.Unreachable, outcome.Kind);
        Assert.Empty(impostor.Host.Peers());
    }

    [Fact]
    public async Task Tunnel_survives_a_temporary_internet_outage_and_recovers()
    {
        await using var host = new TestHost(timeout: TimeSpan.FromMilliseconds(900));
        await using var guest = new TestGuest(timeout: TimeSpan.FromMilliseconds(900));
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
        host.Transport.Cut = true;
        Assert.True(await Wait.Until(() => guest.Guest.State == ConnectionState.Reconnecting, 6000), "o convidado percebe a queda");
        Assert.True(await Wait.Until(() => host.Host.Peers().Single().State == PeerState.Offline, 6000), "o host mostra offline");
        host.Transport.Cut = false;
        Assert.True(await Wait.Until(() => guest.Guest.State == ConnectionState.Connected, 20000), "reconecta sozinho");
        Assert.True(await Wait.Until(() => host.Host.Peers().Single().State == PeerState.Online, 10000));
        guest.Device.Inject(Packets.Ipv4(Net.Address(2), Net.Address(1), "depois da queda"));
        var arrived = await host.Device.NextWritten(TimeSpan.FromSeconds(3));
        Assert.Equal("depois da queda", Packets.Text(arrived!));
    }

    [Fact]
    public async Task Closing_the_network_tells_every_guest()
    {
        var host = new TestHost();
        await using var guest = new TestGuest();
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
        await host.DisposeAsync();
        Assert.True(await Wait.Until(() => guest.Guest.State == ConnectionState.Closed));
        Assert.True(guest.Device.Disposed);
    }

    [Fact]
    public async Task Guest_leaving_marks_it_offline_and_releases_the_adapter()
    {
        await using var host = new TestHost();
        var guest = new TestGuest();
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
        await guest.DisposeAsync();
        Assert.True(guest.Device.Disposed);
        Assert.True(await Wait.Until(() => host.Host.Peers().Single().State == PeerState.Offline));
    }

    [Fact]
    public async Task Twenty_guests_can_join_and_the_twenty_first_is_refused()
    {
        await using var host = new TestHost(maxMembers: 20);
        var guests = new List<TestGuest>();
        try
        {
            var invite = host.NewInvite(maxUses: 30);
            for (var i = 0; i < 20; i++)
            {
                var g = new TestGuest($"PC {i}");
                guests.Add(g);
            }
            var outcomes = await Task.WhenAll(guests.Select(g => g.Join(invite, seconds: 30)));
            Assert.All(outcomes, o => Assert.Equal(JoinOutcomeKind.Connected, o.Kind));
            Assert.Equal(20, host.Host.Peers().Count(p => p.State == PeerState.Online || p.State == PeerState.Offline));
            Assert.Equal(20, host.Host.Peers().Select(p => p.Address).Distinct().Count());
            var extra = new TestGuest("PC 21");
            guests.Add(extra);
            var refused = await extra.Join(invite, seconds: 5);
            Assert.Equal(JoinReason.NetworkFull, refused.Reason);
        }
        finally
        {
            foreach (var g in guests) await g.DisposeAsync();
        }
    }
}
