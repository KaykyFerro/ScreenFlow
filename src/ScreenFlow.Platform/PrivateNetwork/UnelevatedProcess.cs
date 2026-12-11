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
        if (!OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenQuery | TokenAssignPrimary, out var current)) throw new Win32Exception();
        IntPtr restricted = IntPtr.Zero, administratorsSid = IntPtr.Zero, mediumSid = IntPtr.Zero, labelBuffer = IntPtr.Zero, disableBuffer = IntPtr.Zero;
        try
        {
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var administratorsBytes = new byte[administrators.BinaryLength];
            administrators.GetBinaryForm(administratorsBytes, 0);
            administratorsSid = Marshal.AllocHGlobal(administratorsBytes.Length);
            Marshal.Copy(administratorsBytes, 0, administratorsSid, administratorsBytes.Length);
            disableBuffer = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(disableBuffer, 0, administratorsSid);
            Marshal.WriteInt32(disableBuffer, IntPtr.Size, 0); // Attributes (ignorado em SidsToDisable)

            if (!CreateRestrictedToken(current, DisableMaxPrivilege, 1, disableBuffer, 0, IntPtr.Zero, 0, IntPtr.Zero, out restricted)) throw new Win32Exception();

            // Nível de integridade médio, como o de um app aberto pelo usuário (o do runner é alto).
            var medium = new SecurityIdentifier("S-1-16-8192");
            var mediumBytes = new byte[medium.BinaryLength];
            medium.GetBinaryForm(mediumBytes, 0);
            mediumSid = Marshal.AllocHGlobal(mediumBytes.Length);
            Marshal.Copy(mediumBytes, 0, mediumSid, mediumBytes.Length);
            labelBuffer = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(labelBuffer, 0, mediumSid);
            Marshal.WriteInt32(labelBuffer, IntPtr.Size, SeGroupIntegrity);
            if (!SetTokenInformation(restricted, TokenIntegrityLevel, labelBuffer, (uint)(IntPtr.Size * 2) + 4u)) throw new Win32Exception();

            var startup = new StartupInfo { cb = (uint)Marshal.SizeOf<StartupInfo>() };
            var line = new System.Text.StringBuilder(commandLine);
            if (!CreateProcessAsUserW(restricted, null, line, IntPtr.Zero, IntPtr.Zero, false, CreateNoWindow | CreateUnicodeEnvironment, IntPtr.Zero, null, ref startup, out var info))
                throw new Win32Exception();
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
            if (restricted != IntPtr.Zero) CloseHandle(restricted);
            CloseHandle(current);
            if (administratorsSid != IntPtr.Zero) Marshal.FreeHGlobal(administratorsSid);
            if (mediumSid != IntPtr.Zero) Marshal.FreeHGlobal(mediumSid);
            if (labelBuffer != IntPtr.Zero) Marshal.FreeHGlobal(labelBuffer);
            if (disableBuffer != IntPtr.Zero) Marshal.FreeHGlobal(disableBuffer);
        }
    }

    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint DisableMaxPrivilege = 0x1;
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
    private static extern bool SetTokenInformation(IntPtr token, int informationClass, IntPtr information, uint length);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
