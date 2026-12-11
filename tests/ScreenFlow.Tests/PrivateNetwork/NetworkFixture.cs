using System.Buffers.Binary;
using System.Net;
using System.Threading.Channels;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>Adaptador virtual em memória: <see cref="Inject"/> é o sistema mandando um pacote; <see cref="NextWritten"/> é o que o túnel entregou ao sistema.</summary>
internal sealed class MemoryDevice : IPacketDevice
{
    private readonly Channel<byte[]> _fromSystem = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _toSystem = Channel.CreateUnbounded<byte[]>();

    public int Mtu => NetProtocol.DefaultMtu;
    public bool Disposed { get; private set; }

    public void Inject(byte[] packet) => _fromSystem.Writer.TryWrite(packet);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation)
    {
        var packet = await _fromSystem.Reader.ReadAsync(cancellation);
        packet.CopyTo(buffer);
        return packet.Length;
    }

    public bool Write(ReadOnlySpan<byte> packet) => _toSystem.Writer.TryWrite(packet.ToArray());

    public async Task<byte[]?> NextWritten(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try { return await _toSystem.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
    }

    public int PendingWritten => _toSystem.Reader.Count;

    public void Dispose()
    {
        Disposed = true;
        _fromSystem.Writer.TryComplete();
    }
}

/// <summary>Um transporte UDP de verdade no 127.0.0.1 com uma chave para "cortar a internet" (descarta tudo nos dois sentidos).</summary>
internal sealed class SwitchableTransport : IDatagramTransport
{
    private readonly UdpDatagramTransport _inner = new(0, allowIpv6: false);
    public volatile bool Cut;
    public long Dropped;

    public IPEndPoint LocalEndPoint => new(IPAddress.Loopback, _inner.LocalEndPoint.Port);

    public void Send(ReadOnlySpan<byte> data, IPEndPoint to)
    {
        if (Cut) { Interlocked.Increment(ref Dropped); return; }
        _inner.Send(data, to);
    }

    public async ValueTask<(int Length, IPEndPoint From)> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellation)
    {
        while (true)
        {
            var result = await _inner.ReceiveAsync(buffer, cancellation);
            if (!Cut) return result;
        }
    }

    public void Dispose() => _inner.Dispose();
}

internal static class Packets
{
    /// <summary>Um pacote IPv4 mínimo (UDP) com origem e destino dados e um texto de conteúdo.</summary>
    public static byte[] Ipv4(uint source, uint destination, string text = "oi")
    {
        var payload = System.Text.Encoding.ASCII.GetBytes(text);
        var packet = new byte[20 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
        packet[8] = 64;
        packet[9] = 17;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12), source);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), destination);
        payload.CopyTo(packet, 20);
        return packet;
    }

    public static string Text(byte[] packet) => System.Text.Encoding.ASCII.GetString(packet, 20, packet.Length - 20);
}

internal sealed class TestHost : IAsyncDisposable
{
    public SpaceSigner Signer { get; } = SpaceSigner.Create();
    public SwitchableTransport Transport { get; } = new();
    public MemoryDevice Device { get; } = new();
    public NetworkHost Host { get; }

    public TestHost(int maxMembers = 20, TimeSpan? keepalive = null, TimeSpan? timeout = null, TimeProvider? time = null)
    {
        var leases = new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24), maxMembers);
        var transport = Transport;
        Host = new NetworkHost(new HostOptions
        {
            Signer = Signer, Transport = transport, Device = Device, NetworkName = "Rede de teste", NetworkId = new byte[16], Leases = leases,
            Candidates = () => [transport.LocalEndPoint],
            KeepaliveInterval = keepalive ?? TimeSpan.FromSeconds(15), PingInterval = TimeSpan.FromMilliseconds(200), PeerTimeout = timeout ?? TimeSpan.FromSeconds(45),
            Time = time ?? TimeProvider.System,
        });
        Host.Start();
    }

    public Invite NewInvite(int maxUses = 5, bool approval = false, TimeSpan? lifetime = null)
    {
        var created = Host.CreateInvite(lifetime ?? TimeSpan.FromHours(1), maxUses, approval)!.Value;
        // O texto passa pelo mesmo caminho que o usuário usa: link -> token -> convite validado.
        var token = InviteLink.ExtractToken(created.Link)!;
        Assert.Equal(InviteError.None, Invite.TryDecode(token, DateTimeOffset.UtcNow, out var decoded, allowLoopback: true));
        return decoded!;
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}

internal sealed class TestGuest : IAsyncDisposable
{
    public SpaceSigner Signer { get; } = SpaceSigner.Create();
    public SwitchableTransport Transport { get; } = new();
    public MemoryDevice Device { get; } = new();
    public NetworkGuest Guest { get; }

    public TestGuest(string name = "PC do convidado", IReadOnlyList<Ipv4Prefix>? localNetworks = null, TimeSpan? timeout = null, TimeSpan? keepalive = null)
    {
        var device = Device;
        Guest = new NetworkGuest(new GuestOptions
        {
            Signer = Signer, Transport = Transport, CreateDevice = _ => device, DeviceName = name,
            LocalNetworks = () => localNetworks ?? [], PeerTimeout = timeout ?? TimeSpan.FromSeconds(45), PingInterval = TimeSpan.FromMilliseconds(200),
            KeepaliveInterval = keepalive ?? TimeSpan.FromSeconds(15), HandshakeTimeout = TimeSpan.FromSeconds(2), EndpointStagger = TimeSpan.FromMilliseconds(50),
        });
    }

    public Task<JoinOutcome> Join(Invite invite, int seconds = 10) => Guest.ConnectAsync(invite, TimeSpan.FromSeconds(seconds), CancellationToken.None);

    public ValueTask DisposeAsync() => Guest.DisposeAsync();
}

internal static class Wait
{
    public static async Task<bool> Until(Func<bool> condition, int milliseconds = 5000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }
}
