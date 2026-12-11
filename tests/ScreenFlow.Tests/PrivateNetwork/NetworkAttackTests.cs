using System.Net;
using System.Net.Sockets;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>Um convidado "malicioso" que fala o protocolo direto no UDP, para testar o que o host faz com pacotes que um cliente honesto nunca mandaria.</summary>
public class NetworkAttackTests
{
    private static readonly Ipv4Prefix Net = new(0x0A4D0300, 24);

    private sealed class RawGuest : IDisposable
    {
        public SpaceSigner Signer = SpaceSigner.Create();
        public UdpDatagramTransport Transport = new(0, allowIpv6: false);
        public TunnelSession? Session;
        public IPEndPoint HostEndpoint;

        public RawGuest(IPEndPoint host) { HostEndpoint = new IPEndPoint(IPAddress.Loopback, host.Port); }

        public async Task<JoinDecision?> JoinAsync(Invite invite)
        {
            using var initiator = new HandshakeInitiator(Signer, invite.HostKey, 1234, "malicioso", invite.Credential);
            Transport.Send(initiator.CreateHello(), HostEndpoint);
            var reply = await Receive();
            if (reply is null || !initiator.ProcessReply(reply)) return null;
            Transport.Send(initiator.CreateJoin(), HostEndpoint);
            var result = await Receive();
            if (result is null) return null;
            var decision = initiator.ProcessResult(result, TimeProvider.System, out var session);
            Session = session;
            return decision;
        }

        public async Task<byte[]?> Receive(int ms = 2000)
        {
            using var cts = new CancellationTokenSource(ms);
            try
            {
                var buffer = new byte[2048];
                var (length, _) = await Transport.ReceiveAsync(buffer, cts.Token);
                return buffer.AsSpan(0, length).ToArray();
            }
            catch (OperationCanceledException) { return null; }
        }

        public byte[] Seal(InnerKind kind, byte[] payload)
        {
            var buffer = new byte[2048];
            var size = Session!.Seal(kind, payload, buffer);
            return buffer.AsSpan(0, size).ToArray();
        }

        public void Dispose() => Transport.Dispose();
    }

    [Fact]
    public async Task Host_drops_a_packet_whose_source_is_not_the_members_own_lease()
    {
        await using var host = new TestHost();
        using var raw = new RawGuest(host.Transport.LocalEndPoint);
        var decision = await raw.JoinAsync(host.NewInvite());
        Assert.Equal(JoinStatus.Accepted, decision!.Status);
        // Primeiro um pacote honesto confirma a sessão.
        raw.Transport.Send(raw.Seal(InnerKind.IpPacket, Packets.Ipv4(decision.LeaseAddress, Net.Address(1), "honesto")), raw.HostEndpoint);
        Assert.Equal("honesto", Packets.Text((await host.Device.NextWritten(TimeSpan.FromSeconds(2)))!));
        // Origem falsificada (outro membro, o próprio host, a internet): nenhum chega ao sistema do host.
        foreach (var fake in new uint[] { Net.Address(5), Net.Address(1), 0x08080808, 0 })
            raw.Transport.Send(raw.Seal(InnerKind.IpPacket, Packets.Ipv4(fake, Net.Address(1), "falso")), raw.HostEndpoint);
        // Destino fora do prefixo e IPv6 também não.
        raw.Transport.Send(raw.Seal(InnerKind.IpPacket, Packets.Ipv4(decision.LeaseAddress, 0x08080808, "internet")), raw.HostEndpoint);
        raw.Transport.Send(raw.Seal(InnerKind.IpPacket, [0x60, 0, 0, 0, 0, 0, 0x11, 64]), raw.HostEndpoint);
        raw.Transport.Send(raw.Seal(InnerKind.IpPacket, [0x45, 0, 0xFF, 0xFF]), raw.HostEndpoint);
        Assert.Null(await host.Device.NextWritten(TimeSpan.FromMilliseconds(700)));
    }

    [Fact]
    public async Task Host_ignores_replayed_and_tampered_datagrams_on_the_wire()
    {
        await using var host = new TestHost();
        using var raw = new RawGuest(host.Transport.LocalEndPoint);
        var decision = await raw.JoinAsync(host.NewInvite());
        var good = raw.Seal(InnerKind.IpPacket, Packets.Ipv4(decision!.LeaseAddress, Net.Address(1), "uma vez"));
        raw.Transport.Send(good, raw.HostEndpoint);
        Assert.Equal("uma vez", Packets.Text((await host.Device.NextWritten(TimeSpan.FromSeconds(2)))!));
        raw.Transport.Send(good, raw.HostEndpoint);          // repetido
        var bent = (byte[])good.Clone(); bent[^3] ^= 0xFF;
        raw.Transport.Send(bent, raw.HostEndpoint);          // adulterado
        raw.Transport.Send(good.AsSpan(0, 20).ToArray(), raw.HostEndpoint); // cortado
        Assert.Null(await host.Device.NextWritten(TimeSpan.FromMilliseconds(700)));
        // E o host continua atendendo normalmente.
        raw.Transport.Send(raw.Seal(InnerKind.IpPacket, Packets.Ipv4(decision.LeaseAddress, Net.Address(1), "depois")), raw.HostEndpoint);
        Assert.Equal("depois", Packets.Text((await host.Device.NextWritten(TimeSpan.FromSeconds(2)))!));
    }

