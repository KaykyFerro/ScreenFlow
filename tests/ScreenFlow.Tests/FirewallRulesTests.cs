using System.Text.RegularExpressions;
using ScreenFlow.Core;
using ScreenFlow.Core.Network;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(Segurança) Regras do firewall: uma porta por regra, só para o exe, sem a regra geral e as do servidor só no servidor.</summary>
public sealed class FirewallRulesTests
{
    private const string Exe = @"C:\Users\Ana Bia\AppData\Local\Programs\ScreenFlow\ScreenFlow.exe";

    private static string[] Adds(string script) => Regex.Matches(script, "netsh advfirewall firewall add rule [^&]*").Select(m => m.Value).ToArray();

    [Fact]
    public void EveryRuleHasAPortAProtocolAndTheProgram()
    {
        var script = FirewallRules.Script(FirewallRules.DefaultApp, FirewallRules.DefaultServer, Exe);
        var adds = Adds(script);
        Assert.Equal(7, adds.Length);
        foreach (var add in adds)
        {
            Assert.Matches(@"protocol=(TCP|UDP) localport=\d+ ", add);
            Assert.Contains($"program=\"{Exe}\"", add);
            Assert.Contains("dir=in action=allow", add);
        }
        Assert.DoesNotContain(adds, a => a.Contains(FirewallRules.LegacyApplicationRule));
    }

    [Fact]
    public void TheOldAnyPortRuleIsDeletedAndNeverCreated()
    {
        var script = FirewallRules.Script(FirewallRules.DefaultApp, null, Exe);
        Assert.Contains($"delete rule name=\"{FirewallRules.LegacyApplicationRule}\"", script);
        Assert.DoesNotContain(Adds(script), a => a.Contains("(aplicativo)"));
    }

    [Fact]
    public void ServerPortsOnlyWhenThisPcIsTheServer()
    {
        var plain = FirewallRules.Script(FirewallRules.DefaultApp, null, Exe);
        Assert.DoesNotContain(Adds(plain), a => a.Contains("localport=4781"));
        // Sem servidor, as regras do servidor saem.
        foreach (var rule in FirewallRules.DefaultServer) Assert.Contains($"delete rule name=\"{rule.Name}\"", plain);

        var server = FirewallRules.Script(FirewallRules.DefaultApp, FirewallRules.DefaultServer, Exe);
        var adds = Adds(server);
        Assert.Contains(adds, a => a.Contains($"protocol=TCP localport={AppInfo.DefaultServerControlPort} "));
        Assert.Contains(adds, a => a.Contains($"protocol=UDP localport={AppInfo.DefaultServerMediaPort} "));
        Assert.Contains(adds, a => a.Contains($"protocol=UDP localport={AppInfo.DefaultServerRoomPort} "));
    }

    [Fact]
    public void ChangedPortsReplaceTheDefaultRulesWithoutDuplicates()
    {
        var app = FirewallRules.App(50000, 50001, 50002, 50003);
        var script = FirewallRules.Script(app, null, Exe);
        // As regras das portas de sempre saem; cada regra nova é apagada antes de ser criada (sem duplicar).
        foreach (var old in FirewallRules.DefaultApp) Assert.Contains($"delete rule name=\"{old.Name}\"", script);
        foreach (var rule in app)
        {
            var delete = script.IndexOf($"delete rule name=\"{rule.Name}\"", StringComparison.Ordinal);
            var add = script.IndexOf($"add rule name=\"{rule.Name}\"", StringComparison.Ordinal);
            Assert.True(delete >= 0 && add > delete);
            Assert.Single(Adds(script), a => a.Contains($"name=\"{rule.Name}\""));
        }
        Assert.EndsWith("exit /b 0", script);
    }

    [Fact]
    public void OnlyScreenFlowRulesAreTouched()
    {
        var script = FirewallRules.Script(FirewallRules.DefaultApp, FirewallRules.DefaultServer, Exe);
        foreach (Match name in Regex.Matches(script, "name=\"([^\"]*)\""))
            Assert.StartsWith(FirewallRules.Prefix + " ", name.Groups[1].Value);
        Assert.DoesNotContain("name=all", script);
    }

    [Fact]
    public void BadInputIsRefused()
    {
        Assert.Throws<ArgumentException>(() => FirewallRules.Script(FirewallRules.App(0, 1, 2, 3), null, Exe));
        Assert.Throws<ArgumentException>(() => FirewallRules.Script(FirewallRules.DefaultApp, null, "C:\\a\" & calc & \".exe"));
        Assert.Throws<ArgumentException>(() => FirewallRules.Script([new FirewallRule("Outro programa", "TCP", 80)], null, Exe));
    }

    [Fact]
    public void InstallerUsesTheSameNamesAndNoAnyPortRule()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ScreenFlow.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var installer = File.ReadAllText(Path.Combine(directory!.FullName, "installer", "ScreenFlow.iss"));
        Assert.Contains("ReplaceRule(RuleServer, 'protocol=TCP localport={#ServerControlPort}", installer);
        Assert.Contains($"#define ServerControlPort \"{AppInfo.DefaultServerControlPort}\"", installer);
        Assert.Contains($"#define ServerMediaPort \"{AppInfo.DefaultServerMediaPort}\"", installer);
        Assert.Contains($"#define ServerRoomPort \"{AppInfo.DefaultServerRoomPort}\"", installer);
        Assert.Contains("RuleServer = 'ScreenFlow servidor (TCP {#ServerControlPort})'", installer);
        Assert.Contains("RuleServerMedia = 'ScreenFlow servidor mídia (UDP {#ServerMediaPort})'", installer);
        Assert.Contains("RuleServerRoom = 'ScreenFlow servidor sala (UDP {#ServerRoomPort})'", installer);
        Assert.Contains($"LegacyRuleApp = '{FirewallRules.LegacyApplicationRule}'", installer);
        Assert.Contains("DeleteRule(LegacyRuleApp)", installer);
        // Nenhuma regra só pelo programa (sem porta), como a antiga.
        Assert.DoesNotMatch(@"ReplaceRule\([A-Za-z]+, 'program=", installer);
        Assert.Equal(FirewallRules.Server(47810, 47811, 47812).Select(r => r.Name),
            FirewallRules.DefaultServer.Select(r => r.Name));
    }
}
