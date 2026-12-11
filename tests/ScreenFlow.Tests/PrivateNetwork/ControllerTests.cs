using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>Sistema falso: sockets UDP no 127.0.0.1 e adaptadores em memória; nada de Windows.</summary>
internal sealed class FakePlatform : INetworkPlatform
{
    public List<MemoryDevice> Devices { get; } = [];
    public List<SwitchableTransport> Transports { get; } = [];
    public List<Ipv4Prefix> Local { get; } = [];
    public IPEndPoint? Mapped { get; set; }
    public PortMappingStatus MappingStatus { get; set; } = PortMappingStatus.NotTried;
    public bool FailDevice { get; set; }
    public (Ipv4Prefix Prefix, uint Address, int Mtu)? LastDevice { get; private set; }

    /// <summary>Portas que já estão em uso neste "PC" (a abertura delas falha como num bind de verdade).</summary>
    public HashSet<int> PortsInUse { get; } = [];
    public List<int> RequestedPorts { get; } = [];

    public IDatagramTransport OpenTransport(int port)
    {
        RequestedPorts.Add(port);
        if (PortsInUse.Contains(port)) throw new System.Net.Sockets.SocketException(10048);
        var transport = new SwitchableTransport();
        Transports.Add(transport);
        return transport;
    }

    public IPacketDevice OpenDevice(Ipv4Prefix prefix, uint address, int mtu)
    {
        if (FailDevice) throw new InvalidOperationException("O Windows recusou criar o adaptador.");
        LastDevice = (prefix, address, mtu);
        var device = new MemoryDevice();
        Devices.Add(device);
        return device;
    }

    public IReadOnlyList<Ipv4Prefix> LocalNetworks() => Local;
    public IReadOnlyList<IPEndPoint> InviteEndpoints(int port, IPEndPoint? mapped, Ipv4Prefix ownPrefix) => [new IPEndPoint(IPAddress.Loopback, Transports.Last().LocalEndPoint.Port)];
    public int Released { get; private set; }
    public int MapAttempts { get; private set; }
    public Task<IPEndPoint?> MapPortAsync(int port, CancellationToken cancellation) { MapAttempts++; return Task.FromResult(Mapped); }
    public Task ReleasePortAsync() { Released++; return Task.CompletedTask; }
}

