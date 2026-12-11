using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ScreenFlow.Platform.PrivateNetwork;

/// <summary>
/// Roda um programa do jeito que o ScreenFlow roda para quase todo mundo: <b>sem administrador</b> (grupo Administradores só para
/// negar, sem privilégios, nível de integridade médio), mesmo quando quem chama é um administrador elevado. Serve ao autoteste do
/// CI, que roda elevado: sem isto, "o app comum consegue falar com o serviço?" nunca seria testado, e foi justamente o que falhou
/// num PC de verdade. Só vale para um token que é versão restrita do token de quem chama (não pede privilégio nenhum).
/// </summary>
public static class UnelevatedProcess
{
    /// <summary>Roda <paramref name="commandLine"/> (já com aspas onde precisa) e espera. Devolve o código de saída, ou null se não terminou no prazo.</summary>
    public static int? Run(string commandLine, TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenQuery | TokenAssignPrimary, out var current)) throw Fail("OpenProcessToken");
        IntPtr restricted = IntPtr.Zero;
        var handles = new List<IntPtr>();
        var allocations = new List<IntPtr>();
        var notes = new System.Text.StringBuilder();
        try
        {
            IntPtr Alloc(byte[] bytes)
            {
                var memory = Marshal.AllocHGlobal(bytes.Length);
                allocations.Add(memory);
                Marshal.Copy(bytes, 0, memory, bytes.Length);
                return memory;
            }
            static byte[] Bytes(SecurityIdentifier sid) { var bytes = new byte[sid.BinaryLength]; sid.GetBinaryForm(bytes, 0); return bytes; }

            var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Sem SID do usuário.");
            var administratorsSid = Alloc(Bytes(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
            var disable = Marshal.AllocHGlobal(IntPtr.Size * 2);
            allocations.Add(disable);
            Marshal.WriteIntPtr(disable, 0, administratorsSid);
            Marshal.WriteInt32(disable, IntPtr.Size, 0); // Attributes (ignorado em SidsToDisable)

            // O token que o CreateRestrictedToken devolve não vem com TOKEN_ADJUST_DEFAULT (o CI mostrou "acesso negado" nos três SetTokenInformation).
            // Então os ajustes (dono, DACL, integridade) são feitos numa CÓPIA do token, criada com um descritor de segurança que dá acesso total
            // ao usuário, e só depois a cópia é restringida.
            var descriptor = new System.Security.AccessControl.RawSecurityDescriptor($"D:(A;;GA;;;{user.Value})(A;;GA;;;SY)(A;;GA;;;BA)");
            var descriptorBytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(descriptorBytes, 0);
            var attributes = new SecurityAttributes { Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = Alloc(descriptorBytes), InheritHandle = false };
            IntPtr Duplicate(IntPtr source, string api)
            {
                if (!DuplicateTokenEx(source, MaximumAllowed, ref attributes, SecurityImpersonation, TokenPrimaryType, out var copy)) throw Fail(api, notes);
                handles.Add(copy);
                return copy;
            }

            var working = Duplicate(current, "DuplicateTokenEx(original)");

            // Dono e DACL padrão: com o grupo Administradores só para negar, o dono/DACL herdados deixam de servir para o próprio processo.
            // Não é erro fatal se falhar: quem decide é o CreateProcess, e a nota vai na mensagem.
            var ownerBuffer = Marshal.AllocHGlobal(IntPtr.Size);
            allocations.Add(ownerBuffer);
            Marshal.WriteIntPtr(ownerBuffer, Alloc(Bytes(user)));
            if (!SetTokenInformation(working, TokenOwner, ownerBuffer, (uint)IntPtr.Size)) notes.Append($" [SetTokenInformation(dono): {new Win32Exception().Message}]");

            var acl = new System.Security.AccessControl.RawAcl(2, 2);
            acl.InsertAce(0, new System.Security.AccessControl.CommonAce(System.Security.AccessControl.AceFlags.None, System.Security.AccessControl.AceQualifier.AccessAllowed, GenericAll, user, false, null));
            acl.InsertAce(1, new System.Security.AccessControl.CommonAce(System.Security.AccessControl.AceFlags.None, System.Security.AccessControl.AceQualifier.AccessAllowed, GenericAll,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), false, null));
            var aclBytes = new byte[acl.BinaryLength];
            acl.GetBinaryForm(aclBytes, 0);
            var daclBuffer = Marshal.AllocHGlobal(IntPtr.Size);
            allocations.Add(daclBuffer);
            Marshal.WriteIntPtr(daclBuffer, Alloc(aclBytes));
            if (!SetTokenInformation(working, TokenDefaultDacl, daclBuffer, (uint)IntPtr.Size)) notes.Append($" [SetTokenInformation(DACL): {new Win32Exception().Message}]");

            // Nível de integridade médio, como o de um app aberto pelo usuário (o do runner é alto). O SID vem logo depois da estrutura, no mesmo bloco.
            var mediumBytes = Bytes(new SecurityIdentifier("S-1-16-8192"));
            var structSize = IntPtr.Size * 2;
            var label = Marshal.AllocHGlobal(structSize + mediumBytes.Length);
            allocations.Add(label);
            Marshal.Copy(mediumBytes, 0, label + structSize, mediumBytes.Length);
            Marshal.WriteIntPtr(label, 0, label + structSize);
            Marshal.WriteInt32(label, IntPtr.Size, SeGroupIntegrity);
            if (!SetTokenInformation(working, TokenIntegrityLevel, label, (uint)(structSize + mediumBytes.Length))) throw Fail("SetTokenInformation(integridade)", notes);

            // LUA_TOKEN: o jeito documentado de fazer o token "sem administrador" (grupos de administrador só para negar, sem privilégios).
            if (!CreateRestrictedToken(working, DisableMaxPrivilege | LuaToken, 1, disable, 0, IntPtr.Zero, 0, IntPtr.Zero, out restricted)) throw Fail("CreateRestrictedToken", notes);
            handles.Add(restricted);
            // Uma última cópia com descritor conhecido, para a criação do processo ter o acesso de que precisa; se não der, vale o próprio restringido.
            var launchToken = restricted;
            if (DuplicateTokenEx(restricted, MaximumAllowed, ref attributes, SecurityImpersonation, TokenPrimaryType, out var final)) { handles.Add(final); launchToken = final; }
            else notes.Append($" [DuplicateTokenEx(restringido): {new Win32Exception().Message}]");

            var startup = new StartupInfo { cb = (uint)Marshal.SizeOf<StartupInfo>() };
            var line = new System.Text.StringBuilder(commandLine);
            ProcessInformation info;
            if (!CreateProcessAsUserW(launchToken, null, line, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow | CreateUnicodeEnvironment, IntPtr.Zero, null, ref startup, out info))
            {
                notes.Append($" [CreateProcessAsUser: {new Win32Exception().Message}]");
                // Segunda via do Windows para o mesmo fim (serviço de logon secundário; pede SeImpersonate, que administradores têm).
                startup = new StartupInfo { cb = (uint)Marshal.SizeOf<StartupInfo>() };
                line = new System.Text.StringBuilder(commandLine);
                if (!CreateProcessWithTokenW(launchToken, 0, null, line, CreateNoWindow | CreateUnicodeEnvironment, IntPtr.Zero, null, ref startup, out info))
                    throw Fail("CreateProcessWithToken", notes);
                notes.Append(" [funcionou com CreateProcessWithToken]");
            }
            LastNotes = notes.ToString();
            try
            {
                var wait = WaitForSingleObject(info.hProcess, (uint)Math.Min(timeout.TotalMilliseconds, uint.MaxValue - 1));
                if (wait != 0) { TerminateProcess(info.hProcess, 1); return null; }
                return GetExitCodeProcess(info.hProcess, out var code) ? unchecked((int)code) : null;
            }
            finally
            {
                CloseHandle(info.hProcess);
                CloseHandle(info.hThread);
            }
        }
        finally
        {
            foreach (var handle in handles) CloseHandle(handle);
            CloseHandle(current);
            foreach (var memory in allocations) Marshal.FreeHGlobal(memory);
        }
    }

    /// <summary>O que deu diferente na última chamada (caminho alternativo usado, ajustes que falharam). Vazio quando tudo foi pelo caminho normal.</summary>
    public static string LastNotes { get; private set; } = "";

    private static Win32Exception Fail(string api, System.Text.StringBuilder? notes = null)
    {
        var error = new Win32Exception();
        return new Win32Exception(error.NativeErrorCode, $"{api}: {error.Message} (código {error.NativeErrorCode}){notes}");
    }

    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint DisableMaxPrivilege = 0x1;
    private const uint LuaToken = 0x4;
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimaryType = 1;
    private const int GenericAll = 0x10000000;
    private const int TokenOwner = 4;
    private const int TokenDefaultDacl = 6;
    private const int TokenIntegrityLevel = 25;
    private const int SeGroupIntegrity = 0x20;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr Descriptor;
        public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(IntPtr existing, uint flags, uint disableCount, IntPtr sidsToDisable, uint deleteCount, IntPtr privilegesToDelete,
        uint restrictCount, IntPtr sidsToRestrict, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existing, uint access, ref SecurityAttributes attributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int informationClass, IntPtr information, uint length);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string? application, System.Text.StringBuilder commandLine, uint creationFlags,
        IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
