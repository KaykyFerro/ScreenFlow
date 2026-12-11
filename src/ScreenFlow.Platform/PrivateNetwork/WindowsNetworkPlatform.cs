using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.PrivateNetwork;

namespace ScreenFlow.Platform.PrivateNetwork;

/// <summary>
/// O sistema de verdade para o <see cref="NetworkController"/>: socket UDP, adaptador Wintun e UPnP do roteador. Vive dentro do
/// serviço do Windows (que tem permissão para criar o adaptador) e no autoteste.
/// </summary>
public sealed class WindowsNetworkPlatform : INetworkPlatform
{
    public const string AdapterName = "ScreenFlow Network";

    /// <summary>GUID fixo do adaptador: o Windows reconhece sempre a mesma rede (perfil estável) em vez de criar uma entrada nova a cada abertura.</summary>
    public static readonly Guid AdapterId = new("a7c2e0b4-3f1d-4c8e-9b57-6d2f1e8a4c30");

    private PortMapper? _mapper;
    private GatewayPortMapper? _gatewayMapper;

    public PortMappingStatus MappingStatus { get; private set; } = PortMappingStatus.NotTried;

    public IDatagramTransport OpenTransport(int port) => new UdpDatagramTransport(port);

    public IPacketDevice OpenDevice(Ipv4Prefix prefix, uint address, int mtu)
        => WintunAdapter.Create(new WintunOptions(AdapterName, AdapterId, Ipv4Prefix.ToIPAddress(address), prefix.Length, mtu));

