using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ScreenFlow.Core;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Server;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(Segurança) O que vale antes de autenticar: limite de handshakes, teto das mensagens, prazo e quem erra a senha.</summary>
public sealed class ConnectionSecurityTests
{
    private static readonly IPAddress A = IPAddress.Parse("26.1.1.1"), B = IPAddress.Parse("26.2.2.2");

    [Fact]
    public void GateLimitsPerAddressAndInTotal()
    {
        var gate = new ConnectionGate(maxTotal: 5, maxPerAddress: 3);
        var fromA = Enumerable.Range(0, 3).Select(_ => gate.TryEnter(A)).ToList();
        Assert.All(fromA, Assert.NotNull);
        Assert.Null(gate.TryEnter(A));
        // O mesmo IP escrito como IPv6 mapeado conta como o mesmo.
        Assert.Null(gate.TryEnter(A.MapToIPv6()));
        Assert.Equal(3, gate.ActiveFrom(A));
        var b1 = gate.TryEnter(B);
        var b2 = gate.TryEnter(B);
        Assert.NotNull(b1);
        Assert.NotNull(b2);
        // Cheio no total, mesmo para outro IP.
        Assert.Null(gate.TryEnter(IPAddress.Parse("26.3.3.3")));
        Assert.Equal(5, gate.Active);

        fromA[0]!.Dispose();
        fromA[0]!.Dispose(); // devolver duas vezes não libera duas vagas
        Assert.Equal(4, gate.Active);
        Assert.NotNull(gate.TryEnter(A));
        Assert.Null(gate.TryEnter(A));
        foreach (var lease in fromA.Skip(1)) lease!.Dispose();
        b1!.Dispose();
        b2!.Dispose();
        Assert.Equal(1, gate.Active);
        Assert.Equal(0, gate.ActiveFrom(B));
    }

