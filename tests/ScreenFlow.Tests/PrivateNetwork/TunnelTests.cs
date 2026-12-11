using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public class TunnelTests
{
    private static readonly Ipv4Prefix Net = new(0x0A4D0300, 24);

    internal static (TunnelSession Guest, TunnelSession Host, JoinDecision Decision, JoinRequest Request) Handshake(
        SpaceSigner host, SpaceSigner guest, InviteCredential? invite = null, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        using var initiator = new HandshakeInitiator(guest, host.PublicKey, 7, "PC do Ana", invite);
        var hello = initiator.CreateHello();
        Assert.True(HandshakeResponder.CheckHello(hello, host.PublicKey));
        using var responder = HandshakeResponder.Begin(host, hello, 9, out var reply)!;
        Assert.NotNull(responder);
        Assert.True(initiator.ProcessReply(reply));
        var join = initiator.CreateJoin();
        var request = responder.OpenJoin(join)!;
        Assert.NotNull(request);
        var decision = new JoinDecision(JoinStatus.Accepted, JoinReason.None, NetProtocol.Version, Net.Address(2), Net.Address(1), Net, NetProtocol.DefaultMtu, false);
        var result = responder.Complete(decision, time, out var hostSession);
        var seen = initiator.ProcessResult(result, time, out var guestSession)!;
        Assert.NotNull(seen);
        return (guestSession!, hostSession!, seen, request);
    }

    [Fact]
    public void A_disposed_session_sends_and_opens_nothing_and_never_throws()
    {
        // Corrida real (apareceu em teste): o host revoga e a sessão é apagada enquanto a pessoa clica em "sair" e o app manda o aviso de saída.
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        var (g, h, _, _) = Handshake(host, guest);
        var packet = new byte[NetProtocol.MaxDatagram];
        var size = g.Seal(InnerKind.IpPacket, new byte[] { 1, 2, 3 }, packet);
        Assert.True(size > 0);
        g.Dispose();
        Assert.Equal(0, g.Seal(InnerKind.IpPacket, new byte[] { 1, 2, 3 }, packet));
        Assert.True(h.TryOpen(packet.AsSpan(0, size), new byte[64], out _, out _)); // o outro lado continua abrindo o que foi enviado antes
        var reply = new byte[NetProtocol.MaxDatagram];
        var replySize = h.Seal(InnerKind.IpPacket, new byte[] { 9 }, reply);
        Assert.False(g.TryOpen(reply.AsSpan(0, replySize), new byte[64], out _, out _));
        g.Dispose(); // apagar duas vezes é inofensivo
        h.Dispose();
    }

    [Fact]
    public void Handshake_derives_matching_keys_and_carries_identity_and_decision()
    {
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        var (g, h, decision, request) = Handshake(host, guest);
        Assert.Equal(guest.PublicKey, request.GuestPublicKey);
        Assert.Equal("PC do Ana", request.DeviceName);
        Assert.Null(request.Invite);
        Assert.Equal(JoinStatus.Accepted, decision.Status);
        Assert.Equal(Net.Address(2), decision.LeaseAddress);
        Assert.Equal(Net, decision.Prefix);

        var buffer = new byte[256];
        var size = g.Seal(InnerKind.IpPacket, [1, 2, 3, 4], buffer);
        Assert.Equal(TunnelSession.DatagramSize(4), size);
        var plain = new byte[64];
        Assert.True(h.TryOpen(buffer.AsSpan(0, size), plain, out var kind, out var length));
        Assert.Equal(InnerKind.IpPacket, kind);
        Assert.Equal([1, 2, 3, 4], plain[..length]);

        size = h.Seal(InnerKind.Control, [9, 9], buffer);
        Assert.True(g.TryOpen(buffer.AsSpan(0, size), plain, out kind, out length));
        Assert.Equal(InnerKind.Control, kind);
    }

    [Fact]
    public void Handshake_carries_the_invite_credential_only_inside_the_encrypted_join()
    {
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        var invite = new InviteCredential(Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(), Enumerable.Range(100, 16).Select(i => (byte)i).ToArray());
        var (_, _, _, request) = Handshake(host, guest, invite);
        Assert.Equal(invite.Id, request.Invite!.Id);
        Assert.Equal(invite.Secret, request.Invite.Secret);

        using var initiator = new HandshakeInitiator(guest, host.PublicKey, 1, "x", invite);
        var hello = initiator.CreateHello();
        using var responder = HandshakeResponder.Begin(host, hello, 2, out var reply)!;
        initiator.ProcessReply(reply);
        var join = initiator.CreateJoin();
        Assert.False(join.AsSpan().IndexOf(invite.Secret) >= 0);
        Assert.False(join.AsSpan().IndexOf(guest.PublicKey) >= 0);
    }

    [Fact]
    public void Hello_without_the_hosts_key_is_dropped_before_any_expensive_work()
    {
        using var host = SpaceSigner.Create();
        using var other = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        using var initiator = new HandshakeInitiator(guest, other.PublicKey, 1, "x", null);
        var hello = initiator.CreateHello();
        Assert.False(HandshakeResponder.CheckHello(hello, host.PublicKey));
        Assert.Null(HandshakeResponder.Begin(host, hello, 2, out _));
        var tampered = (byte[])hello.Clone();
        tampered[10] ^= 1;
        using var real = new HandshakeInitiator(guest, host.PublicKey, 1, "x", null);
        var good = real.CreateHello();
        Assert.True(HandshakeResponder.CheckHello(good, host.PublicKey));
        good[20] ^= 1;
        Assert.False(HandshakeResponder.CheckHello(good, host.PublicKey));
    }

    [Fact]
    public void Guest_rejects_an_impostor_host()
    {
        using var host = SpaceSigner.Create();
        using var impostor = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        using var initiator = new HandshakeInitiator(guest, host.PublicKey, 1, "x", null);
        var hello = initiator.CreateHello();
        // O impostor não passa nem do MAC (não tem a chave do host), mas mesmo um que repassasse o Hello seria pego pela assinatura.
        Assert.Null(HandshakeResponder.Begin(impostor, hello, 2, out _));
        using var viaImpostor = new HandshakeInitiator(guest, impostor.PublicKey, 1, "x", null);
        var hello2 = viaImpostor.CreateHello();
        using var responder = HandshakeResponder.Begin(impostor, hello2, 3, out var reply)!;
        using var wrongExpectation = new HandshakeInitiator(guest, host.PublicKey, 1, "x", null);
        wrongExpectation.CreateHello();
        Assert.False(wrongExpectation.ProcessReply(reply));
    }

    [Fact]
    public void Tampered_reply_join_and_result_are_rejected()
    {
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        using var initiator = new HandshakeInitiator(guest, host.PublicKey, 7, "x", null);
        var hello = initiator.CreateHello();
        using var responder = HandshakeResponder.Begin(host, hello, 9, out var reply)!;
        for (var i = 0; i < reply.Length; i += 7)
        {
            using var probe = new HandshakeInitiator(guest, host.PublicKey, 7, "x", null);
            // Cada tentativa usa um Hello novo: o Reply adulterado nunca bate com a transcrição.
            var h = probe.CreateHello();
            using var r = HandshakeResponder.Begin(host, h, 9, out var rep)!;
            rep[i] ^= 0x40;
            Assert.False(probe.ProcessReply(rep), $"byte {i}");
        }
        Assert.True(initiator.ProcessReply(reply));
        var join = initiator.CreateJoin();
        for (var i = 0; i < join.Length; i += 11)
        {
            var bad = (byte[])join.Clone();
            bad[i] ^= 0x01;
            Assert.Null(responder.OpenJoin(bad));
        }
        Assert.NotNull(responder.OpenJoin(join));
        var result = responder.Complete(JoinDecision.Wait(), TimeProvider.System, out _);
        var badResult = (byte[])result.Clone();
        badResult[^1] ^= 1;
        Assert.Null(initiator.ProcessResult(badResult, TimeProvider.System, out _));
        Assert.Equal(JoinStatus.Pending, initiator.ProcessResult(result, TimeProvider.System, out var none)!.Status);
        Assert.Null(none);
    }

    [Fact]
    public void Replayed_and_tampered_data_packets_are_dropped_without_changing_state()
    {
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        var (g, h, _, _) = Handshake(host, guest);
        var packet = new byte[200];
        var plain = new byte[200];
        var size = g.Seal(InnerKind.IpPacket, [5, 5, 5], packet);
        var copy = packet.AsSpan(0, size).ToArray();
        Assert.True(h.TryOpen(copy, plain, out _, out _));
        Assert.False(h.TryOpen(copy, plain, out _, out _), "repetição");
        var tampered = packet.AsSpan(0, size).ToArray();
        tampered[^1] ^= 1;
        Assert.False(h.TryOpen(tampered, plain, out _, out _), "adulterado");
        var header = packet.AsSpan(0, size).ToArray();
        header[6] ^= 1;
        Assert.False(h.TryOpen(header, plain, out _, out _), "índice/contador");
        // Um pacote adulterado não consome o contador: o original seguinte ainda passa.
        size = g.Seal(InnerKind.IpPacket, [6], packet);
        var next = packet.AsSpan(0, size).ToArray();
        var broken = next.ToArray();
        broken[HeaderBody()] ^= 1;
        Assert.False(h.TryOpen(broken, plain, out _, out _));
        Assert.True(h.TryOpen(next, plain, out _, out _));
        // Direção trocada: um pacote do convidado não abre no próprio convidado.
        Assert.False(g.TryOpen(next, plain, out _, out _));
    }

    private static int HeaderBody() => TunnelSession.HeaderSize + 1;

    [Fact]
    public void Replay_window_accepts_reordering_but_not_repeats_or_ancient_packets()
    {
        var window = new ReplayWindow();
        foreach (var c in new ulong[] { 0, 1, 2, 5, 3, 4 }) { Assert.False(window.WouldReject(c)); window.Accept(c); }
        foreach (var c in new ulong[] { 0, 1, 2, 3, 4, 5 }) Assert.True(window.WouldReject(c));
        window.Accept(10_000);
        Assert.True(window.WouldReject(5));
        Assert.True(window.WouldReject(10_000 - 2048));
        Assert.False(window.WouldReject(10_000 - 2047));
        Assert.False(window.WouldReject(9_999));
        window.Accept(9_999);
        Assert.True(window.WouldReject(9_999));
    }

    [Fact]
    public void Sessions_rekey_and_expire_by_time_and_volume()
    {
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        var clock = new ManualClock();
        var (g, h, _, _) = Handshake(host, guest, time: clock);
        Assert.False(g.NeedsRekey);
        clock.Advance(TunnelSession.RekeyAfter + TimeSpan.FromSeconds(1));
        Assert.True(g.NeedsRekey);
        Assert.False(h.NeedsRekey, "só quem iniciou refaz");
        Assert.False(g.Expired);
        clock.Advance(TunnelSession.RejectAfter);
        Assert.True(g.Expired);
        Assert.Equal(0, g.Seal(InnerKind.Keepalive, [], new byte[64]));
    }

    [Fact]
    public void Version_negotiation_never_picks_a_version_outside_both_ranges()
    {
        Assert.Equal(1, NetProtocol.Negotiate(1, 1));
        Assert.Equal(1, NetProtocol.Negotiate(5, 1));
        Assert.Null(NetProtocol.Negotiate(5, 3)); // o outro exige >= 3 e este fala no máximo a 1
        Assert.Null(NetProtocol.Negotiate(0, 0));
    }

    [Fact]
    public void Mtu_fits_the_largest_screenflow_datagram_without_fragmenting()
    {
        // Mídia: 1150 de dados + 32 de cabeçalho + 16 de tag = 1198; + 8 UDP + 20 IP = 1226 dentro do túnel.
        var media = 1150 + 32 + 16 + 8 + 20;
        Assert.True(media <= NetProtocol.DefaultMtu);
        // Fora do túnel, mesmo em IPv6 com PPPoE (1492).
        Assert.True(NetProtocol.Fits(NetProtocol.DefaultMtu, 1492, outerIpv6: true));
        Assert.True(NetProtocol.Fits(NetProtocol.DefaultMtu, 1492, outerIpv6: false));
        Assert.False(NetProtocol.Fits(NetProtocol.DefaultMtu, 1280, outerIpv6: true));
    }
}

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan span) => _now += span;
}
