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
            return sid is not null && (allowed.Contains(sid) || sid == new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value);
        };
    }

    /// <summary>
    /// O app só fala com o processo que é o serviço instalado: o executável do processo do outro lado do pipe tem de ser o
    /// ImagePath que o Windows guarda para o serviço (gravável só por administrador). Qualquer outra coisa não recebe o pedido.
    /// </summary>
    public static bool VerifyServer(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid == 0) return false;
        var expected = ServiceImagePath();
        if (expected is null) return false;
        var actual = ProcessImagePath(pid);
        return actual is not null && string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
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

    private static string? ProcessImagePath(uint pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally { CloseHandle(process); }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
