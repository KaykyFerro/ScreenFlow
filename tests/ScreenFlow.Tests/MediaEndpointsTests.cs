using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Security;
using Xunit;

namespace ScreenFlow.Tests;

public class MediaEndpointsTests
{
    // ───────────────────────── Funções puras (rodam em qualquer sistema) ─────────────────────────

    [Fact]
    public void Normalize_devolve_o_IPv4_mapeado_como_IPv4()
    {
        var mapped = new IPEndPoint(IPAddress.Parse("26.11.22.33").MapToIPv6(), 47800);
        var normalized = MediaEndpoints.Normalize(mapped);
        Assert.Equal(AddressFamily.InterNetwork, normalized.AddressFamily);
        Assert.Equal(IPAddress.Parse("26.11.22.33"), normalized.Address);
        Assert.Equal(47800, normalized.Port);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("26.11.22.33"), 47800), normalized);
    }

    [Fact]
    public void Normalize_deixa_IPv4_e_IPv6_de_verdade_como_estao()
    {
        var v4 = new IPEndPoint(IPAddress.Loopback, 1);
        Assert.Same(v4, MediaEndpoints.Normalize(v4));
        var v6 = new IPEndPoint(IPAddress.Parse("2001:db8::1"), 2);
        Assert.Same(v6, MediaEndpoints.Normalize(v6));
        Assert.Equal(IPAddress.Loopback, MediaEndpoints.Normalize(IPAddress.Loopback.MapToIPv6()));
    }

    [Fact]
    public void Normalize_de_SocketAddress_serializado_no_socket_dual_volta_a_IPv4()
    {
        var wire = MediaEndpoints.Serialize(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 5000), ipv6: true);
        Assert.Equal(AddressFamily.InterNetworkV6, wire.Family);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 5000), MediaEndpoints.Normalize(wire));
    }

    [Fact]
    public void Serialize_usa_a_familia_do_socket()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse("192.168.0.9"), 47800);
        Assert.Equal(AddressFamily.InterNetworkV6, MediaEndpoints.Serialize(endpoint, ipv6: true).Family);
        Assert.Equal(AddressFamily.InterNetwork, MediaEndpoints.Serialize(endpoint, ipv6: false).Family);
        // IPv6 de verdade segue como está nos dois casos; IPv4 mapeado num socket IPv4 volta a IPv4.
        var v6 = new IPEndPoint(IPAddress.Parse("2001:db8::5"), 9);
        Assert.Equal(AddressFamily.InterNetworkV6, MediaEndpoints.Serialize(v6, ipv6: true).Family);
        Assert.Equal(AddressFamily.InterNetwork, MediaEndpoints.Serialize(new IPEndPoint(endpoint.Address.MapToIPv6(), 1), ipv6: false).Family);
    }

    [Fact]
    public void Serialize_IPv4_no_modo_IPv4_e_igual_ao_Serialize_de_sempre()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse("192.168.0.9"), 47800);
        Assert.Equal(endpoint.Serialize(), MediaEndpoints.Serialize(endpoint, ipv6: false));
    }

    [Fact]
    public void ForBind_Any_vira_IPv6Any_e_enderecos_IPv4_viram_mapeados()
    {
        Assert.Equal(IPAddress.IPv6Any, MediaEndpoints.ForBind(IPAddress.Any, ipv6: true));
        Assert.Equal(IPAddress.Parse("26.1.2.3").MapToIPv6(), MediaEndpoints.ForBind(IPAddress.Parse("26.1.2.3"), ipv6: true));
        Assert.Equal(IPAddress.IPv6Loopback, MediaEndpoints.ForBind(IPAddress.IPv6Loopback, ipv6: true));
        Assert.Equal(IPAddress.Any, MediaEndpoints.ForBind(IPAddress.Any, ipv6: false));
        Assert.Equal(IPAddress.Loopback, MediaEndpoints.ForBind(IPAddress.Loopback.MapToIPv6(), ipv6: false));
    }

    [Fact]
    public void Comparar_endpoint_recebido_com_o_guardado_funciona_depois_de_normalizar()
    {
        // O que o app guarda (IPv4, do TCP) contra o que o socket dual devolve no ReceiveFrom (mapeado).
        var stored = new IPEndPoint(IPAddress.Parse("26.4.5.6"), 40000);
        var received = new IPEndPoint(stored.Address.MapToIPv6(), 40000);
        Assert.NotEqual(stored, received);
        Assert.Equal(stored, MediaEndpoints.Normalize(received));
    }

    // ───────────────────────── Sockets reais (só com IPv6 no sistema) ─────────────────────────

    private static (PacketCipher Cipher, PacketCipher Peer) Ciphers()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var salt = RandomNumberGenerator.GetBytes(4);
        return (new PacketCipher(key, salt), new PacketCipher(key, salt));
    }

    private static MediaChunk Chunk(byte fill) => new()
    {
        Header = new MediaHeader { Type = MediaPacketType.Audio, FrameId = 7, Count = 1, TimestampUs = 1234 },
        Payload = Enumerable.Repeat(fill, 100).ToArray(),
    };

    private static (MediaHeader Header, byte[] Plain, IPEndPoint From) Receive(Socket socket, PacketCipher cipher)
    {
        socket.ReceiveTimeout = 2000;
        var buffer = new byte[2048];
        var from = MediaEndpoints.ReceiveBuffer(socket);
        var length = socket.ReceiveFrom(buffer, SocketFlags.None, from);
        Assert.True(MediaHeader.TryRead(buffer.AsSpan(0, length), out var header));
        var plain = new byte[header.PayloadLength];
        Assert.True(cipher.TryDecrypt(header.PacketNumber, buffer.AsSpan(0, MediaHeader.Size), buffer.AsSpan(MediaHeader.Size, header.PayloadLength + PacketCipher.TagSize), plain));
        return (header, plain, MediaEndpoints.Normalize(from));
    }

    [Fact]
    public void CreateUdp_cria_socket_dual_quando_ha_IPv6()
    {
        if (!Socket.OSSupportsIPv6 || !MediaEndpoints.UseIPv6) return; // sem IPv6 neste sistema: nada a validar
        using var socket = MediaSender.CreateUdp(IPAddress.Any, 0);
        Assert.Equal(AddressFamily.InterNetworkV6, socket.AddressFamily);
        Assert.True(socket.DualMode);
    }

    [Fact]
    public void MediaSender_dual_entrega_para_um_viewer_IPv4_em_loopback()
    {
        if (!Socket.OSSupportsIPv6 || !MediaEndpoints.UseIPv6) return;
        var (cipher, peer) = Ciphers();
        using var viewer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        viewer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var host = MediaSender.CreateUdp(IPAddress.Loopback, 0);
        var sender = new MediaSender(host);
        ulong counter = 0;
        sender.Send(cipher, ref counter, Chunk(0xAB), MediaEndpoints.Serialize((IPEndPoint)viewer.LocalEndPoint!));
        var (header, plain, _) = Receive(viewer, peer);
        Assert.Equal(7u, header.FrameId);
        Assert.All(plain, b => Assert.Equal(0xAB, b));
    }

    [Fact]
    public void MediaSender_dual_entrega_para_um_viewer_IPv6_em_loopback()
    {
        if (!Socket.OSSupportsIPv6 || !MediaEndpoints.UseIPv6) return;
        var (cipher, peer) = Ciphers();
        using var viewer = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        viewer.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        using var host = MediaSender.CreateUdp(IPAddress.Any, 0);
        var sender = new MediaSender(host);
        ulong counter = 0;
        sender.Send(cipher, ref counter, Chunk(0xCD), MediaEndpoints.Serialize((IPEndPoint)viewer.LocalEndPoint!));
        var (_, plain, _) = Receive(viewer, peer);
        Assert.All(plain, b => Assert.Equal(0xCD, b));
    }

    [Fact]
    public void Socket_dual_recebe_de_origem_IPv4_e_normaliza_o_endereco()
    {
        if (!Socket.OSSupportsIPv6 || !MediaEndpoints.UseIPv6) return;
        var (cipher, peer) = Ciphers();
        using var host = MediaSender.CreateUdp(IPAddress.Loopback, 0);
        using var viewerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        viewerSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var viewer = new MediaSender(viewerSocket);
        ulong counter = 0;
        viewer.Send(cipher, ref counter, Chunk(0x11), MediaEndpoints.Serialize((IPEndPoint)host.LocalEndPoint!, ipv6: false));
        var (_, _, from) = Receive(host, peer);
        // O app compara com o IPv4 do TCP: depois de normalizar é igual.
        Assert.Equal((IPEndPoint)viewerSocket.LocalEndPoint!, from);
    }

    [Fact]
    public void SocketAddress_IPv4_serializado_a_mao_ainda_funciona_no_socket_dual()
    {
        if (!Socket.OSSupportsIPv6 || !MediaEndpoints.UseIPv6) return;
        var (cipher, peer) = Ciphers();
        using var viewer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        viewer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var host = MediaSender.CreateUdp(IPAddress.Loopback, 0);
        ulong counter = 0;
        new MediaSender(host).Send(cipher, ref counter, Chunk(0x22), ((IPEndPoint)viewer.LocalEndPoint!).Serialize());
        var (_, plain, _) = Receive(viewer, peer);
        Assert.All(plain, b => Assert.Equal(0x22, b));
    }

    [Fact]
    public async Task ReceiveFromAsync_com_AnyEndPoint_funciona_no_socket_de_midia()
    {
        // Vale também sem IPv6 (o socket é IPv4 e AnyEndPoint é IPv4Any).
        using var host = MediaSender.CreateUdp(IPAddress.Loopback, 0);
        using var viewer = new Socket(host.AddressFamily == AddressFamily.InterNetworkV6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (viewer.AddressFamily == AddressFamily.InterNetworkV6) viewer.DualMode = true;
        viewer.Bind(new IPEndPoint(viewer.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        var target = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)host.LocalEndPoint!).Port);
        await viewer.SendToAsync(new byte[] { 1, 2, 3 }, SocketFlags.None, host.AddressFamily == AddressFamily.InterNetworkV6 ? new IPEndPoint(IPAddress.Loopback.MapToIPv6(), target.Port) : target);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var result = await host.ReceiveFromAsync(new byte[16], SocketFlags.None, MediaEndpoints.AnyEndPoint(host), timeout.Token);
        Assert.Equal(3, result.ReceivedBytes);
    }
}