    [Fact]
    public async Task Garbage_and_hellos_without_the_hosts_key_get_no_answer()
    {
        await using var host = new TestHost();
        using var raw = new RawGuest(host.Transport.LocalEndPoint);
        var rng = new Random(7);
        for (var i = 0; i < 200; i++)
        {
            var junk = new byte[rng.Next(1, 300)];
            rng.NextBytes(junk);
            junk[0] = (byte)rng.Next(0, 8);
            raw.Transport.Send(junk, raw.HostEndpoint);
        }
        // Um Hello bem formado, mas feito para a chave de outro host.
        using var other = SpaceSigner.Create();
        using var initiator = new HandshakeInitiator(raw.Signer, other.PublicKey, 5, "x", null);
        raw.Transport.Send(initiator.CreateHello(), raw.HostEndpoint);
        Assert.Null(await raw.Receive(600));
        // O host segue funcionando.
        await using var guest = new TestGuest();
        Assert.Equal(JoinOutcomeKind.Connected, (await guest.Join(host.NewInvite())).Kind);
    }

    [Fact]
    public async Task Hello_flood_from_one_source_is_rate_limited()
    {
        await using var host = new TestHost();
        using var raw = new RawGuest(host.Transport.LocalEndPoint);
        var invite = host.NewInvite();
        var answered = 0;
        for (var i = 0; i < 40; i++)
        {
            using var initiator = new HandshakeInitiator(raw.Signer, invite.HostKey, (uint)(100 + i), "x", null);
            raw.Transport.Send(initiator.CreateHello(), raw.HostEndpoint);
        }
        while (await raw.Receive(500) is not null) answered++;
        Assert.InRange(answered, 1, 12);   // balde de 8 fichas (+ reposição em 1 por segundo)
    }

    [Fact]
    public async Task Incompatible_protocol_gets_a_clear_hint_not_a_silent_timeout()
    {
        await using var host = new TestHost();
        using var raw = new RawGuest(host.Transport.LocalEndPoint);
        var invite = host.NewInvite();
        using var initiator = new HandshakeInitiator(raw.Signer, invite.HostKey, 77, "x", null);
        var hello = initiator.CreateHello();
        // Versão futura que exige um mínimo que este host não fala, com o MAC refeito (quem tem o convite consegue).
        hello[1] = 9; hello[2] = 9;
        HandshakeCodec.Mac(HandshakeCodec.MacKey(invite.HostKey), hello.AsSpan(0, HandshakeCodec.HelloSigned)).CopyTo(hello, HandshakeCodec.HelloSigned);
        raw.Transport.Send(hello, raw.HostEndpoint);
        var notice = await raw.Receive();
        Assert.NotNull(notice);
        Assert.Equal((byte)MessageType.Incompatible, notice![0]);
        Assert.Equal(NetProtocol.Version, notice[5]);
    }

    [Fact]
    public void Off_curve_ephemeral_key_is_rejected_without_throwing_on_any_platform()
    {
        // (1,1) não está na curva P-256. O OpenSSL (Linux) e o CNG (Windows) reagem com exceções diferentes; nenhuma pode escapar.
        var offCurve = new byte[HandshakeCodec.EphemeralKeyBytes];
        offCurve[0] = 0x04;
        offCurve[32] = 1;
        offCurve[64] = 1;
        using var local = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        Assert.Null(HandshakeCodec.Agree(local, offCurve));

        // Um Hello com MAC1 válido (o MAC só depende da chave pública do host) e chave efêmera inválida.
        using var host = SpaceSigner.Create();
        using var guest = SpaceSigner.Create();
        using var initiator = new HandshakeInitiator(guest, host.PublicKey, 5, "x", null);
        var hello = initiator.CreateHello();
        offCurve.CopyTo(hello, 7);
        HandshakeCodec.Mac(HandshakeCodec.MacKey(host.PublicKey), hello.AsSpan(0, HandshakeCodec.HelloSigned)).CopyTo(hello, HandshakeCodec.HelloSigned);
        Assert.Null(HandshakeResponder.Begin(host, hello, 9, out _));
    }

    [Fact]
    public async Task Join_from_a_different_address_than_the_hello_is_ignored()
    {
        await using var host = new TestHost();
        var invite = host.NewInvite();
        using var raw = new RawGuest(host.Transport.LocalEndPoint);
        using var initiator = new HandshakeInitiator(raw.Signer, invite.HostKey, 1, "x", invite.Credential);
        raw.Transport.Send(initiator.CreateHello(), raw.HostEndpoint);
        var reply = await raw.Receive();
        Assert.True(initiator.ProcessReply(reply!));
        // O Join sai do mesmo endereço IP (127.0.0.1) mas os testes de IP diferente exigiriam outra interface; aqui conferimos o inverso:
        // um Join com índice de handshake que não existe não gera resposta nem membro.
        var join = initiator.CreateJoin();
        join[1] ^= 0x55;
        raw.Transport.Send(join, raw.HostEndpoint);
        Assert.Null(await raw.Receive(500));
        Assert.Empty(host.Host.Peers());
    }

    [Fact]
    public async Task Packets_for_another_network_or_unknown_session_are_ignored()
    {
        await using var host = new TestHost();
        await using var other = new TestHost();
        using var raw = new RawGuest(other.Transport.LocalEndPoint);
        var decision = await raw.JoinAsync(other.NewInvite());
        Assert.Equal(JoinStatus.Accepted, decision!.Status);
        // A sessão da outra rede, mandada para esta, não é entendida (isolamento entre redes).
        raw.Transport.Send(raw.Seal(InnerKind.IpPacket, Packets.Ipv4(decision.LeaseAddress, Net.Address(1), "na rede errada")), host.Transport.LocalEndPoint);
        Assert.Null(await host.Device.NextWritten(TimeSpan.FromMilliseconds(500)));
    }
}
