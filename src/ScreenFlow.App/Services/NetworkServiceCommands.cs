using System.ComponentModel;
using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Platform.PrivateNetwork;

namespace ScreenFlow.App.Services;

/// <summary>
/// O único ponto que muda algo fora da conta do usuário na rede privada: instalar ou remover o serviço do Windows (que roda como
/// SYSTEM). O próprio ScreenFlow.exe, aberto elevado, faz isso (<c>--instalar-rede --usuario SID</c> e <c>--remover-rede</c>); o app
/// normal só pede a elevação (UAC) e espera o resultado. Os argumentos são validados aqui: a conta precisa ser uma conta de pessoa.
/// </summary>
internal static class NetworkServiceCommands
{
    public const string InstallFlag = "--instalar-rede";
    public const string RemoveFlag = "--remover-rede";

    /// <summary>Só do autoteste do CI: fala com o serviço como um app comum (sem administrador) e escreve o resultado num arquivo da pasta temporária.</summary>
    public const string ClientProbeFlag = "--autoteste-cliente-rede";

    /// <summary>Os arquivos do serviço que acompanham o aplicativo (pasta "rede" ao lado do ScreenFlow.exe).</summary>
    public static string PayloadDirectory => Path.Combine(AppContext.BaseDirectory, "rede");

    public static bool IsServiceCommand(IEnumerable<string> args) => args.Any(a => a is InstallFlag or RemoveFlag or ClientProbeFlag);

    /// <summary>Executa o comando de serviço se os argumentos pedirem um. Devolve false se não é um desses comandos.</summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Contains(InstallFlag))
        {
            var sid = ValueAfter(args, "--usuario");
            var result = ServiceSetup.Install(PayloadDirectory, sid ?? "", message => Log.Info($"Rede privada (instalação): {message}"));
            Log.Info($"Rede privada: instalar o serviço -> {(result.Ok ? "OK" : "FALHOU")}: {result.Message}");
            exitCode = result.Ok ? 0 : 1;
            return true;
        }
        if (args.Contains(ClientProbeFlag))
        {
            exitCode = RunClientProbe(ValueAfter(args, ClientProbeFlag));
            return true;
        }
        if (args.Contains(RemoveFlag))
        {
            var result = ServiceSetup.Uninstall(args.Contains("--manter-dados"), message => Log.Info($"Rede privada (remoção): {message}"));
            Log.Info($"Rede privada: remover o serviço -> {(result.Ok ? "OK" : "FALHOU")}: {result.Message}");
            exitCode = result.Ok ? 0 : 1;
            return true;
        }
        return false;
    }

    /// <summary>
    /// O que o app faz toda vez que abre a tela da rede privada, só que de um processo SEM administrador e com o resultado num arquivo:
    /// quem sou eu, o serviço responde ao ping e ao estado? Escreve só na pasta temporária; recusa qualquer outro caminho.
    /// </summary>
    private static int RunClientProbe(string? outputPath)
    {
        string text;
        var code = 1;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            var client = new Core.PrivateNetwork.ControlClient(ControlPipe.Name, ControlPipe.VerifyServer);
            var ping = client.CallAsync(new Core.PrivateNetwork.ControlRequest { Op = Core.PrivateNetwork.ControlOp.Ping }, TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
            var snapshot = ping.Ok
                ? client.CallAsync(new Core.PrivateNetwork.ControlRequest { Op = Core.PrivateNetwork.ControlOp.Snapshot }, TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult()
                : ping;
            code = ping.Ok && snapshot.Ok && snapshot.Snapshot is not null ? 0 : 1;
            text = $"administrador={elevated}, ping={(ping.Ok ? "OK" : "FALHOU")}, estado={(snapshot.Ok ? "OK" : "FALHOU")}{(code == 0 ? "" : $", motivo: {snapshot.Message}")}, verificacao_antiga={ControlPipe.LegacyCheckDiagnostic()}";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            text = $"exceção {e.GetType().Name}: {e.Message}";
        }
        // (o processo termina logo em seguida; o pipe é fechado com ele)
        try
        {
            var temp = Path.GetFullPath(Path.GetTempPath());
            var full = outputPath is null ? null : Path.GetFullPath(outputPath);
            if (full is not null && full.StartsWith(temp, StringComparison.OrdinalIgnoreCase)) File.WriteAllText(full, text, System.Text.Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        Log.Info($"Rede privada: sonda do cliente sem administrador -> {text}");
        return code;
    }

    /// <summary>A conta de quem está usando o app agora (não a do administrador que aprova o UAC, se for outra).</summary>
    public static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? "";
    }

    /// <summary>Pede ao Windows para rodar o comando elevado (a tela do UAC aparece). Devolve o código de saída, ou null se a pessoa recusou o UAC.</summary>
    public static async Task<int?> RunElevatedAsync(string flag, params string[] extra)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        info.ArgumentList.Add(flag);
        foreach (var argument in extra) info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return null; } // ERROR_CANCELLED: a pessoa recusou
    }

    private static string? ValueAfter(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
