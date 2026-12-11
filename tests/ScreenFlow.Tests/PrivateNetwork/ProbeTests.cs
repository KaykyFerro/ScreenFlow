using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public sealed class ProbeTests
{
    private static ConnectivityReport Report(params Evidence[] evidence)
        => new(evidence, [NextAction.AskIspForPublicIpv4OrIpv6], IPAddress.Parse("203.0.113.77"), false, true);

    [Fact]
    public void ExportMasksThePublicAddressAndNeverClaimsMoreThanWasMeasured()
    {
        var result = new ProbeResult(
            Report(new Evidence(Finding.CgnatSharedSpace, Certainty.High, "WAN em 100.64.0.0/10"), new Evidence(Finding.GlobalIpv6, Certainty.Medium, "IPv6 global, não comprovado")),
            new GuideContext("192.168.0.1", "192.168.0.20", "255.255.255.0", 47900, "2001:db8::1", null, "AA-BB-CC-DD-EE-FF", null), DateTimeOffset.UtcNow);
        var text = ConnectivityProbe.Export(result, "Claro Fibra — ZTE ZXHN F6600P");
        Assert.DoesNotContain("203.0.113.77", text);
        Assert.Contains("[certeza alta] WAN em 100.64.0.0/10", text);
        Assert.Contains("[certeza média] IPv6 global, não comprovado", text);
        Assert.Contains("Alcançável de fora (IPv4): não comprovado", text);
        Assert.Contains("Precisa de ajuda de um terceiro para conectar: sim", text);
        Assert.Contains("Claro Fibra", text);
        // Nada que identifique a rede de casa (MAC, endereço do modem, IPv6) vai no arquivo.
        Assert.DoesNotContain("AA-BB-CC", text);
        Assert.DoesNotContain("192.168.0.1", text);
        Assert.DoesNotContain("2001:db8", text);
    }

    [Fact]
    public async Task TheProbeNeverThrowsAndReturnsTheRealPortAndMeasuredReport()
    {
        // O container de testes pode não ter internet: o resultado muda, mas a sonda não pode lançar e não pode inventar alcance.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await ConnectivityProbe.RunAsync(47901, null, limit.Token, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(500));
        Assert.Equal(47901, result.Context.UdpPort);
        Assert.NotNull(result.Report);
        if (result.Report.Has(Finding.StunUnavailable)) Assert.False(result.Report.HostLikelyReachableFromInternet);
    }

    [Fact]
    public void ContextOmitsWhatItCannotDetectInsteadOfInventingIt()
    {
        var context = ConnectivityProbe.ContextFor(47902, null, null);
        Assert.Equal(47902, context.UdpPort);
        Assert.Null(context.GlobalIpv6);
        Assert.Null(context.Firmware);
        // O guia mostra "não detectado" para o que faltar (nunca um valor inventado).
        var step = RouterGuides.Render(RouterGuides.BuiltIn[1].Steps.First(s => s.Id == "reserva"), context with { Gateway = null, LocalIpv4 = null, SubnetMask = null, Mac = null });
        Assert.All(step.Values, v => Assert.False(v.Copyable));
        Assert.Contains(step.Values, v => v.Value == RouterGuides.NotDetected);
    }
}
