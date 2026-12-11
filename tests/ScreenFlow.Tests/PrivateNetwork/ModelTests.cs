using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public class ModelTests
{
    [Fact]
    public void Prefix_math_and_parsing()
    {
        Assert.True(Ipv4Prefix.TryParse("10.77.3.9/24", out var prefix));
        Assert.Equal("10.77.3.0/24", prefix.ToString());
        Assert.True(prefix.Contains(IPAddress.Parse("10.77.3.200")));
        Assert.False(prefix.Contains(IPAddress.Parse("10.77.4.1")));
        Assert.Equal(254, prefix.HostCapacity);
        Assert.True(prefix.Overlaps(new Ipv4Prefix(0x0A4D0000, 16)));
        Assert.False(prefix.Overlaps(new Ipv4Prefix(0x0A4E0300, 24)));
        foreach (var bad in new[] { "", "10.0.0.0", "10.0.0.0/7", "10.0.0.0/31", "x/24", "10.0.0.0/abc", "300.1.1.1/24" })
            Assert.False(Ipv4Prefix.TryParse(bad, out _), bad);
    }

    [Fact]
    public void Picked_prefix_never_overlaps_local_networks_radmin_tailscale_or_cgnat()
    {
        var inUse = new List<Ipv4Prefix> { new(0xC0A80100, 24), new(0x0A000000, 24), new(0x0A4D0000, 16) };
        for (var seed = 0; seed < 200; seed++)
        {
            var picked = PrefixPicker.Pick(inUse, 24, new Random(seed))!.Value;
            Assert.All(inUse.Concat(PrefixPicker.Reserved), r => Assert.False(r.Overlaps(picked), $"{picked} x {r}"));
            Assert.True(new Ipv4Prefix(0x0A000000, 8).Contains(picked.Network));
        }
        // Se o PC já usa quase tudo o 10/8, ainda acha uma faixa livre; se usa tudo, devolve null.
        Assert.NotNull(PrefixPicker.Pick([new Ipv4Prefix(0x0A000000, 9)], 24, new Random(1)));
        Assert.Null(PrefixPicker.Pick([new Ipv4Prefix(0x0A000000, 8)], 24, new Random(1)));
    }

    [Fact]
    public void Conflict_with_local_networks_is_detected_for_the_guest_side()
    {
        var net = new Ipv4Prefix(0x0A4D0300, 24);
        Assert.NotNull(PrefixPicker.FindConflict(net, [new Ipv4Prefix(0xC0A80100, 24), new Ipv4Prefix(0x0A000000, 8)]));
        Assert.Null(PrefixPicker.FindConflict(net, [new Ipv4Prefix(0xC0A80100, 24)]));
    }

    [Fact]
    public void Leases_are_unique_stable_released_and_capped()
    {
        var leases = new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24), maxMembers: 3);
        Assert.Equal(0x0A4D0301u, leases.HostAddress);
        var a = leases.Lease("a")!.Value;
        var b = leases.Lease("b")!.Value;
        var c = leases.Lease("c")!.Value;
        Assert.Equal([0x0A4D0302u, 0x0A4D0303u, 0x0A4D0304u], [a, b, c]);
        Assert.Equal(a, leases.Lease("a"));
        Assert.Null(leases.Lease("d"));
        leases.Release("b");
        Assert.Equal(b, leases.Lease("d"));
        Assert.True(new LeaseTable(new Ipv4Prefix(0x0A000000, 24)).Restore("x", 0x0A000005));
        Assert.False(new LeaseTable(new Ipv4Prefix(0x0A000000, 24)).Restore("x", 0x0A000001), "o do host");
        Assert.False(new LeaseTable(new Ipv4Prefix(0x0A000000, 24)).Restore("x", 0x0B000005), "fora do prefixo");
    }

    private static (SpaceSigner Host, Invite Invite, string Token) NewInvite(TimeSpan? life = null, IEnumerable<IPEndPoint>? endpoints = null)
    {
        var host = SpaceSigner.Create();
        var invite = new Invite(new byte[16], System.Security.Cryptography.RandomNumberGenerator.GetBytes(16), System.Security.Cryptography.RandomNumberGenerator.GetBytes(16),
            DateTimeOffset.UtcNow + (life ?? TimeSpan.FromHours(1)), host.PublicKey, "Rede da Ana", (endpoints ?? [IPEndPoint.Parse("203.0.113.9:47820"), IPEndPoint.Parse("[2001:db8::1]:47820")]).ToList(), true);
        return (host, invite, invite.Encode(host));
    }

    [Fact]
    public void Invite_round_trips_and_carries_no_private_material()
    {
        var (host, invite, token) = NewInvite();
        Assert.Equal(InviteError.None, Invite.TryDecode(token, DateTimeOffset.UtcNow, out var decoded));
        Assert.Equal("Rede da Ana", decoded!.NetworkName);
        Assert.True(decoded.RequiresApproval);
        Assert.Equal(host.PublicKey, decoded.HostKey);
        Assert.Equal(invite.InviteId, decoded.InviteId);
        Assert.Equal(2, decoded.Endpoints.Count);
        Assert.Equal(65, host.PublicKey.Length);
        // A chave privada nunca está no token.
        Assert.False(Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/').PadRight((token.Length + 3) / 4 * 4, '=')).AsSpan().IndexOf(host.Export().AsSpan(7, 32)) >= 0);
        Assert.StartsWith("screenflow://network/join/", invite.Link(host));
    }

    [Fact]
    public void Invite_rejects_tampering_expiry_truncation_and_bad_endpoints()
    {
        var (_, _, token) = NewInvite();
        Assert.Equal(InviteError.Expired, Invite.TryDecode(token, DateTimeOffset.UtcNow.AddHours(2), out _));
        for (var i = 0; i < token.Length; i += 9)
        {
            var chars = token.ToCharArray();
            chars[i] = chars[i] == 'A' ? 'B' : 'A';
            var result = Invite.TryDecode(new string(chars), DateTimeOffset.UtcNow, out var invite);
            Assert.NotEqual(InviteError.None, result);
            Assert.Null(invite);
        }
        Assert.Equal(InviteError.Malformed, Invite.TryDecode(token[..40], DateTimeOffset.UtcNow, out _));
        Assert.Equal(InviteError.Malformed, Invite.TryDecode("", DateTimeOffset.UtcNow, out _));
        Assert.Equal(InviteError.Malformed, Invite.TryDecode(new string('A', 5000), DateTimeOffset.UtcNow, out _));
        Assert.Equal(InviteError.Malformed, Invite.TryDecode("não é base64!", DateTimeOffset.UtcNow, out _));
        // Endereços que não servem (0.0.0.0, multicast, link-local, loopback) nem entram no convite assinado.
        foreach (var bad in new[] { "0.0.0.0:1000", "224.0.0.1:1000", "169.254.1.1:1000", "127.0.0.1:1000", "[fe80::1]:1000", "[ff02::1]:1000", "255.255.255.255:1000" })
        {
            var (_, _, t) = NewInvite(endpoints: [IPEndPoint.Parse(bad)]);
            Assert.True(InviteError.Malformed == Invite.TryDecode(t, DateTimeOffset.UtcNow, out _), bad);
        }
        Assert.Equal(InviteError.None, Invite.TryDecode(NewInvite(endpoints: [IPEndPoint.Parse("127.0.0.1:1000")]).Token, DateTimeOffset.UtcNow, out _, allowLoopback: true));
    }

    [Fact]
    public void Invite_link_parsing_is_strict()
    {
        var (_, _, token) = NewInvite();
        Assert.Equal(token, InviteLink.ExtractToken($"screenflow://network/join/{token}"));
        Assert.Equal(token, InviteLink.ExtractToken($"SCREENFLOW://NETWORK/JOIN/{token}"));
        Assert.Equal(token, InviteLink.ExtractToken($"  Entre na minha rede: screenflow://network/join/{token}  Valeu!"));
        Assert.Equal(token, InviteLink.ExtractToken(token));
        foreach (var bad in new[]
                 {
                     null, "", "   ", "screenflow://network/join/", "screenflow://network/join/abc", $"screenflow://network/join/{token}?x=1",
                     $"screenflow://network/join/{token}#frag", $"screenflow://network/join/../{token}", $"https://evil.example/screenflow://network/join/{token}x/y",
                     "screenflow://admin/run/calc.exe", "file:///c:/windows/system32/calc.exe", new string('A', 5000),
                 })
        {
            var extracted = InviteLink.ExtractToken(bad);
            // O único aceito pode ser o token puro; nada que tenha consulta, fragmento, caminho extra ou outro host.
            Assert.True(extracted is null || extracted == token, $"{bad} -> {extracted}");
            if (bad is not null && bad.Contains('?') || bad is not null && bad.Contains('#')) Assert.Null(extracted);
        }
        Assert.Equal(token, InviteLink.FromCommandLine(["--bandeja", $"screenflow://network/join/{token}"]));
        Assert.Null(InviteLink.FromCommandLine(["--bandeja", "--diagnostico", "screenflow://network/join/x"]));
    }

    [Fact]
    public void Invite_book_enforces_uses_expiry_revocation_and_never_reveals_which()
    {
        var book = new InviteBook();
        var now = DateTimeOffset.UtcNow;
        var (info, credential) = book.Create(now, TimeSpan.FromHours(1), 2, requiresApproval: true)!.Value;
        Assert.True(book.TryRedeem(credential, now, out var approval));
        Assert.True(approval);
        Assert.True(book.TryRedeem(credential, now, out _));
        Assert.False(book.TryRedeem(credential, now, out _), "vagas acabaram");

        var (info2, c2) = book.Create(now, TimeSpan.FromMinutes(5), 5, false)!.Value;
        Assert.False(book.TryRedeem(c2, now.AddMinutes(6), out _), "expirou");
        Assert.True(book.Revoke(info2.Id));
        Assert.False(book.TryRedeem(c2, now, out _), "revogado");
        Assert.False(book.TryRedeem(new InviteCredential(c2.Id, new byte[16]), now, out _), "segredo errado");
        Assert.False(book.TryRedeem(new InviteCredential(new byte[16], c2.Secret), now, out _), "id inexistente");
        Assert.Null(book.Create(now, TimeSpan.Zero, 1, false));
        Assert.Null(book.Create(now, TimeSpan.FromDays(90), 1, false));
        Assert.Null(book.Create(now, TimeSpan.FromHours(1), 0, false));
    }

    [Fact]
    public void Invite_book_persists_hashes_only()
    {
        var book = new InviteBook();
        var (_, credential) = book.Create(DateTimeOffset.UtcNow, TimeSpan.FromHours(1), 1, false)!.Value;
        var json = book.Save();
        Assert.DoesNotContain(Convert.ToHexString(credential.Secret), json, StringComparison.OrdinalIgnoreCase);
        var restored = new InviteBook();
        restored.Load(json);
        Assert.True(restored.TryRedeem(credential, DateTimeOffset.UtcNow, out _));
        Assert.False(restored.TryRedeem(credential, DateTimeOffset.UtcNow, out _));
        new InviteBook().Load("{ isso não é json");
        new InviteBook().Load(new string('x', 500_000));
    }

    [Fact]
    public void Member_book_admits_approves_revokes_and_persists_without_secrets()
    {
        var leases = new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24), 3);
        var members = new MemberBook(leases);
        using var key = SpaceSigner.Create();
        var now = DateTimeOffset.UtcNow;
        var pending = members.Admit(key.PublicKey, "Ana", needsApproval: true, now)!;
        Assert.Equal(MemberState.Pending, pending.State);
        Assert.Equal(0u, pending.Lease);
        Assert.Same(pending, members.Admit(key.PublicKey, "outro nome", false, now));
        Assert.True(members.Approve(pending.Id));
        Assert.Equal(0x0A4D0302u, pending.Lease);
        Assert.Equal(MemberPermissions.ReachHost, pending.Permissions);
        Assert.Same(pending, members.FindByAddress(pending.Lease));

        var json = members.Save();
        Assert.DoesNotContain("PrivateKey", json);
        var again = new MemberBook(new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24), 3));
        again.Load(json);
        Assert.Equal(0x0A4D0302u, again.Find(key.PublicKey)!.Lease);

        Assert.True(members.Revoke(pending.Id));
        Assert.Equal(0u, pending.Lease);
        Assert.Null(members.FindByAddress(0x0A4D0302));
        Assert.Equal(MemberState.Revoked, members.Admit(key.PublicKey, "Ana", false, now)!.State);
        Assert.Equal(0u, leases.Find(pending.Id) ?? 0u);
        Assert.Equal(1, members.PurgePending(now.AddHours(1), TimeSpan.FromMinutes(10)) + 1);
        new MemberBook(leases).Load("[{\"Id\":\"x\",\"PublicKey\":\"AAAA\"}]");
    }

    [Fact]
    public void Member_book_enforces_the_member_limit_and_purges_stale_requests()
    {
        var members = new MemberBook(new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24), 2));
        var now = DateTimeOffset.UtcNow;
        using var k1 = SpaceSigner.Create(); using var k2 = SpaceSigner.Create(); using var k3 = SpaceSigner.Create();
        Assert.NotNull(members.Admit(k1.PublicKey, "1", true, now));
        Assert.NotNull(members.Admit(k2.PublicKey, "2", false, now));
        Assert.Null(members.Admit(k3.PublicKey, "3", false, now));
        Assert.Equal(1, members.PurgePending(now.AddMinutes(11), TimeSpan.FromMinutes(10)));
        Assert.NotNull(members.Admit(k3.PublicKey, "3", false, now));
    }

    [Fact]
    public void Router_enforces_cryptokey_rules()
    {
        var leases = new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24));
        var members = new MemberBook(leases);
        using var k1 = SpaceSigner.Create(); using var k2 = SpaceSigner.Create();
        var a = members.Admit(k1.PublicKey, "A", false, DateTimeOffset.UtcNow)!;
        var b = members.Admit(k2.PublicKey, "B", false, DateTimeOffset.UtcNow)!;
        var toHost = Packets.Ipv4(a.Lease, leases.HostAddress);
        Assert.Equal(RouteAction.DeliverLocal, PacketRouter.HostInbound(toHost, a, leases, members, out _));
        Assert.Equal(RouteAction.Drop, PacketRouter.HostInbound(Packets.Ipv4(b.Lease, leases.HostAddress), a, leases, members, out _));
        Assert.True(RouteAction.Drop == PacketRouter.HostInbound(Packets.Ipv4(a.Lease, b.Lease), a, leases, members, out _), "membro a membro desligado");
        a.Permissions |= MemberPermissions.ReachPeers;
        Assert.True(RouteAction.Drop == PacketRouter.HostInbound(Packets.Ipv4(a.Lease, b.Lease), a, leases, members, out _), "o destino também precisa permitir");
        b.Permissions |= MemberPermissions.ReachPeers;
        Assert.Equal(RouteAction.ForwardToPeer, PacketRouter.HostInbound(Packets.Ipv4(a.Lease, b.Lease), a, leases, members, out var target));
        Assert.Same(b, target);
        Assert.Equal(RouteAction.Drop, PacketRouter.HostInbound(Packets.Ipv4(a.Lease, 0xFFFFFFFF), a, leases, members, out _));
        Assert.True(RouteAction.Drop == PacketRouter.HostInbound(Packets.Ipv4(a.Lease, 0x0A4D03FF), a, leases, members, out _), "broadcast do prefixo");
        a.State = MemberState.Revoked;
        Assert.Equal(RouteAction.Drop, PacketRouter.HostInbound(toHost, a, leases, members, out _));
        Assert.False(PacketRouter.TryParseIpv4([0x45, 0, 0, 10], out _, out _));
        Assert.False(PacketRouter.TryParseIpv4([0x65, 0, 0, 30, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], out _, out _));
    }
}
