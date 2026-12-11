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
    /// Tenta UPnP: acha o roteador, pede a porta UDP e só devolve o endereço se o roteador CONFIRMAR o mapeamento e o endereço de
    /// fora for mesmo público (atrás de CGNAT ou de dois roteadores o mapeamento não leva a lugar nenhum e não é anunciado).
    /// </summary>
    public async Task<IPEndPoint?> MapPortAsync(int port, CancellationToken cancellation)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            var routers = await UpnpDiscovery.FindAsync(TimeSpan.FromSeconds(2), limit.Token).ConfigureAwait(false);
            foreach (var location in routers)
            {
                var local = LocalAddressToward(location);
                if (local is null) continue;
                var mapper = new PortMapper(new UpnpClient(location), port, local);
                var status = await mapper.MapAsync(limit.Token).ConfigureAwait(false);
                if (status.State == UpnpState.Mapped && status.ExternalAddress is { } external && Invite.IsUsableEndpoint(external))
                {
                    _mapper = mapper;
                    return new IPEndPoint(external, port);
                }
                await mapper.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or SocketException or IOException)
        {
            Log.Info($"UPnP indisponível: {e.GetType().Name}.");
        }
        return null;
    }

    public async Task ReleasePortAsync()
    {
        var mapper = Interlocked.Exchange(ref _mapper, null);
        if (mapper is not null) await mapper.DisposeAsync().ConfigureAwait(false);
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