public sealed class ControllerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-ctrl-" + Guid.NewGuid().ToString("N")[..8]);

    public ControllerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private NetworkController Make(string name, FakePlatform platform, byte key)
        => new(platform, new NetworkStore(Path.Combine(_dir, name), new FakeProtector(keyByte: key)) { AllowLoopback = true });

    [Fact]
    public async Task Hosting_creates_a_device_with_the_host_address_and_reports_the_real_state()
    {
        var platform = new FakePlatform();
        await using var host = Make("host", platform, 1);
        var result = await host.StartHostAsync("Amigos", null, 0, CancellationToken.None);
        Assert.True(result.Ok, result.Message);

        var device = platform.LastDevice!.Value;
        Assert.True(new Ipv4Prefix(0x0A000000, 8).Contains(device.Prefix.Network));
        Assert.Equal(1300, device.Mtu);
        var snapshot = host.Snapshot();
        Assert.Equal(NetworkRole.Host, snapshot.Role);
        Assert.Equal("Amigos", snapshot.NetworkName);
        Assert.Equal(device.Prefix.ToString(), snapshot.Prefix);
        Assert.Empty(snapshot.Members);
        Assert.False(snapshot.PortMapped); // sem UPnP confirmado nada é dito como mapeado
    }

    [Fact]
    public async Task The_host_tries_the_documented_port_first_and_falls_back_to_any_free_one()
    {
        var free = new FakePlatform();
        await using (var first = Make("host-port-a", free, 20))
        {
            Assert.True((await first.StartHostAsync("Rede", null, 0, CancellationToken.None)).Ok);
            Assert.Equal([NetworkController.DefaultHostPort], free.RequestedPorts);
        }
        var busy = new FakePlatform { PortsInUse = { NetworkController.DefaultHostPort } };
        await using var second = Make("host-port-b", busy, 21);
        Assert.True((await second.StartHostAsync("Rede", null, 0, CancellationToken.None)).Ok);
        Assert.Equal([NetworkController.DefaultHostPort, 0], busy.RequestedPorts);
    }

    [Fact]
    public async Task A_confirmed_upnp_mapping_is_reported_and_otherwise_not()
    {
        var platform = new FakePlatform { Mapped = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 45000) };
        await using var host = Make("host", platform, 1);
        Assert.True((await host.StartHostAsync("A", null, 0, CancellationToken.None, useUpnp: true)).Ok);
        Assert.True(host.Snapshot().PortMapped);
        Assert.Equal(1, platform.MapAttempts);
    }

    [Fact]
    public async Task A_mapping_that_stops_renewing_is_no_longer_reported_as_mapped()
    {
        var external = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 45000);
        var platform = new FakePlatform
        {
            Mapped = external,
            MappingStatus = new PortMappingStatus(MappingProtocol.Pcp, true, true, external.Address, external.Port, WanKind.Public, 7200, null),
        };
        await using var host = Make("host-drift", platform, 24);
        Assert.True((await host.StartHostAsync("A", null, 0, CancellationToken.None, useUpnp: true)).Ok);
        var before = host.Snapshot();
        Assert.True(before.PortMapped);
        Assert.True(before.Mapping!.Confirmed);
        Assert.False(before.Mapping.InternetPeerProven);

        // A renovação falhou (o roteador reiniciou, o PCP foi desligado...): a tela não pode continuar dizendo "mapeada".
        platform.MappingStatus = platform.MappingStatus with { Confirmed = false, ExternalPort = 0, Detail = "A renovação do mapeamento falhou." };
        var after = host.Snapshot();
        Assert.False(after.PortMapped);
        Assert.False(after.Mapping!.Confirmed);
        Assert.Contains("NÃO confirmado", NetworkTexts.PortMapping(after.Port, after.Mapping));
    }

    [Fact]
    public async Task The_public_address_typed_by_the_person_appears_in_the_invite_without_claiming_anything_about_the_path()
    {
        await using var host = Make("host-manual", new FakePlatform(), 23);
        Assert.True((await host.StartHostAsync("A", null, 0, CancellationToken.None, publicAddress: IPAddress.Parse("198.51.100.20"))).Ok);
        var link = host.CreateInvite(TimeSpan.FromHours(1), 1, false).Link;
        Assert.Equal(InviteError.None, Invite.TryDecode(InviteLink.ExtractToken(link), DateTimeOffset.UtcNow, out var invite, allowLoopback: true));
        Assert.Contains(invite!.Endpoints, e => e.Address.Equals(IPAddress.Parse("198.51.100.20")));
        Assert.False(host.Snapshot().PortMapped);          // informar o endereço não é uma porta confirmada
        Assert.Equal(PathKind.None, host.Snapshot().Path);  // e ninguém conectou: nada de "direto"
    }

    [Fact]
    public async Task The_router_is_never_asked_to_open_a_port_unless_the_person_chose_it()
    {
        var platform = new FakePlatform { Mapped = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 45000) };
        await using var host = Make("host-noupnp", platform, 22);
        Assert.True((await host.StartHostAsync("A", null, 0, CancellationToken.None)).Ok);
        Assert.Equal(0, platform.MapAttempts);
        Assert.False(host.Snapshot().PortMapped);
    }

    [Fact]
    public async Task A_device_failure_leaves_nothing_open_and_says_why()
    {
        var platform = new FakePlatform { FailDevice = true };
        await using var host = Make("host", platform, 1);
        var result = await host.StartHostAsync("A", null, 0, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Equal(ControllerError.DeviceFailed, result.Error);
        Assert.Contains("adaptador", result.Message);
        Assert.Equal(NetworkRole.None, host.Role);
        // O socket aberto antes do adaptador falhar foi fechado: tentar de novo funciona.
        platform.FailDevice = false;
        Assert.True((await host.StartHostAsync("A", null, 0, CancellationToken.None)).Ok);
    }

    [Theory]
    [InlineData("192.168.1.0/24")]   // fora de 10.0.0.0/8
    [InlineData("10.0.0.0/7")]       // fora de /8-/30 (e fora do 10/8)
    [InlineData("10.1.2.0/31")]      // máscara pequena demais
    [InlineData("10.0.0.0/4")]
    public void Unacceptable_prefixes_are_refused(string text)
    {
        // /4 e /7 não são válidos para o parser de 8 a 30, então nem chegam: só confere os que o parser aceita.
        if (!Ipv4Prefix.TryParse(text, out var prefix)) return;
        Assert.False(NetworkController.IsAcceptablePrefix(prefix, [], out var why));
        Assert.NotEmpty(why);
    }

    [Fact]
    public void A_prefix_inside_ten_slash_eight_that_collides_with_a_local_network_is_refused()
    {
        Assert.True(Ipv4Prefix.TryParse("10.20.30.0/24", out var wanted));
        Assert.True(Ipv4Prefix.TryParse("10.20.0.0/16", out var local));
        Assert.False(NetworkController.IsAcceptablePrefix(wanted, [local], out _));
        Assert.True(NetworkController.IsAcceptablePrefix(wanted, [], out _));
    }

    [Fact]
    public async Task A_second_network_cannot_be_opened_at_the_same_time()
    {
        await using var host = Make("host", new FakePlatform(), 1);
        Assert.True((await host.StartHostAsync("A", null, 0, CancellationToken.None)).Ok);
        var again = await host.StartHostAsync("B", null, 0, CancellationToken.None);
        Assert.False(again.Ok);
        Assert.Equal(ControllerError.Busy, again.Error);
        var join = await host.JoinAsync("screenflow://network/join/qualquer", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.False(join.Ok);
    }

    [Fact]
    public async Task Invite_creation_validates_lifetime_and_uses()
    {
        await using var host = Make("host", new FakePlatform(), 1);
        Assert.False(host.CreateInvite(TimeSpan.FromHours(1), 1, false).Ok); // sem rede aberta
        await host.StartHostAsync("A", null, 0, CancellationToken.None);
        Assert.False(host.CreateInvite(TimeSpan.FromDays(31), 1, false).Ok);
        Assert.False(host.CreateInvite(TimeSpan.FromSeconds(5), 1, false).Ok);
        Assert.False(host.CreateInvite(TimeSpan.FromHours(1), 0, false).Ok);
        Assert.False(host.CreateInvite(TimeSpan.FromHours(1), 101, false).Ok);
        var ok = host.CreateInvite(TimeSpan.FromHours(1), 3, false);
        Assert.True(ok.Ok);
        Assert.StartsWith(Invite.LinkPrefix, ok.Link);
        var invites = host.Snapshot().Invites;
        Assert.Single(invites);
        Assert.True(invites[0].Valid);
    }

    [Fact]
    public async Task Host_and_guest_connect_through_the_controllers_and_see_each_other_with_the_real_path()
    {
        var hostPlatform = new FakePlatform();
        var guestPlatform = new FakePlatform();
        await using var host = Make("host", hostPlatform, 1);
        await using var guest = Make("guest", guestPlatform, 2);
        Assert.True((await host.StartHostAsync("Casa", null, 0, CancellationToken.None)).Ok);
        var invite = host.CreateInvite(TimeSpan.FromHours(1), 2, requiresApproval: false);

        var join = await guest.JoinAsync(invite.Link, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(join.Ok, join.Message);
        Assert.Equal(JoinOutcomeKind.Connected, join.Outcome);
        Assert.Equal(NetworkRole.Guest, guest.Role);

        Assert.True(await Wait.Until(() => host.Snapshot().Members.Any(m => m.State == PeerState.Online && m.Path != PathKind.None)));
        var member = host.Snapshot().Members.Single();
        Assert.Equal(PathKind.Ipv4Direct, member.Path); // loopback IPv4: o único caminho que existe aqui
        Assert.True(await Wait.Until(() => guest.Snapshot().Connection == ConnectionState.Connected && guest.Snapshot().Path != PathKind.None));
        Assert.Equal(host.Snapshot().Prefix, guest.Snapshot().Prefix);
        Assert.Equal(host.Snapshot().HostFingerprint, guest.Snapshot().HostFingerprint);
        // O adaptador do convidado foi criado com o endereço que o anfitrião concedeu.
        Assert.Equal(guest.Snapshot().OwnAddress, Ipv4Prefix.ToIPAddress(guestPlatform.LastDevice!.Value.Address).ToString());

        // O convidado sai: adaptador fechado e o controlador volta a ficar livre.
        Assert.True((await guest.LeaveAsync()).Ok);
        Assert.True(guestPlatform.Devices.Single().Disposed);
        Assert.Equal(NetworkRole.None, guest.Role);
    }

    [Fact]
    public async Task A_garbage_invite_and_an_expired_one_get_the_same_answer()
    {
        await using var guest = Make("guest", new FakePlatform(), 2);
        var garbage = await guest.JoinAsync("isto não é um convite", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.False(garbage.Ok);
        Assert.Equal(JoinOutcomeKind.InvalidInvite, garbage.Outcome);

        await using var host = Make("host", new FakePlatform(), 1);
        await host.StartHostAsync("A", null, 0, CancellationToken.None);
        var link = host.CreateInvite(TimeSpan.FromMinutes(1), 1, false).Link;
        host.RevokeAllInvites();
        var revoked = await guest.JoinAsync(link, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(revoked.Ok);
        Assert.Equal(garbage.Message, revoked.Message); // nada diferencia "revogado" de "inexistente"
    }

    [Fact]
    public async Task Approval_flow_and_revocation_work_through_the_controller()
    {
        await using var host = Make("host", new FakePlatform(), 1);
        await using var guest = Make("guest", new FakePlatform(), 2);
        await host.StartHostAsync("A", null, 0, CancellationToken.None);
        var link = host.CreateInvite(TimeSpan.FromHours(1), 2, requiresApproval: true).Link;
        var join = await guest.JoinAsync(link, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(join.Ok);
        Assert.Equal(JoinOutcomeKind.WaitingApproval, join.Outcome);

        var pending = host.Snapshot().Members.Single();
        Assert.Equal(PeerState.WaitingApproval, pending.State);
        Assert.False((await Task.FromResult(host.Approve("inexistente"))).Ok);
        Assert.True(host.Approve(pending.Id).Ok);
        Assert.True(await Wait.Until(() => guest.Snapshot().Connection == ConnectionState.Connected, 8000));

        Assert.True(host.RevokeMember(pending.Id).Ok);
        Assert.True(await Wait.Until(() => host.Snapshot().Members.Single().State == PeerState.Revoked));
    }

    [Fact]
    public async Task Stopping_the_host_closes_the_device_and_keeps_the_network_settings_unless_asked_to_forget()
    {
        var platform = new FakePlatform();
        await using var host = Make("host", platform, 1);
        await host.StartHostAsync("Casa", null, 0, CancellationToken.None);
        var prefix = host.Snapshot().Prefix;
        Assert.True((await host.StopHostAsync(forget: false)).Ok);
        Assert.True(platform.Devices.Single().Disposed);
        Assert.Equal(1, platform.Released); // o mapeamento de porta (UPnP) é desfeito ao fechar a rede
        Assert.Equal(NetworkRole.None, host.Role);

        // Reabrir reaproveita o prefixo e a identidade da rede (os convites antigos continuam apontando para ela).
        await host.StartHostAsync(null, null, 0, CancellationToken.None);
        Assert.Equal(prefix, host.Snapshot().Prefix);
        Assert.Equal("Casa", host.Snapshot().NetworkName);

        Assert.True((await host.StopHostAsync(forget: true)).Ok);
        Assert.False((await host.StopHostAsync(forget: false)).Ok); // já parado
    }

    [Fact]
    public async Task Pausing_stops_new_members_only()
    {
        await using var host = Make("host", new FakePlatform(), 1);
        await using var guest = Make("guest", new FakePlatform(), 2);
        await host.StartHostAsync("A", null, 0, CancellationToken.None);
        var link = host.CreateInvite(TimeSpan.FromHours(1), 5, false).Link;
        Assert.True(host.Pause(true).Ok);
        Assert.True(host.Snapshot().Paused);
        var join = await guest.JoinAsync(link, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(join.Ok);
        host.Pause(false);
        Assert.True((await guest.JoinAsync(link, TimeSpan.FromSeconds(10), CancellationToken.None)).Ok);
    }
}
