using System.Net;
using System.Net.Sockets;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>(1.7.0) A porta da sala entrega os pacotes de servidor público a quem escuta, e só eles (nunca à sala da rede).</summary>
public class PublicServerHubTests
{
    [Fact]
    public async Task HubRoutesPublicServerPacketsToTheListener()
    {
        var port = FreePort();
        using var hub = new RoomHub(port);
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.PublicPacket += (packet, _) => received.TrySetResult(packet);
        hub.Start();
        Assert.True(hub.IsRunning, hub.Error);

        using var signer = SpaceSigner.Create();
        var secret = new byte[32];
        new Random(7).NextBytes(secret);
        var ad = PublicServerPackets.Ad(Guid.NewGuid(), signer, RoomKeys.Tag(secret), "Os Brabos", 3, DateTimeOffset.UtcNow);
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(ad, new IPEndPoint(IPAddress.Loopback, port));

        var arrived = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(PublicServerPackets.TryReadAd(arrived, DateTimeOffset.UtcNow, out var read));
        Assert.Equal("Os Brabos", read.Name);
    }

    private static int FreePort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }
}
