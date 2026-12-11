using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Platform.PrivateNetwork;

/// <summary>Onde o serviço mora. O executável fica em Arquivos de Programas (só administrador grava): como o serviço roda como SYSTEM, ele nunca pode rodar de uma pasta que um usuário comum consegue alterar.</summary>
public static class ServicePaths
{
    public const string ExeName = "ScreenFlow.NetworkService.exe";
    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ScreenFlow Network");
    public static string ExePath => Path.Combine(InstallDirectory, ExeName);
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ScreenFlow", "Network");
    public static string ConfigPath => Path.Combine(DataDirectory, "service.json");
    public const string FirewallRule = "ScreenFlow Network (serviço)";
}

/// <summary>O que a instalação (feita por um administrador) grava para o serviço: quem pode comandá-lo.</summary>
public sealed record ServiceConfig(int Version, List<string> AllowedSids, DateTimeOffset InstalledAt)
{
    public static ServiceConfig? Load()
    {
        try
        {
            var config = JsonSerializer.Deserialize<ServiceConfig>(File.ReadAllText(ServicePaths.ConfigPath));
            return config is { AllowedSids.Count: > 0 } ? config : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

public enum InstalledState { NotInstalled, Stopped, Starting, Running, Stopping, Unknown }

public sealed record SetupResult(bool Ok, string Message);

/// <summary>Instala e remove o serviço da rede privada. Só roda elevado (administrador): é o único ponto que muda algo fora da conta do usuário.</summary>
public static class ServiceSetup
{
    /// <summary>Contas de pessoa aceitas na lista: de domínio/local (S-1-5-21-…) ou da Microsoft/Entra (S-1-12-1-…). Grupos amplos (Todos, Usuários) ficam de fora.</summary>
    public static bool IsPersonalSid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid) || !(sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))) return false;
        try { _ = new SecurityIdentifier(sid); return true; }
        catch (ArgumentException) { return false; }
    }

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static InstalledState Query()
    {
        try
        {
            using var controller = new ServiceController(ControlPipe.ServiceName);
            return controller.Status switch
            {
                ServiceControllerStatus.Running => InstalledState.Running,
                ServiceControllerStatus.Stopped => InstalledState.Stopped,
                ServiceControllerStatus.StartPending => InstalledState.Starting,
                ServiceControllerStatus.StopPending => InstalledState.Stopping,
                _ => InstalledState.Unknown,
            };
        }
        catch (InvalidOperationException) { return InstalledState.NotInstalled; } // "serviço não existe"
    }

    public static SetupResult Install(string payloadDirectory, string userSid, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) return new SetupResult(false, "Só no Windows.");
        if (!IsElevated()) return new SetupResult(false, "A instalação do serviço precisa de administrador.");
        if (!IsPersonalSid(userSid)) return new SetupResult(false, "Conta do usuário inválida.");
        var source = Path.GetFullPath(payloadDirectory);
        if (!File.Exists(Path.Combine(source, ServicePaths.ExeName))) return new SetupResult(false, "Os arquivos do serviço não estão junto do aplicativo.");
        // A DLL do Wintun é conferida (hash fixado + assinatura) ANTES de ir para uma pasta onde um serviço SYSTEM vai carregá-la.
        var wintunPath = Path.Combine(source, "wintun", "wintun.dll");
        var refusal = WintunNative.Inspect(wintunPath);
        if (refusal is not null) return new SetupResult(false, $"{refusal} (procurada em {wintunPath})");

        try
        {
            if (Query() != InstalledState.NotInstalled) Remove(keepData: true, log);

            log($"Copiando o serviço para {ServicePaths.InstallDirectory}");
            if (Directory.Exists(ServicePaths.InstallDirectory)) Directory.Delete(ServicePaths.InstallDirectory, recursive: true);
            CopyDirectory(source, ServicePaths.InstallDirectory);

            Directory.CreateDirectory(ServicePaths.DataDirectory);
            LockDownDataDirectory(ServicePaths.DataDirectory);
            var config = new ServiceConfig(1, [userSid], DateTimeOffset.UtcNow);
            File.WriteAllText(ServicePaths.ConfigPath, JsonSerializer.Serialize(config));

            Run("sc.exe", ["create", ControlPipe.ServiceName, "binPath=", $"\"{ServicePaths.ExePath}\"", "start=", "auto", "DisplayName=", "ScreenFlow Network"], log);
            Run("sc.exe", ["description", ControlPipe.ServiceName, "Rede privada do ScreenFlow: cria o adaptador virtual e mantém os túneis cifrados com os convidados."], log);
            // Se cair, volta sozinho (5 s, 5 s, 30 s); o contador zera depois de 1 dia sem falha.
            Run("sc.exe", ["failure", ControlPipe.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/30000"], log);
            Netsh($"advfirewall firewall delete rule name=\"{ServicePaths.FirewallRule}\"", log, ignoreFailure: true);
            // Regra só para este executável e só UDP (o túnel); o netsh quer o program="…" cru, com as aspas dele.
            Netsh($"advfirewall firewall add rule name=\"{ServicePaths.FirewallRule}\" dir=in action=allow program=\"{ServicePaths.ExePath}\" protocol=UDP profile=any", log);

            using var controller = new ServiceController(ControlPipe.ServiceName);
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            return new SetupResult(true, "Serviço da rede privada instalado e em execução.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Warn($"Instalação do serviço da rede privada falhou: {e.GetType().Name}: {e.Message}");
            try { Remove(keepData: false, _ => { }); } catch (Exception) { }
            return new SetupResult(false, $"Não consegui instalar o serviço: {e.Message}");
        }
    }

    public static SetupResult Uninstall(bool keepData, Action<string> log)
    {
        if (!IsElevated()) return new SetupResult(false, "Remover o serviço precisa de administrador.");
        try
        {
            Remove(keepData, log);
            return new SetupResult(true, "Serviço da rede privada removido.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new SetupResult(false, $"Não consegui remover o serviço por inteiro: {e.Message}");
        }
    }

    private static void Remove(bool keepData, Action<string> log)
    {
        if (Query() != InstalledState.NotInstalled)
        {
            try
            {
                using var controller = new ServiceController(ControlPipe.ServiceName);
                if (controller.Status != ServiceControllerStatus.Stopped)
                {
                    log("Parando o serviço");
                    controller.Stop();
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
            {
                log($"Aviso ao parar o serviço: {e.Message}");
            }
            Run("sc.exe", ["delete", ControlPipe.ServiceName], log, ignoreFailure: true);
        }
        Netsh($"advfirewall firewall delete rule name=\"{ServicePaths.FirewallRule}\"", log, ignoreFailure: true);
        for (var attempt = 0; attempt < 10 && Directory.Exists(ServicePaths.InstallDirectory); attempt++)
        {
            try { Directory.Delete(ServicePaths.InstallDirectory, recursive: true); }
            catch (IOException) { Thread.Sleep(500); }
        }
        if (!keepData && Directory.Exists(ServicePaths.DataDirectory))
        {
            try { Directory.Delete(ServicePaths.DataDirectory, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A pasta de dados do serviço (identidade, convites, configuração) só abre para o SYSTEM e administradores.</summary>
    private static void LockDownDataDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source)) CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    private static void Netsh(string rawArguments, Action<string> log, bool ignoreFailure = false)
        => RunProcess(new ProcessStartInfo("netsh", rawArguments), log, ignoreFailure);

    private static void Run(string file, IEnumerable<string> arguments, Action<string> log, bool ignoreFailure = false)
    {
        var info = new ProcessStartInfo(file);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        RunProcess(info, log, ignoreFailure);
    }

    private static void RunProcess(ProcessStartInfo info, Action<string> log, bool ignoreFailure)
    {
        var file = info.FileName;
        var arguments = info.ArgumentList.Count > 0 ? info.ArgumentList.ToArray() : info.Arguments.Split(' ');
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Não consegui iniciar {file}.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(60_000)) { try { process.Kill(); } catch (InvalidOperationException) { } throw new System.TimeoutException($"{file} não terminou."); }
        if (process.ExitCode != 0 && !ignoreFailure) throw new InvalidOperationException($"{file} {string.Join(' ', arguments.Take(2))} falhou (código {process.ExitCode}): {output.Trim()}");
    }
}
