using System.Buffers;
using System.Net;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using ScreenFlow.Core.PrivateNetwork;

namespace ScreenFlow.Infrastructure.PrivateNetwork;

/// <summary>O que o adaptador virtual precisa para existir.</summary>
/// <param name="Name">Nome que o Windows mostra (Painel de Controle de rede).</param>
/// <param name="Id">GUID fixo: o Windows reconhece sempre a mesma "rede" (perfil de rede estável, sem uma entrada nova a cada vez).</param>
public sealed record WintunOptions(string Name, Guid Id, IPAddress Address, int PrefixLength, int Mtu = NetProtocol.DefaultMtu)
{
    /// <summary>Anel de pacotes da sessão (potência de dois entre 128 KiB e 64 MiB).</summary>
    public uint RingCapacity { get; init; } = 0x400000;

    /// <summary>Caminho absoluto da wintun.dll; vazio = a pasta "wintun" ao lado do aplicativo.</summary>
    public string? LibraryPath { get; init; }
}

/// <summary>
/// O adaptador Wintun como <see cref="IPacketDevice"/>: o Windows entrega ao túnel os pacotes IP destinados à rede
/// virtual e recebe de volta os que chegam dos outros membros. Precisa de administrador (cria um dispositivo de rede).
/// Uma thread própria espera o evento de leitura do Wintun e alimenta uma fila limitada; <see cref="ReadAsync"/> lê da
/// fila e <see cref="Write"/> nunca bloqueia (anel cheio = pacote descartado, como uma interface de rede qualquer).
/// </summary>
public sealed class WintunAdapter : IPacketDevice
{
    private readonly record struct Packet(byte[] Buffer, int Length);

    private readonly IntPtr _adapter;
    private readonly IntPtr _session;
    private readonly Channel<Packet> _inbound = Channel.CreateBounded<Packet>(new BoundedChannelOptions(2048)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _reader;
    private long _dropped;
    private int _disposed;

    private WintunAdapter(IntPtr adapter, IntPtr session, ulong luid, WintunOptions options)
    {
        _adapter = adapter;
        _session = session;
        Luid = luid;
        Name = options.Name;
        Address = options.Address;
        Mtu = options.Mtu;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ScreenFlow Wintun leitura" };
        _reader.Start();
    }

    public string Name { get; }
    public IPAddress Address { get; }
    public int Mtu { get; }
    public ulong Luid { get; }

    /// <summary>O MTU de IPv4 que o Windows aplica de fato nesta interface agora (lido de volta, não o pedido).</summary>
    public int EffectiveMtu => AdapterAddressing.ReadMtu(Luid);

    /// <summary>Pacotes do Windows descartados porque a fila do túnel estava cheia.</summary>
    public long DroppedInbound => Interlocked.Read(ref _dropped);

    /// <summary>Versão do driver Wintun em execução (0 se não der para ler).</summary>
    public static uint DriverVersion => WintunNative.RunningDriverVersion();

    /// <summary>Confere a wintun.dll sem carregá-la (null = tudo certo; senão o motivo).</summary>
    public static string? Check(string? libraryPath = null) => WintunNative.Inspect(Path.GetFullPath(libraryPath ?? WintunNative.DefaultPath));

    /// <summary>Cria o adaptador, abre a sessão e configura endereço e MTU. Lança <see cref="WintunUnavailableException"/> com um motivo legível.</summary>
    public static WintunAdapter Create(WintunOptions options)
    {
        if (options.RingCapacity is < WintunNative.MinRingCapacity or > WintunNative.MaxRingCapacity || (options.RingCapacity & (options.RingCapacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "O anel do Wintun é uma potência de dois entre 128 KiB e 64 MiB.");
        WintunNative.EnsureLoaded(options.LibraryPath);

        var adapter = WintunNative.CreateAdapter(options.Name, "ScreenFlow", options.Id, out var error);
        if (adapter == IntPtr.Zero)
        {
            throw new WintunUnavailableException(error == 5
                ? "Criar a rede virtual precisa de permissão de administrador."
                : $"O Windows não criou o adaptador da rede virtual (código {error}).");
        }
        var session = IntPtr.Zero;
        try
        {
            var luid = WintunNative.AdapterLuid(adapter);
            session = WintunNative.StartSession(adapter, options.RingCapacity, out error);
            if (session == IntPtr.Zero) throw new WintunUnavailableException($"O Wintun não abriu a sessão (código {error}).");
            AdapterAddressing.Configure(luid, options.Address, options.PrefixLength, options.Mtu, TimeSpan.FromSeconds(8));
            return new WintunAdapter(adapter, session, luid, options);
        }
        catch
        {
            if (session != IntPtr.Zero) WintunNative.EndSession(session);
            WintunNative.CloseAdapter(adapter); // criado por nós: o Wintun também o remove
            throw;
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation)
    {
        while (true)
        {
            Packet packet;
            try { packet = await _inbound.Reader.ReadAsync(cancellation).ConfigureAwait(false); }
            catch (ChannelClosedException) { throw new OperationCanceledException(); }
            try
            {
                if (packet.Length > buffer.Length) continue; // não cabe: descarta (o MTU é bem menor que qualquer buffer do túnel)
                packet.Buffer.AsSpan(0, packet.Length).CopyTo(buffer.Span);
                return packet.Length;
            }
            finally { ArrayPool<byte>.Shared.Return(packet.Buffer); }
        }
    }

    public bool Write(ReadOnlySpan<byte> packet)
        => Volatile.Read(ref _disposed) == 0 && WintunNative.Send(_session, packet);

    private void ReadLoop()
    {
        // O evento pertence ao Wintun (não pode ser fechado por nós): um wrapper que não é dono do handle.
        using var readEvent = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(WintunNative.ReadWaitEvent(_session), ownsHandle: false) };
        var handles = new WaitHandle[] { readEvent, _stop };
        var scratch = new byte[WintunNative.MaxIpPacketSize];
        try
        {
            while (!_stop.WaitOne(0))
            {
                var length = WintunNative.Receive(_session, scratch);
                if (length > 0)
                {
                    var copy = ArrayPool<byte>.Shared.Rent(length);
                    scratch.AsSpan(0, length).CopyTo(copy);
                    if (!_inbound.Writer.TryWrite(new Packet(copy, length)))
                    {
                        ArrayPool<byte>.Shared.Return(copy);
                        Interlocked.Increment(ref _dropped);
                    }
                    continue;
                }
                if (length < 0) break; // adaptador sendo desligado
                if (WaitHandle.WaitAny(handles) == 1) break;
            }
        }
        finally { _inbound.Writer.TryComplete(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        _reader.Join(TimeSpan.FromSeconds(3));
        WintunNative.EndSession(_session);
        WintunNative.CloseAdapter(_adapter); // criado por nós: o adaptador some do Windows aqui
        _stop.Dispose();
        while (_inbound.Reader.TryRead(out var left)) ArrayPool<byte>.Shared.Return(left.Buffer);
    }
}