    /// <summary>As redes IPv4 que as interfaces ativas do PC já usam (a nossa, de uma sessão anterior, fica de fora).</summary>
    public IReadOnlyList<Ipv4Prefix> LocalNetworks()
    {
        var found = new List<(IPAddress, int)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback) continue;
            if (nic.Name == AdapterName) continue;
            try
            {
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork) found.Add((unicast.Address, unicast.PrefixLength));
            }
            catch (NetworkInformationException) { }
        }
        return PrefixPicker.FromAddresses(found);
    }

    public IReadOnlyList<IPEndPoint> InviteEndpoints(int port, IPEndPoint? mapped, Ipv4Prefix ownPrefix)
        => CandidateGatherer.Gather(CandidateGatherer.EnumerateLocal(), port, mapped, ownPrefix).Select(c => c.Endpoint).ToList();

    /// <summary>
    /// Pede a porta UDP ao roteador: primeiro PCP/NAT-PMP (direto no gateway padrão, UDP 5351), depois UPnP. Só devolve o endereço
    /// se o roteador CONFIRMAR e o WAN for público: atrás de CGNAT (100.64/10) ou de outro roteador o mapeamento existe só dentro de
    /// casa e não é anunciado (o estado fica em <see cref="MappingStatus"/> para a tela explicar). O mapeamento que não serve é
    /// desfeito na hora, para não deixar porta aberta à toa no roteador.
    /// </summary>
    public async Task<IPEndPoint?> MapPortAsync(int port, CancellationToken cancellation)
    {
        MappingStatus = PortMappingStatus.NotTried;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            foreach (var (gateway, local) in DefaultGateways())
            {
                var mapper = new GatewayPortMapper(GatewayPortMapper.UdpExchange(gateway), local, port);
                var status = await mapper.MapAsync(limit.Token).ConfigureAwait(false);
                MappingStatus = status;
                if (status.Announceable)
                {
                    mapper.Changed += s => MappingStatus = s;
                    _gatewayMapper = mapper;
                    return new IPEndPoint(status.ExternalAddress!, status.ExternalPort);
                }
                await mapper.DisposeAsync().ConfigureAwait(false);
                if (status.Confirmed) MappingStatus = status with { Detail = Useless(status.Wan) };
                if (status.Protocol != MappingProtocol.None) break; // o roteador fala PCP/NAT-PMP: o UPnP daria o mesmo WAN.
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException)
        {
            Log.Info($"PCP/NAT-PMP indisponível: {e.GetType().Name}.");
        }
        if (MappingStatus.Confirmed) return null;
        return await MapWithUpnpAsync(port, limit.Token).ConfigureAwait(false);
    }

    private async Task<IPEndPoint?> MapWithUpnpAsync(int port, CancellationToken cancellation)
    {
        try
        {
            var routers = await UpnpDiscovery.FindAsync(TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(false);
            if (routers.Count == 0 && !MappingStatus.Requested)
                MappingStatus = new PortMappingStatus(MappingProtocol.Upnp, true, false, null, 0, WanKind.Unknown, 0, "Nenhum roteador respondeu a PCP, NAT-PMP nem UPnP.");
            foreach (var location in routers)
            {
                var local = LocalAddressToward(location);
                if (local is null) continue;
                var mapper = new PortMapper(new UpnpClient(location), port, local);
                var status = await mapper.MapAsync(cancellation).ConfigureAwait(false);
                var wan = PortMappingStatus.Classify(status.ExternalAddress);
                var confirmed = status.State == UpnpState.Mapped;
                MappingStatus = new PortMappingStatus(MappingProtocol.Upnp, true, confirmed, status.ExternalAddress, confirmed ? port : 0, wan, confirmed ? PortMapper.LeaseSeconds : 0, status.Detail);
                if (MappingStatus.Announceable)
                {
                    mapper.Changed += u => MappingStatus = MappingStatus with { Confirmed = u.State == UpnpState.Mapped, Detail = u.Detail };
                    _mapper = mapper;
                    return new IPEndPoint(status.ExternalAddress!, port);
                }
                await mapper.DisposeAsync().ConfigureAwait(false);
                if (confirmed) { MappingStatus = MappingStatus with { Detail = Useless(wan) }; break; }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or SocketException or IOException)
        {
            Log.Info($"UPnP indisponível: {e.GetType().Name}.");
        }
        return null;
    }

    /// <summary>Confirmado pelo roteador, mas o WAN não é público: o mapeamento foi desfeito na hora (não recebe nada da internet).</summary>
    private static string Useless(WanKind wan) => wan switch
    {
        WanKind.Shared => "O roteador confirmou a porta, mas o WAN dele é compartilhado (CGNAT 100.64/10): ninguém de fora chega por ela. O mapeamento foi desfeito.",
        WanKind.Private => "O roteador confirmou a porta, mas o WAN dele é privado (há outro roteador antes): ninguém de fora chega por ela. O mapeamento foi desfeito.",
        _ => "O roteador confirmou a porta, mas não informou um WAN público. O mapeamento foi desfeito.",
    };

    public async Task ReleasePortAsync()
    {
        var gateway = Interlocked.Exchange(ref _gatewayMapper, null);
        if (gateway is not null) await gateway.DisposeAsync().ConfigureAwait(false);
        var mapper = Interlocked.Exchange(ref _mapper, null);
        if (mapper is not null) await mapper.DisposeAsync().ConfigureAwait(false);
        MappingStatus = PortMappingStatus.NotTried;
    }

    /// <summary>Os gateways IPv4 padrão das interfaces ativas e o endereço deste PC na mesma interface (o que vai no pedido PCP).</summary>
    private static List<(IPAddress Gateway, IPAddress Local)> DefaultGateways()
    {
        var found = new List<(IPAddress, IPAddress)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback || nic.Name == AdapterName) continue;
            try
            {
                var properties = nic.GetIPProperties();
                var local = properties.UnicastAddresses.Select(u => u.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && ScreenFlow.Core.Network.LocalNetworks.IsPrivate(a));
                if (local is null) continue;
                foreach (var gateway in properties.GatewayAddresses.Select(g => g.Address))
                    if (gateway.AddressFamily == AddressFamily.InterNetwork && ScreenFlow.Core.Network.LocalNetworks.IsPrivate(gateway) && !found.Any(f => f.Item1.Equals(gateway)))
                        found.Add((gateway, local));
            }
            catch (NetworkInformationException) { }
        }
        return found;
    }

    /// <summary>O endereço deste PC que o sistema usaria para falar com o roteador (um "connect" de UDP não manda nada).</summary>
    private static IPAddress? LocalAddressToward(Uri router)
    {
        try
        {
            if (!IPAddress.TryParse(router.Host, out var address)) return null;
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(address, 9);
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException) { return null; }
    }
}
