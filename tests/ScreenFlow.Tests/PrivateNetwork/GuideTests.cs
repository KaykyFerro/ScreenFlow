using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public class GuideTests
{
    private static readonly GuideContext Known = new("192.168.1.1", "192.168.1.50", "255.255.255.0", 47820, "2804:14d:1:2::5", @"C:\Users\Ana\AppData\Local\Programs\ScreenFlow\ScreenFlow.exe", "AA:BB:CC:DD:EE:FF", null);

    private static ConnectivityReport Report(string? observed, string? wan, UpnpState upnp, string[]? v6 = null)
        => Connectivity.Analyze(new ConnectivityInputs([IPAddress.Parse("192.168.1.50")], (v6 ?? []).Select(IPAddress.Parse).ToList(),
            observed is null ? null : IPEndPoint.Parse(observed + ":5000"), NatMapping.EndpointIndependent,
            new UpnpStatus(upnp, wan is null ? null : IPAddress.Parse(wan), upnp == UpnpState.Mapped ? 47820 : 0, null), true));

    private static IReadOnlyList<string> Ids(string guide, ConnectivityReport report, GuideContext? context = null)
        => RouterGuides.StepsFor(RouterGuides.Find(guide)!, report, context ?? Known).Select(s => s.Id).ToList();

    [Fact]
    public void Cgnat_shows_the_isp_step_and_never_port_forwarding()
    {
        var ids = Ids(RouterGuides.ClaroZteId, Report("203.0.113.77", "100.72.4.9", UpnpState.Mapped));
        Assert.Contains("cgnat", ids);
        foreach (var forbidden in new[] { "encaminhar", "upnp", "reserva" }) Assert.DoesNotContain(forbidden, ids);
        Assert.Equal("testar", ids[^1]);
        Assert.Equal("diagnostico", ids[0]);
    }

    [Fact]
    public void Public_ipv4_without_mapping_walks_through_upnp_reservation_forwarding_and_firewall()
    {
        var ids = Ids(RouterGuides.ClaroZteId, Report("203.0.113.77", "203.0.113.77", UpnpState.Failed));
        Assert.Equal(["diagnostico", "upnp", "reserva", "encaminhar", "firewall", "testar"], ids);
    }

    [Fact]
    public void Unknown_wan_asks_the_user_to_check_the_modem_before_anything_else()
    {
        var ids = Ids(RouterGuides.GenericId, Report("203.0.113.77", null, UpnpState.NotFound));
        Assert.Equal("wan", ids[1]);
        Assert.DoesNotContain("cgnat", ids);
    }

    [Fact]
    public void Ipv6_guidance_never_mentions_ipv4_port_forwarding_as_the_fix()
    {
        var steps = RouterGuides.StepsFor(RouterGuides.Find(RouterGuides.GenericId)!, Report("203.0.113.77", null, UpnpState.NotFound, ["2804:14d:1:2::5"]), Known);
        var ipv6 = steps.Single(s => s.Id == "ipv6");
        Assert.Contains("2804:14d:1:2::5", ipv6.Body);
        Assert.Contains("47820", ipv6.Body);
        Assert.Contains("Não desative", ipv6.Advanced);
    }

    [Fact]
    public void Real_values_replace_every_placeholder_and_unknown_ones_are_marked_not_invented()
    {
        var report = Report("203.0.113.77", "203.0.113.77", UpnpState.Failed);
        foreach (var step in RouterGuides.StepsFor(RouterGuides.Find(RouterGuides.ClaroZteId)!, report, Known))
        {
            Assert.DoesNotContain("{", step.Body);
            Assert.DoesNotContain("{", step.Advanced ?? "");
            Assert.All(step.Values, v => Assert.DoesNotContain("{", v.Value));
        }
        var forward = RouterGuides.StepsFor(RouterGuides.Find(RouterGuides.ClaroZteId)!, report, Known).Single(s => s.Id == "encaminhar");
        Assert.Contains(forward.Values, v => v is { Label: "IP interno", Value: "192.168.1.50" });
        Assert.Contains(forward.Values, v => v is { Label: "Porta externa", Value: "47820" });

        var unknown = RouterGuides.StepsFor(RouterGuides.Find(RouterGuides.ClaroZteId)!, report, new GuideContext(null, null, null, 47820, null, null, null, null)).Single(s => s.Id == "reserva");
        Assert.All(unknown.Values, v => { Assert.Equal(RouterGuides.NotDetected, v.Value); Assert.False(v.Copyable); });
    }

    [Fact]
    public void Guides_never_recommend_dmz_remote_admin_or_disabling_the_firewall()
    {
        foreach (var guide in RouterGuides.BuiltIn)
            foreach (var step in guide.Steps)
            {
                var text = $"{step.Body} {step.Advanced}";
                foreach (var sentence in text.Split('.', '\n'))
                {
                    if (!sentence.Contains("DMZ", StringComparison.OrdinalIgnoreCase) && !sentence.Contains("administração remota", StringComparison.OrdinalIgnoreCase)
                        && !sentence.Contains("desligue o firewall", StringComparison.OrdinalIgnoreCase)) continue;
                    Assert.True(sentence.Contains("Não", StringComparison.Ordinal) || sentence.Contains("não", StringComparison.Ordinal) || sentence.Contains("expõe", StringComparison.Ordinal), sentence);
                }
            }
    }

    [Fact]
    public void Zte_profile_is_flagged_as_firmware_dependent_and_does_not_assume_credentials()
    {
        var zte = RouterGuides.Find(RouterGuides.ClaroZteId)!;
        Assert.Equal("ZTE ZXHN F6600P", zte.Model);
        Assert.Contains("firmware", zte.Notice);
        Assert.Contains("ilustrações genéricas", zte.Notice);
        Assert.Contains("nunca pede a senha", zte.Notice);
        Assert.DoesNotContain(zte.Steps, s => s.Body.Contains("admin/admin", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Firewall_command_is_scoped_and_refuses_injection()
    {
        var command = RouterGuides.FirewallRuleCommand(@"C:\Program Files\ScreenFlow\ScreenFlow.exe", 47820);
        Assert.Contains("protocol=UDP", command);
        Assert.Contains("localport=47820", command);
        Assert.Contains("program=\"C:\\Program Files\\ScreenFlow\\ScreenFlow.exe\"", command);
        Assert.DoesNotContain("any", command, StringComparison.OrdinalIgnoreCase);
        var injected = RouterGuides.FirewallRuleCommand("C:\\x.exe\" & calc & \"", 47820);
        Assert.DoesNotContain("calc", injected);
        Assert.Equal(RouterGuides.NotDetected, RouterGuides.FirewallRuleCommand(null, 80));
        Assert.Equal(RouterGuides.NotDetected, RouterGuides.FirewallRuleCommand(null, 70000));
    }

    [Fact]
    public void Guides_round_trip_through_json_so_texts_can_be_updated_without_recompiling()
    {
        var json = RouterGuides.ToJson(RouterGuides.BuiltIn);
        var parsed = RouterGuides.Parse(json);
        Assert.Equal(RouterGuides.BuiltIn.Count, parsed.Count);
        Assert.Equal(RouterGuides.BuiltIn[1].Steps.Count, parsed[1].Steps.Count);
        Assert.Equal(RouterGuides.BuiltIn[1].Steps[3].When, parsed[1].Steps[3].When);
        Assert.Empty(RouterGuides.Parse("não é json"));
        Assert.Empty(RouterGuides.Parse("[{\"id\":\"x\",\"steps\":[]}]"));
        Assert.Empty(RouterGuides.Parse(new string('x', 600_000)));
    }
}
