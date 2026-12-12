using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using Xunit;
using static ScreenFlow.Tests.PrivateNetwork.Ice.IceAgentNatTests;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

/// <summary>A ferramenta de medição sobre o caminho do ICE, na rede simulada (não é medição de rede real).</summary>
public sealed class PathBenchTests
{
    private static async Task<(Peer A, Peer B)> Pair(World world, SimMapping mapping)
    {
        var natA = world.Nat("203.0.113.10", mapping, SimFiltering.PortRestricted);
        var natB = world.Nat("203.0.113.20", mapping, SimFiltering.PortRestricted);
        var a = await Peer.Create(world, Host(natA, "192.168.1.10"), IceRole.Controlling);
        var b = await Peer.Create(world, Host(natB, "192.168.0.20"), IceRole.Controlled);
        var (pa, pb) = await Connect(a, b);
        Assert.NotNull(pa);
        Assert.NotNull(pb);
        a.Route(pa!);
        b.Route(pb!);
        return (a, b);
    }

    [Fact]
    public async Task Direct_path_is_measured_with_latency_and_no_loss()
    {
        var world = new World();
        world.Internet.Latency = TimeSpan.FromMilliseconds(10);
        var (a, b) = await Pair(world, SimMapping.EndpointIndependent);
        using (a) using (b)
        {
            using var stop = new CancellationTokenSource();
            var echo = PathBench.EchoAsync(b.Mux, stop.Token);
            var result = await PathBench.RunAsync(a.Mux, a.Selected!.Remote.Endpoint, 30, TimeSpan.FromMilliseconds(5), 64 * 1024, CancellationToken.None);
            stop.Cancel();
            await echo;
            Assert.Equal(PathKind.Ipv4Direct, result.Path);
            Assert.Equal(30, result.Received);
            Assert.Equal(0, result.LossPercent);
            Assert.True(result.RttMinMs >= 15, $"RTT {result.RttMinMs}"); // dois trechos de 10 ms, com folga para o agendador
            Assert.NotNull(result.ThroughputMbps);
            Assert.Contains("IPv4 direto", result.Describe());
        }
    }

    [Fact]
    public async Task Relay_path_is_reported_as_relay()
    {
        var world = new World().WithTurn();
        var (a, b) = await Pair(world, SimMapping.EndpointDependent);
        using (a) using (b)
        {
            using var stop = new CancellationTokenSource();
            var echo = PathBench.EchoAsync(b.Mux, stop.Token);
            var result = await PathBench.RunAsync(a.Mux, a.Selected!.Remote.Endpoint, 20, TimeSpan.FromMilliseconds(5), 0, CancellationToken.None);
            stop.Cancel();
            await echo;
            Assert.True(NetworkTexts.IsRelay(result.Path), result.Path.ToString());
            Assert.Equal(20, result.Received);
            Assert.Contains("não é direto", result.Describe());
        }
    }

    [Fact]
    public async Task Echo_ignores_peers_that_ice_did_not_negotiate()
    {
        var world = new World();
        var (a, b) = await Pair(world, SimMapping.EndpointIndependent);
        using (a) using (b)
        {
            using var stop = new CancellationTokenSource();
            var echo = PathBench.EchoAsync(b.Mux, stop.Token);
            // Um estranho na internet que sabe o endereço externo de B: B não responde a ele.
            using var stranger = new IceTransport(new SimSocket(5000, (world.Internet, IPAddress.Parse("198.51.100.77"))));
            var bFromOutside = a.Selected!.Remote.Endpoint;
            var result = await PathBench.RunAsync(stranger, bFromOutside, 5, TimeSpan.FromMilliseconds(5), 0, CancellationToken.None);
            stop.Cancel();
            await echo;
            Assert.Equal(0, result.Received);
        }
    }

    [Fact]
    public void Summary_computes_percentiles_jitter_and_loss()
    {
        var result = PathBench.Summarize(PathKind.Ipv6Direct, [10, 12, null, 11, 30], null, 0);
        Assert.Equal(4, result.Received);
        Assert.Equal(20, result.LossPercent);
        Assert.Equal(10, result.RttMinMs);
        Assert.Equal(11, result.RttP50Ms);
        Assert.Equal(30, result.RttP95Ms);
        Assert.Equal((2 + 1 + 19) / 3.0, result.JitterMs!.Value, 6);
    }
}
