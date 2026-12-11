using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace ScreenFlow.Platform.PrivateNetwork;

/// <summary>
/// O canal de comando do serviço, do lado do Windows: o pipe nasce com uma ACL que só deixa entrar o SYSTEM e as contas
/// cadastradas na instalação (e nega a rede), recusa clientes remotos, e a cada conexão o serviço confere de novo a conta de
/// quem escreveu. Do outro lado, o app confere que quem respondeu é o executável do serviço instalado (e não outro processo
/// que tomou o nome do pipe).
/// </summary>
public static class ControlPipe
{
    public const string Name = "ScreenFlow.Network.Control";
    public const string ServiceName = "ScreenFlowNetwork";

    /// <summary>Cria as instâncias do pipe do servidor. A primeira usa FirstPipeInstance: se o nome já está ocupado por outro processo, o serviço não sobe (em vez de dividir o nome com um intruso).</summary>
    public sealed class Factory(IReadOnlyCollection<string> allowedSids)
    {
        private int _first = 1;

        public NamedPipeServerStream Create(string name)
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            foreach (var sid in allowedSids)
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
            var options = PipeOptions.Asynchronous;
            if (Interlocked.Exchange(ref _first, 0) == 1) options |= PipeOptions.FirstPipeInstance;
            return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, ScreenFlow.Core.PrivateNetwork.ControlServer.MaxClients, PipeTransmissionMode.Byte, options, 0, 0, security);
        }
    }

    /// <summary>Conta de quem está do outro lado do pipe: a de quem conectou precisa estar na lista cadastrada. Chamar depois de ler do pipe.</summary>
    public static Func<NamedPipeServerStream, bool> Authorizer(IReadOnlyCollection<string> allowedSids)
    {
        var allowed = new HashSet<string>(allowedSids, StringComparer.OrdinalIgnoreCase);
        return pipe =>
        {
            string? sid = null;
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
                sid = identity?.User?.Value;
            });
            // O SYSTEM também pode (ferramentas de suporte do próprio serviço).
            var ok = sid is not null && (allowed.Contains(sid) || sid == new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value);
            // Um SID de conta não é segredo e é o que explica "o serviço roda mas o app não consegue falar com ele".
            if (!ok) ScreenFlow.Core.Diagnostics.Log.Warn($"Canal de controle da rede privada: conta {sid ?? "(não lida)"} recusada; autorizadas: {string.Join(", ", allowed)}.");
            return ok;
        };
    }

    /// <summary>
    /// O app só fala com o processo que o próprio Windows diz ser o serviço: o PID do outro lado do pipe tem de ser o PID que o
    /// gerenciador de serviços (SCM) informa para o serviço instalado. O SCM só inicia o executável do ImagePath, que só administrador
    /// grava, e qualquer conta pode perguntar o estado do serviço (o mesmo que a tela já faz). Antes isto abria o processo do
    /// serviço para ler o caminho do executável, e isso pode ser negado a um app sem administrador.
    /// </summary>
    public static bool VerifyServer(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid == 0)
        {
            ScreenFlow.Core.Diagnostics.Log.Warn($"Canal de controle da rede privada: não li o PID de quem atende o pipe (erro {Marshal.GetLastWin32Error()}).");
            return false;
        }
        var service = ServiceProcessId();
        if (service is null or 0)
        {
            ScreenFlow.Core.Diagnostics.Log.Warn("Canal de controle da rede privada: o Windows não informou um processo para o serviço (parado ou não instalado).");
            return false;
        }
        if (service != pid)
        {
            ScreenFlow.Core.Diagnostics.Log.Warn($"Canal de controle da rede privada: quem atende o pipe (PID {pid}) não é o serviço (PID {service}).");
            return false;
        }
        return true;
    }

    /// <summary>O PID que o SCM informa para o serviço, ou null se não deu para perguntar.</summary>
    public static uint? ServiceProcessId()
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero) return null;
        try
        {
            var service = OpenServiceW(manager, ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero) return null;
            try
            {
                var buffer = new byte[36]; // SERVICE_STATUS_PROCESS: 9 campos de 4 bytes; o PID é o oitavo (deslocamento 28)
                if (!QueryServiceStatusEx(service, 0, buffer, (uint)buffer.Length, out _)) return null;
                return BitConverter.ToUInt32(buffer, 28);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    /// <summary>O executável registrado para o serviço (sem aspas nem argumentos), ou null se o serviço não está instalado.</summary>
    public static string? ServiceImagePath()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
        var raw = key?.GetValue("ImagePath") as string;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        if (raw.StartsWith('"')) { var end = raw.IndexOf('"', 1); return end > 1 ? raw[1..end] : null; }
        var space = raw.IndexOf(' ');
        return space < 0 ? raw : raw[..space];
    }

    /// <summary>
    /// Só diagnóstico (o produto não usa): refaz a conferência ANTIGA (abrir o processo do serviço e comparar o caminho do executável) e diz
    /// o que aconteceu, para o autoteste saber se ela falhava num app sem administrador. Devolve "ok", "negado(código)", "caminho_diferente"
    /// ou "sem_servico".
    /// </summary>
    public static string LegacyCheckDiagnostic()
    {
        var pid = ServiceProcessId();
        var expected = ServiceImagePath();
        if (pid is null or 0 || expected is null) return "sem_servico";
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid.Value);
        if (process == IntPtr.Zero) return $"negado(OpenProcess {Marshal.GetLastWin32Error()})";
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            if (!QueryFullProcessImageName(process, 0, buffer, ref size)) return $"negado(QueryFullProcessImageName {Marshal.GetLastWin32Error()})";
            var actual = new string(buffer, 0, size);
            return string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase) ? "ok" : $"caminho_diferente({actual} x {expected})";
        }
        finally { CloseHandle(process); }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, byte[] buffer, uint size, out uint needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
