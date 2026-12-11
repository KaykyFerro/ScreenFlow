using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ScreenFlow.Infrastructure.PrivateNetwork;

/// <summary>
/// Endereço IPv4 e MTU do adaptador virtual pela API do IP Helper (iphlpapi), sem netsh nem PowerShell (lentos, dependem
/// do idioma do Windows e deixam o resultado só no texto). Só <b>um endereço com o prefixo da rede</b> é criado: o Windows
/// derruba sozinho a rota "no link" desse prefixo e nada mais. Nenhum gateway, nenhuma rota padrão e nenhum DNS entram,
/// então o tráfego do resto do PC não passa pelo túnel.
/// </summary>
internal static unsafe class AdapterAddressing
{
    private const int NoError = 0;
    private const uint ManualOrigin = 1;          // NlpoManual / NlsoManual
    private const uint DadPreferred = 4;          // IpDadStatePreferred
    private const ushort AfInet = 2;

    // MIB_UNICASTIPADDRESS_ROW (80 bytes no x64). SOCKADDR_INET ocupa 28 bytes; o LUID vem alinhado em 8.
    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicastRow
    {
        public fixed byte Address[28];
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public uint PrefixOrigin;
        public uint SuffixOrigin;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public byte OnLinkPrefixLength;
        public byte SkipAsSource;
        public uint DadState;
        public uint ScopeId;
        public long CreationTimeStamp;
    }

    // MIB_IPINTERFACE_ROW (168 bytes no x64).
    [StructLayout(LayoutKind.Sequential)]
    internal struct InterfaceRow
    {
        public ushort Family;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public uint MaxReassemblySize;
        public ulong InterfaceIdentifier;
        public uint MinRouterAdvertisementInterval;
        public uint MaxRouterAdvertisementInterval;
        public byte AdvertisingEnabled, ForwardingEnabled, WeakHostSend, WeakHostReceive, UseAutomaticMetric,
            UseNeighborUnreachabilityDetection, ManagedAddressConfigurationSupported, OtherStatefulConfigurationSupported, AdvertiseDefaultRoute;
        public uint RouterDiscoveryBehavior;
        public uint DadTransmits;
        public uint BaseReachableTime;
        public uint RetransmitTime;
        public uint PathMtuDiscoveryTimeout;
        public uint LinkLocalAddressBehavior;
        public uint LinkLocalAddressTimeout;
        public fixed uint ZoneIndices[16];
        public uint SitePrefixLength;
        public uint Metric;
        public uint NlMtu;
        public byte Connected, SupportsWakeUpPatterns, SupportsNeighborDiscovery, SupportsRouterDiscovery;
        public uint ReachableTime;
        public byte TransmitOffload, ReceiveOffload, DisableDefaultRoutes;
    }

    /// <summary>Tamanhos que o Windows espera (conferidos no autoteste do Windows: se mudarem, a estrutura está errada).</summary>
    internal static int UnicastRowSize => sizeof(UnicastRow);
    internal static int InterfaceRowSize => sizeof(InterfaceRow);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void InitializeUnicastIpAddressEntry(UnicastRow* row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateUnicastIpAddressEntry(UnicastRow* row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetUnicastIpAddressEntry(UnicastRow* row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void InitializeIpInterfaceEntry(InterfaceRow* row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetIpInterfaceEntry(InterfaceRow* row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetIpInterfaceEntry(InterfaceRow* row);

    /// <summary>Põe o endereço (com o comprimento do prefixo) e o MTU no adaptador de LUID dado. Lança com o código do Windows se falhar.</summary>
    public static void Configure(ulong luid, IPAddress address, int prefixLength, int mtu, TimeSpan dadWait)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("Só IPv4.", nameof(address));
        if (prefixLength is < 8 or > 30) throw new ArgumentOutOfRangeException(nameof(prefixLength));
        SetMtu(luid, mtu);
        AddAddress(luid, address, prefixLength, dadWait);
    }

    private static void AddAddress(ulong luid, IPAddress address, int prefixLength, TimeSpan dadWait)
    {
        var row = new UnicastRow();
        InitializeUnicastIpAddressEntry(&row);
        row.Address[0] = (byte)(AfInet & 0xFF);
        row.Address[1] = (byte)(AfInet >> 8);
        var bytes = address.GetAddressBytes(); // SOCKADDR_IN: família (2), porta (2), endereço em ordem de rede (4)
        for (var i = 0; i < 4; i++) row.Address[4 + i] = bytes[i];
        row.InterfaceLuid = luid;
        row.OnLinkPrefixLength = (byte)prefixLength;
        row.PrefixOrigin = ManualOrigin;
        row.SuffixOrigin = ManualOrigin;
        row.ValidLifetime = uint.MaxValue;
        row.PreferredLifetime = uint.MaxValue;
        var error = CreateUnicastIpAddressEntry(&row);
        if (error != NoError) throw new InvalidOperationException($"O Windows recusou o endereço da rede virtual (código {error}).");

        // O endereço só serve depois que o teste de duplicidade termina (para IPv4 é rápido).
        var deadline = Environment.TickCount64 + (long)dadWait.TotalMilliseconds;
        while (true)
        {
            var probe = row;
            if (GetUnicastIpAddressEntry(&probe) == NoError && probe.DadState == DadPreferred) return;
            if (Environment.TickCount64 >= deadline) throw new InvalidOperationException("O endereço da rede virtual não ficou pronto a tempo.");
            Thread.Sleep(25);
        }
    }

    /// <summary>O MTU de IPv4 que o Windows usa de fato nesta interface (NlMtu). Não é o "Mtu" do NetworkInterface, que mostra o da camada de enlace (65535 no Wintun).</summary>
    public static int ReadMtu(ulong luid)
    {
        var row = new InterfaceRow();
        InitializeIpInterfaceEntry(&row);
        row.Family = AfInet;
        row.InterfaceLuid = luid;
        var error = GetIpInterfaceEntry(&row);
        if (error != NoError) throw new InvalidOperationException($"O Windows não leu a interface virtual (código {error}).");
        return (int)row.NlMtu;
    }

    private static void SetMtu(ulong luid, int mtu)
    {
        var row = new InterfaceRow();
        InitializeIpInterfaceEntry(&row);
        row.Family = AfInet;
        row.InterfaceLuid = luid;
        var error = GetIpInterfaceEntry(&row);
        if (error != NoError) throw new InvalidOperationException($"O Windows não leu a interface virtual (código {error}).");
        row.SitePrefixLength = 0; // sem isto o SetIpInterfaceEntry de IPv4 falha com parâmetro inválido
        row.NlMtu = (uint)mtu;
        error = SetIpInterfaceEntry(&row);
        if (error != NoError) throw new InvalidOperationException($"O Windows recusou o MTU da rede virtual (código {error}).");
    }
}