    [Fact]
    public void GateDefaultsAreTheDocumentedOnes()
    {
        var gate = new ConnectionGate();
        Assert.Equal(32, gate.MaxTotal);
        Assert.Equal(4, gate.MaxPerAddress);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionGate(0, 1));
    }

    [Fact]
    public void FailureThrottleBlocksAfterFiveAndForgetsAfterTheWindow()
    {
        var throttle = new FailureThrottle();
        var t0 = DateTimeOffset.UnixEpoch;
        for (var i = 0; i < 4; i++) throttle.RegisterFailure("26.1.1.1", t0.AddSeconds(i));
        Assert.False(throttle.IsThrottled("26.1.1.1", t0.AddSeconds(5)));
        throttle.RegisterFailure("26.1.1.1", t0.AddSeconds(5));
        Assert.True(throttle.IsThrottled("26.1.1.1", t0.AddSeconds(6)));
        Assert.False(throttle.IsThrottled("26.2.2.2", t0.AddSeconds(6)));
        Assert.False(throttle.IsThrottled("26.1.1.1", t0.AddMinutes(1)));
        throttle.Reset("26.1.1.1");
        Assert.Equal(0, throttle.Count);
    }

    [Fact]
    public void FailureThrottleHasACeiling()
    {
        var throttle = new FailureThrottle(capacity: 100);
        var t0 = DateTimeOffset.UnixEpoch;
        // Alguém bloqueado agora não sai para dar lugar aos outros.
        for (var i = 0; i < 5; i++) throttle.RegisterFailure("bloqueado", t0);
        for (var i = 0; i < 1000; i++) throttle.RegisterFailure($"10.0.{i / 250}.{i % 250}", t0.AddMilliseconds(i));
        Assert.True(throttle.Count <= 100);
        Assert.True(throttle.IsThrottled("bloqueado", t0.AddSeconds(2)));
        // Os vencidos saem primeiro.
        throttle.RegisterFailure("novo", t0.AddMinutes(5));
        Assert.True(throttle.Count <= 100);
    }

    private static MemoryStream Frame(int declaredLength, int bodyBytes = 0)
    {
        var data = new byte[4 + bodyBytes];
        BinaryPrimitives.WriteInt32BigEndian(data, declaredLength);
        return new MemoryStream(data);
    }

    [Fact]
    public async Task ReadAsyncRefusesAFrameAboveTheCeilingBeforeReadingTheBody()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(Frame(ControlFraming.HandshakeMaximumMessageBytes + 1), ControlFraming.HandshakeMaximumMessageBytes, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(Frame(ControlFraming.MaximumMessageBytes + 1), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(Frame(0), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(Frame(-5), CancellationToken.None));
        // Depois de autenticar continua valendo o teto de 256 KB: um corpo de 100 KB que não chega inteiro é fim de conexão, não tamanho inválido.
        await Assert.ThrowsAsync<EndOfStreamException>(() => ControlFraming.ReadAsync(Frame(100 * 1024, 10), CancellationToken.None));
    }

    [Fact]
    public async Task ReadAsyncStillReadsNormalAndLargeMessages()
    {
        var hello = new HelloMessage(AppInfo.ProtocolVersion, "1.8.0", "PC", [VideoCodec.H264], 1920, 1080, 60, 5000, "chave", ["a", "b"]);
        var small = await ControlFraming.ReadAsync(new MemoryStream(ControlFraming.Serialize(hello)), ControlFraming.HandshakeMaximumMessageBytes, CancellationToken.None);
        Assert.Equal("PC", Assert.IsType<HelloMessage>(small).ViewerName);
        // Uma mensagem grande (depois de autenticar) chega aos pedaços e é lida inteira.
        var apps = new AudioAppsMessage([.. Enumerable.Range(0, 40).Select(i => new RemoteAudioApp($"app{i}", new string('x', 1000), false, false))]);
        var frame = ControlFraming.Serialize(apps);
        Assert.True(frame.Length > ControlFraming.HandshakeMaximumMessageBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => ControlFraming.ReadAsync(new MemoryStream(frame), ControlFraming.HandshakeMaximumMessageBytes, CancellationToken.None));
        var big = await ControlFraming.ReadAsync(new TrickleStream(frame), CancellationToken.None);
        Assert.Equal(40, Assert.IsType<AudioAppsMessage>(big).Apps.Length);
    }

    /// <summary>Entrega no máximo 1000 bytes por leitura, como uma rede lenta.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1000)], cancellationToken);
    }

    private static StreamRelay NewRelay(TimeSpan handshakeTimeout) => new(new ServerOptions
    {
        Name = "Servidor de teste",
        BindAddress = IPAddress.Loopback,
        ControlPort = 0,
        MediaPort = 0,
        Password = "segredo",
    }) { HandshakeTimeout = handshakeTimeout };

    /// <summary>Espera o outro lado fechar a conexão (a leitura devolve 0 ou dá erro). Devolve quanto tempo levou.</summary>
    private static async Task<TimeSpan> WaitClosedAsync(TcpClient client, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(limit);
        var buffer = new byte[256];
        try
        {
            while (await client.GetStream().ReadAsync(buffer, timeout.Token) > 0) { }
        }
        catch (IOException) { }
        return watch.Elapsed;
    }

    [Fact]
    public async Task IdleConnectionsAreDroppedByTheHandshakeTimeout()
    {
        await using var relay = NewRelay(TimeSpan.FromMilliseconds(400));
        relay.Start();
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, relay.ControlPort);
        // Sem mandar nada: o servidor derruba sozinho, bem antes do limite do teste.
        var took = await WaitClosedAsync(idle, TimeSpan.FromSeconds(10));
        Assert.True(took < TimeSpan.FromSeconds(8), $"Levou {took}.");
        await WaitUntilAsync(() => relay.PendingHandshakes == 0);
    }

    [Fact]
    public async Task TooManyHandshakesFromOneAddressAreClosedRightAway()
    {
        await using var relay = NewRelay(TimeSpan.FromSeconds(30));
        relay.Start();
        var idle = new List<TcpClient>();
        try
        {
            for (var i = 0; i < ConnectionGate.DefaultMaxPerAddress; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, relay.ControlPort);
                idle.Add(client);
            }
            await WaitUntilAsync(() => relay.PendingHandshakes == ConnectionGate.DefaultMaxPerAddress);
            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, relay.ControlPort);
            // A quinta conexão do mesmo IP fecha na hora (o prazo do handshake é de 30 s).
            var took = await WaitClosedAsync(extra, TimeSpan.FromSeconds(10));
            Assert.True(took < TimeSpan.FromSeconds(8), $"Levou {took}.");
            Assert.Equal(ConnectionGate.DefaultMaxPerAddress, relay.PendingHandshakes);
        }
        finally
        {
            foreach (var client in idle) client.Dispose();
        }
        await WaitUntilAsync(() => relay.PendingHandshakes == 0);
    }

    [Fact]
    public async Task AnOversizedHelloIsRefusedWithoutWaitingForTheBody()
    {
        await using var relay = NewRelay(TimeSpan.FromSeconds(30));
        relay.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, relay.ControlPort);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, 200 * 1024);
        await client.GetStream().WriteAsync(header);
        var took = await WaitClosedAsync(client, TimeSpan.FromSeconds(10));
        Assert.True(took < TimeSpan.FromSeconds(8), $"Levou {took}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail("A condição não aconteceu a tempo.");
            await Task.Delay(20);
        }
    }
}
