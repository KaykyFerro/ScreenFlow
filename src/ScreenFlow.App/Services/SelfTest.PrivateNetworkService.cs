using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Platform.PrivateNetwork;

namespace ScreenFlow.App.Services;

/// <summary>
/// (Rede privada) O serviço do Windows de ponta a ponta, no runner (administrador): instala de verdade (Arquivos de Programas, sc,
/// firewall), fala com ele pelo pipe, abre uma rede e confere o adaptador que o SERVIÇO criou, mostra que uma conta que não está
/// na lista é recusada, mata o processo e confere que o Windows o reergue e a rede abre de novo, e remove tudo sem deixar rastro.
/// </summary>
public static partial class SelfTest
{
    private const string ServiceTestPrefix = "10.231.78.0/24";

    private static async Task<bool> PrivateNetworkServiceTestAsync(Action<string> line)
    {
        var strict = Environment.GetEnvironmentVariable("SCREENFLOW_REQUIRE_WINTUN") == "1";
        bool Skip(string why)
        {
            line(strict ? $"FALHOU: Serviço da rede privada: {why}" : $"Pulado: Serviço da rede privada: {why}");
            return !strict;
        }
        bool Fail(string why)
        {
            line($"FALHOU: Serviço da rede privada: {why}");
            return false;
        }

        if (!ServiceSetup.IsElevated()) return Skip("instalar o serviço precisa de administrador.");
        if (!File.Exists(Path.Combine(NetworkServiceCommands.PayloadDirectory, ServicePaths.ExeName))) return Skip($"os arquivos do serviço não estão em {NetworkServiceCommands.PayloadDirectory}.");
        if (ServiceSetup.Query() != InstalledState.NotInstalled) return Skip("já existe um serviço da rede privada instalado neste PC; o teste não mexe nele.");

        var exe = Environment.ProcessPath!;
        var sid = NetworkServiceCommands.CurrentUserSid();
        var defaultsBefore = await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '0.0.0.0/0','::/0'");
        await using var client = new ControlClient(ControlPipe.Name, ControlPipe.VerifyServer);
        async Task<ControlResponse> Call(ControlRequest request, int seconds = 20) => await client.CallAsync(request, TimeSpan.FromSeconds(seconds), CancellationToken.None);
        try
        {
            // 1. Instalação elevada (a mesma que o app pede pelo UAC), com a conta atual como única autorizada.
            var clock = Stopwatch.StartNew();
            var install = await RunSelfAsync(exe, NetworkServiceCommands.InstallFlag, "--usuario", sid);
            if (install != 0) return Fail($"a instalação falhou (código {install}). {LastLogLines()}");
            var state = ServiceSetup.Query();
            line($"Serviço da rede privada: instalado em {clock.Elapsed.TotalSeconds:0.0}s, estado {state}, executável {ControlPipe.ServiceImagePath()}.");
            if (state != InstalledState.Running) return Fail($"o serviço não ficou em execução (estado {state}).");
            if (!string.Equals(ControlPipe.ServiceImagePath(), ServicePaths.ExePath, StringComparison.OrdinalIgnoreCase) || !ServicePaths.ExePath.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase))
                return Fail("o serviço não está registrado em Arquivos de Programas.");

            // 2. Canal de comando: o app conversa com o serviço pelo pipe, depois de conferir que ele é o executável registrado.
            var ping = await Call(new ControlRequest { Op = ControlOp.Ping });
            if (!ping.Ok || ping.ServiceProtocol != ControlCodec.Version) return Fail($"o serviço não respondeu ao ping ({ping.Message}).");

            // 2b. O app de verdade roda SEM administrador (asInvoker, integridade média). O runner é elevado e o resto deste teste também, então
            // sem este passo ninguém jamais testaria o caso comum: o mesmo contato com o serviço, de um processo sem o grupo Administradores.
            var probeFile = Path.Combine(Path.GetTempPath(), $"sf-cliente-{Guid.NewGuid():N}.txt");
            int? probeExit;
            try { probeExit = ScreenFlow.Platform.PrivateNetwork.UnelevatedProcess.Run($"\"{exe}\" {NetworkServiceCommands.ClientProbeFlag} \"{probeFile}\"", TimeSpan.FromSeconds(90)); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or PlatformNotSupportedException or InvalidOperationException) { return Fail($"não consegui rodar um processo sem administrador: {e.Message}"); }
            var probeText = File.Exists(probeFile) ? File.ReadAllText(probeFile) : "sem resultado (o processo não escreveu o arquivo)";
            try { File.Delete(probeFile); } catch (IOException) { }
            line($"Serviço da rede privada: app SEM administrador (grupo Administradores desligado, integridade média), código {(probeExit?.ToString() ?? "sem fim")}: {probeText}. (mesma conferência antiga feita aqui, elevado: {ControlPipe.LegacyCheckDiagnostic()}).{ScreenFlow.Platform.PrivateNetwork.UnelevatedProcess.LastNotes}");
            if (probeExit != 0 || !probeText.Contains("administrador=False", StringComparison.Ordinal)) return Fail($"um app sem administrador não conseguiu falar com o serviço: {probeText}. {LastLogLines()}");

            // 3. Abrir uma rede: o adaptador é criado pelo SERVIÇO (este processo não tem nada a ver com ele).
            var opened = await Call(new ControlRequest { Op = ControlOp.HostStart, Text = "Autoteste do serviço", Prefix = ServiceTestPrefix }, 60);
            if (!opened.Ok) return Fail($"o serviço não abriu a rede: {opened.Message}");
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == WindowsNetworkPlatform.AdapterName);
            var address = nic?.GetIPProperties().UnicastAddresses.FirstOrDefault(a => a.Address.ToString() == "10.231.78.1");
            var mtuText = nic is null ? "" : await PrivateNetworkToolAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"(Get-NetIPInterface -InterfaceIndex {nic.GetIPProperties().GetIPv4Properties().Index} -AddressFamily IPv4).NlMtu\"");
            var defaultsDuring = await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '0.0.0.0/0','::/0'");
            line($"Serviço da rede privada: rede aberta pelo serviço: adaptador {(nic is null ? "AUSENTE" : "presente")}, endereço {(address is null ? "AUSENTE" : $"{address.Address}/{address.PrefixLength}")}, MTU IPv4 {mtuText.Trim()}, porta UDP {opened.Snapshot?.Port}.");
            if (address is null || address.PrefixLength != 24 || mtuText.Trim() != "1300") return Fail("o adaptador criado pelo serviço não tem o endereço/máscara/MTU esperados.");
            if (!defaultsBefore.SequenceEqual(defaultsDuring)) return Fail("as rotas padrão mudaram com a rede aberta.");
            if (opened.Snapshot is not { Role: NetworkRole.Host, Prefix: ServiceTestPrefix }) return Fail("o estado informado pelo serviço não bate com o que foi aberto.");

            // 4. Convite assinado, com endereço, validável por quem o recebe; e nenhum segredo no estado exposto.
            var invite = await Call(new ControlRequest { Op = ControlOp.InviteCreate, Minutes = 30, Number = 1 });
            var decoded = Invite.TryDecode(InviteLink.ExtractToken(invite.Link), DateTimeOffset.UtcNow, out var parsed);
            line($"Serviço da rede privada: convite {(invite.Ok ? "criado" : "RECUSADO")}, assinatura {(decoded == InviteError.None ? "válida" : decoded.ToString())}, {parsed?.Endpoints.Count ?? 0} endereço(s) no convite.");
            if (!invite.Ok || decoded != InviteError.None || parsed is null || parsed.Endpoints.Count == 0) return Fail("o convite criado pelo serviço não é válido.");

            // 5. Uma conta que não está na lista é recusada: reinstala só com uma conta inventada e o pipe deixa de atender este usuário.
            if (await RunSelfAsync(exe, NetworkServiceCommands.InstallFlag, "--usuario", "S-1-5-21-1111111111-2222222222-3333333333-1001") != 0) return Fail("a reinstalação com outra conta falhou.");
            var denied = await Call(new ControlRequest { Op = ControlOp.Ping }, 8);
            var deniedGone = await WaitAsync(() => NetworkInterface.GetAllNetworkInterfaces().All(n => n.Name != WindowsNetworkPlatform.AdapterName), 10);
            line($"Serviço da rede privada: conta fora da lista: pedido {(denied.Ok ? "ACEITO (errado)" : "recusado")}; reinstalar também fechou a rede e removeu o adaptador: {(deniedGone ? "sim" : "NÃO")}.");
            if (denied.Ok) return Fail("o serviço atendeu uma conta que não está na lista.");
            if (!deniedGone) return Fail("o adaptador continuou depois de reinstalar o serviço.");

            // 6. Volta para a conta certa, abre a rede e mata o processo do serviço: o Windows precisa reerguê-lo e a rede abrir de novo.
            if (await RunSelfAsync(exe, NetworkServiceCommands.InstallFlag, "--usuario", sid) != 0) return Fail("a reinstalação com a conta certa falhou.");
            if (!(await Call(new ControlRequest { Op = ControlOp.HostStart, Text = "Autoteste do serviço", Prefix = ServiceTestPrefix }, 60)).Ok) return Fail("não consegui abrir a rede depois de reinstalar.");
            var before = Process.GetProcessesByName("ScreenFlow.NetworkService").Select(p => p.Id).ToHashSet();
            foreach (var process in Process.GetProcessesByName("ScreenFlow.NetworkService")) { process.Kill(); process.WaitForExit(10_000); process.Dispose(); }
            var restarted = await WaitAsync(() => Process.GetProcessesByName("ScreenFlow.NetworkService").Any(p => !before.Contains(p.Id)), 45);
            ControlResponse again = new();
            for (var i = 0; i < 20 && !again.Ok; i++)
            {
                again = await Call(new ControlRequest { Op = ControlOp.Ping }, 5);
                if (!again.Ok) await Task.Delay(500);
            }
            line($"Serviço da rede privada: processo morto à força: o Windows {(restarted ? "o reergueu" : "NÃO o reergueu")}, canal {(again.Ok ? "voltou" : "NÃO voltou")}.");
            if (!restarted || !again.Ok) return Fail("o serviço não voltou depois de ser morto.");
            var reopened = await Call(new ControlRequest { Op = ControlOp.HostStart, Text = "Autoteste do serviço", Prefix = ServiceTestPrefix }, 60);
            var nicAgain = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == WindowsNetworkPlatform.AdapterName);
            line($"Serviço da rede privada: depois do reinício a rede {(reopened.Ok ? "abriu de novo" : $"NÃO abriu ({reopened.Message})")}, adaptador {(nicAgain is null ? "ausente" : "presente")}.");
            if (!reopened.Ok || nicAgain is null) return Fail($"a rede não abriu de novo depois do reinício do serviço ({reopened.Message}).");
            if (!(await Call(new ControlRequest { Op = ControlOp.HostStop })).Ok) return Fail("o serviço não fechou a rede.");
            if (!await WaitAsync(() => NetworkInterface.GetAllNetworkInterfaces().All(n => n.Name != WindowsNetworkPlatform.AdapterName), 10)) return Fail("o adaptador continuou depois de fechar a rede.");

            // 7. Remoção sem rastro.
            if (await RunSelfAsync(exe, NetworkServiceCommands.RemoveFlag) != 0) return Fail("a remoção do serviço falhou.");
            var firewall = await PrivateNetworkToolAsync("netsh", $"advfirewall firewall show rule name=\"{ServicePaths.FirewallRule}\"");
            var removed = ServiceSetup.Query() == InstalledState.NotInstalled && !Directory.Exists(ServicePaths.InstallDirectory) && !firewall.Contains("Rule Name", StringComparison.OrdinalIgnoreCase);
            var defaultsAfter = await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '0.0.0.0/0','::/0'");
            line($"Serviço da rede privada: remoção: serviço {(ServiceSetup.Query() == InstalledState.NotInstalled ? "saiu" : "AINDA EXISTE")}, pasta {(Directory.Exists(ServicePaths.InstallDirectory) ? "AINDA EXISTE" : "saiu")}, regra de firewall {(firewall.Contains("Rule Name", StringComparison.OrdinalIgnoreCase) ? "AINDA EXISTE" : "saiu")}, rotas padrão {(defaultsBefore.SequenceEqual(defaultsAfter) ? "iguais às de antes" : "DIFERENTES")}.");
            if (!removed || !defaultsBefore.SequenceEqual(defaultsAfter)) return Fail("sobrou algo da instalação.");

            line("Serviço da rede privada: instalar, canal, adaptador criado pelo serviço, convite, conta recusada, reinício após morte e remoção: OK.");
            return true;
        }
        catch (Exception exception)
        {
            return Fail($"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            // Quem chegou aqui por erro não deixa o serviço instalado no runner.
            if (ServiceSetup.Query() != InstalledState.NotInstalled) await RunSelfAsync(exe, NetworkServiceCommands.RemoveFlag);
        }
    }

    private static async Task<int> RunSelfAsync(string exe, params string[] arguments)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(cancel.Token); }
        catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } return -1; }
        return process.ExitCode;
    }

    /// <summary>As últimas linhas do registro do app, para explicar uma falha de instalação no relatório.</summary>
    private static string LastLogLines()
    {
        try
        {
            var file = new DirectoryInfo(ScreenFlow.Core.Diagnostics.Log.Directory).GetFiles("screenflow-*.log").OrderBy(f => f.LastWriteTimeUtc).LastOrDefault();
            if (file is null) return "";
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n').Where(l => l.Contains("Rede privada", StringComparison.Ordinal)).TakeLast(6);
            return string.Join(" | ", lines.Select(l => l.Trim()));
        }
        catch (IOException) { return ""; }
    }
}
