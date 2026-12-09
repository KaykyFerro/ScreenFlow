using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Network;

namespace ScreenFlow.Infrastructure.Network;

/// <summary>
/// Cria as regras de entrada do Firewall do Windows para as portas do ScreenFlow.
/// O instalador já cria as mesmas regras (mesmos nomes, <see cref="FirewallRules"/>); aqui é só para quem recusou na
/// instalação, mudou as portas ou ligou o servidor embutido. Pede elevação (UAC) uma vez; o usuário pode recusar.
/// </summary>
/// <remarks>
/// (Segurança) Cada regra libera uma porta e só para o ScreenFlow.exe. A regra geral antiga ("ScreenFlow (aplicativo)",
/// qualquer porta) é apagada sempre que as regras são recriadas, e as do servidor só existem no PC que é o servidor.
/// </remarks>
public static class FirewallManager
{
    public static IReadOnlyList<FirewallRule> Rules(int mediaPort, int controlPort, int discoveryPort, int filePort)
        => FirewallRules.App(mediaPort, controlPort, discoveryPort, filePort);

    /// <summary>As regras do app existem (e, com <paramref name="server"/>, as do servidor embutido também).</summary>
    public static bool RulesExist(int mediaPort, int controlPort, int discoveryPort, int filePort, bool server = false)
    {
        try
        {
            IReadOnlyList<FirewallRule> rules = server ? [.. Rules(mediaPort, controlPort, discoveryPort, filePort), .. FirewallRules.DefaultServer] : Rules(mediaPort, controlPort, discoveryPort, filePort);
            return rules.All(rule => RuleExists(rule.Name));
        }
        catch (Exception exception)
        {
            Log.Warn($"Não foi possível consultar o firewall: {exception.Message}");
            return false;
        }
    }

    /// <summary>As regras do servidor embutido (portas de sempre) existem.</summary>
    public static bool ServerRulesExist()
    {
        try { return FirewallRules.DefaultServer.All(rule => RuleExists(rule.Name)); }
        catch (Exception exception)
        {
            Log.Warn($"Não foi possível consultar o firewall: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// (Segurança) A regra geral das versões antigas ainda está lá: ela libera a entrada em qualquer porta para o ScreenFlow.
    /// Recriar as regras (<see cref="CreateRules"/>) a apaga.
    /// </summary>
    public static bool LegacyRuleExists()
    {
        try { return RuleExists(FirewallRules.LegacyApplicationRule); }
        catch (Exception exception)
        {
            Log.Warn($"Não foi possível consultar o firewall: {exception.Message}");
            return false;
        }
    }

    private static bool RuleExists(string name)
    {
        var info = new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{name}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var process = Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit(5000);
        return process.ExitCode == 0;
    }

    /// <summary>
    /// Cria (ou recria) as regras com elevação e apaga a regra geral antiga. Com <paramref name="server"/>, cria também as do
    /// servidor embutido; sem, apaga as dele. Retorna false se o usuário recusar o UAC.
    /// </summary>
    public static bool CreateRules(int mediaPort, int controlPort, int discoveryPort, int filePort, bool server = false)
    {
        var program = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, AppInfo.Name + ".exe");
        try
        {
            var script = FirewallRules.Script(Rules(mediaPort, controlPort, discoveryPort, filePort), server ? FirewallRules.DefaultServer : null, program);
            var info = new ProcessStartInfo("cmd.exe", "/c " + script)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(info);
            if (process is null) return false;
            process.WaitForExit(30_000);
            var ok = RulesExist(mediaPort, controlPort, discoveryPort, filePort, server) && !LegacyRuleExists();
            Log.Info(ok ? $"Regras do firewall criadas{(server ? " (com as do servidor)" : string.Empty)}." : "Regras do firewall não foram confirmadas.");
            return ok;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            Log.Warn("Usuário recusou a elevação para criar regras do firewall.");
            return false;
        }
        catch (Exception exception)
        {
            Log.Error("Falha ao criar regras do firewall", exception);
            return false;
        }
    }
}
