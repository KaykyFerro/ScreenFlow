using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ScreenFlow.Infrastructure.Security;

namespace ScreenFlow.Infrastructure.PrivateNetwork;

/// <summary>Por que o Wintun não pôde ser usado (mensagem para a pessoa, sem detalhe de ataque).</summary>
public sealed class WintunUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A <c>wintun.dll</c>: achada só pelo caminho absoluto ao lado do aplicativo, conferida (SHA-256 fixado e assinatura
/// Authenticode da WireGuard LLC) e só então carregada. Nunca pela ordem de busca de DLLs do Windows: uma DLL plantada
/// numa pasta gravável por qualquer usuário não pode virar código dentro de um serviço com privilégio.
/// A DLL é redistribuída sem modificação e usada só pela API de <c>wintun.h</c> (exigência da licença dela).
/// </summary>
internal static unsafe class WintunNative
{
    /// <summary>SHA-256 da wintun.dll amd64 do Wintun 0.14.1 (a mesma fixada em scripts/fetch-wintun.ps1).</summary>
    public const string Amd64Sha256 = "E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE";
    public const string SignerName = "WireGuard LLC";

    public const uint MinRingCapacity = 0x20000;
    public const uint MaxRingCapacity = 0x4000000;
    public const int MaxIpPacketSize = 0xFFFF;
    public const int ErrorHandleEof = 38;
    public const int ErrorNoMoreItems = 259;
    public const int ErrorBufferOverflow = 111;

    private static readonly object Gate = new();
    private static string? _loadedFrom;
    private static IntPtr _library;

    // Ponteiros de função (todas WINAPI; no x64 só existe uma convenção de chamada).
    private static delegate* unmanaged<char*, char*, Guid*, IntPtr> _create;
    private static delegate* unmanaged<char*, IntPtr> _open;
    private static delegate* unmanaged<IntPtr, void> _close;
    private static delegate* unmanaged<IntPtr, ulong*, void> _luid;
    private static delegate* unmanaged<IntPtr, uint, IntPtr> _start;
    private static delegate* unmanaged<IntPtr, void> _end;
    private static delegate* unmanaged<IntPtr, IntPtr> _readEvent;
    private static delegate* unmanaged<IntPtr, uint*, byte*> _receive;
    private static delegate* unmanaged<IntPtr, byte*, void> _release;
    private static delegate* unmanaged<IntPtr, uint, byte*> _allocate;
    private static delegate* unmanaged<IntPtr, byte*, void> _send;
    private static delegate* unmanaged<uint> _driverVersion;

    /// <summary>Onde a DLL deve estar: <c>wintun\wintun.dll</c> ao lado do aplicativo.</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "wintun", "wintun.dll");

    /// <summary>Confere a DLL sem carregá-la. Devolve o motivo da recusa ou null se está tudo certo.</summary>
    public static string? Inspect(string path)
    {
        if (!OperatingSystem.IsWindows()) return "O Wintun só existe no Windows.";
        if (!Path.IsPathFullyQualified(path)) return "Caminho da wintun.dll precisa ser absoluto.";
        if (!File.Exists(path)) return "wintun.dll não foi encontrada ao lado do aplicativo.";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(hash, Amd64Sha256, StringComparison.OrdinalIgnoreCase))
                return "wintun.dll não é a versão esperada (SHA-256 diferente).";
        }
        catch (IOException) { return "wintun.dll não pôde ser lida."; }
        catch (UnauthorizedAccessException) { return "Sem permissão para ler a wintun.dll."; }
        var signature = Authenticode.Verify(path);
        if (signature.Kind != AuthenticodeKind.Valid || !string.Equals(signature.Signer, SignerName, StringComparison.Ordinal))
            return "wintun.dll sem a assinatura esperada.";
        return null;
    }

    /// <summary>Confere e carrega. Chamar de novo com o mesmo caminho é seguro; outro caminho na mesma sessão é recusado.</summary>
    public static void EnsureLoaded(string? path = null)
    {
        path = Path.GetFullPath(path ?? DefaultPath);
        lock (Gate)
        {
            if (_loadedFrom is not null)
            {
                if (!string.Equals(_loadedFrom, path, StringComparison.OrdinalIgnoreCase))
                    throw new WintunUnavailableException("A wintun.dll já foi carregada de outro lugar nesta sessão.");
                return;
            }
            var refusal = Inspect(path);
            if (refusal is not null) throw new WintunUnavailableException(refusal);
            // Conferida e carregada em seguida: o arquivo fica numa pasta que só o administrador grava (o serviço exige
            // isso na instalação); fora disso, o risco de troca entre a conferência e o carregamento é aceito só no autoteste.
            if (!NativeLibrary.TryLoad(path, out var library))
                throw new WintunUnavailableException("O Windows recusou carregar a wintun.dll.");
            try
            {
                _create = (delegate* unmanaged<char*, char*, Guid*, IntPtr>)Export(library, "WintunCreateAdapter");
                _open = (delegate* unmanaged<char*, IntPtr>)Export(library, "WintunOpenAdapter");
                _close = (delegate* unmanaged<IntPtr, void>)Export(library, "WintunCloseAdapter");
                _luid = (delegate* unmanaged<IntPtr, ulong*, void>)Export(library, "WintunGetAdapterLUID");
                _start = (delegate* unmanaged<IntPtr, uint, IntPtr>)Export(library, "WintunStartSession");
                _end = (delegate* unmanaged<IntPtr, void>)Export(library, "WintunEndSession");
                _readEvent = (delegate* unmanaged<IntPtr, IntPtr>)Export(library, "WintunGetReadWaitEvent");
                _receive = (delegate* unmanaged<IntPtr, uint*, byte*>)Export(library, "WintunReceivePacket");
                _release = (delegate* unmanaged<IntPtr, byte*, void>)Export(library, "WintunReleaseReceivePacket");
                _allocate = (delegate* unmanaged<IntPtr, uint, byte*>)Export(library, "WintunAllocateSendPacket");
                _send = (delegate* unmanaged<IntPtr, byte*, void>)Export(library, "WintunSendPacket");
                _driverVersion = (delegate* unmanaged<uint>)Export(library, "WintunGetRunningDriverVersion");
            }
            catch (WintunUnavailableException)
            {
                NativeLibrary.Free(library);
                throw;
            }
            _library = library;
            _loadedFrom = path;
        }
    }

    private static IntPtr Export(IntPtr library, string name)
        => NativeLibrary.TryGetExport(library, name, out var address)
            ? address
            : throw new WintunUnavailableException($"A wintun.dll não tem a função {name}.");

    // ───────────── chamadas (cada uma devolve o erro do Windows logo após, quando importa) ─────────────

    public static IntPtr CreateAdapter(string name, string tunnelType, Guid guid, out int error)
    {
        fixed (char* n = name)
        fixed (char* t = tunnelType)
        {
            var handle = _create(n, t, &guid);
            error = handle == IntPtr.Zero ? Marshal.GetLastSystemError() : 0;
            return handle;
        }
    }

    public static IntPtr OpenAdapter(string name)
    {
        fixed (char* n = name) return _open(n);
    }

    public static void CloseAdapter(IntPtr adapter) => _close(adapter);

    public static ulong AdapterLuid(IntPtr adapter)
    {
        ulong luid;
        _luid(adapter, &luid);
        return luid;
    }

    public static IntPtr StartSession(IntPtr adapter, uint capacity, out int error)
    {
        var session = _start(adapter, capacity);
        error = session == IntPtr.Zero ? Marshal.GetLastSystemError() : 0;
        return session;
    }

    public static void EndSession(IntPtr session) => _end(session);

    public static IntPtr ReadWaitEvent(IntPtr session) => _readEvent(session);

    public static uint RunningDriverVersion() => _driverVersion();

    /// <summary>Copia o próximo pacote para <paramref name="buffer"/>. 0 = nada agora; -1 = o adaptador está sendo fechado.</summary>
    public static int Receive(IntPtr session, Span<byte> buffer)
    {
        uint size;
        var packet = _receive(session, &size);
        if (packet == null)
        {
            var error = Marshal.GetLastSystemError();
            return error == ErrorNoMoreItems ? 0 : -1;
        }
        try
        {
            if (size > buffer.Length) return 0; // maior que o buffer: descartado (o MTU é bem menor)
            new ReadOnlySpan<byte>(packet, (int)size).CopyTo(buffer);
            return (int)size;
        }
        finally { _release(session, packet); }
    }

    /// <summary>Entrega um pacote ao sistema. false se o anel está cheio (descarta; nunca bloqueia).</summary>
    public static bool Send(IntPtr session, ReadOnlySpan<byte> packet)
    {
        if (packet.Length is 0 or > MaxIpPacketSize) return false;
        var slot = _allocate(session, (uint)packet.Length);
        if (slot == null) return false;
        packet.CopyTo(new Span<byte>(slot, packet.Length));
        _send(session, slot);
        return true;
    }
}
