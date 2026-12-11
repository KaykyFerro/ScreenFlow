using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Core.PrivateNetwork;

/// <summary>O resultado de uma medição da conexão deste PC: as conclusões com certeza, mais os valores reais para os guias.</summary>
public sealed record ProbeResult(ConnectivityReport Report, GuideContext Context, DateTimeOffset At)
{
    /// <summary>O IPv4 que o STUN viu de fora (inteiro, só para a própria pessoa usar na tela: nunca vai no relatório exportado). Pode ser de CGNAT.</summary>
    public IPAddress? ObservedIpv4 { get; init; }
}

/// <summary>
/// Mede a conexão deste PC com a internet sem criar nada no roteador: pergunta a dois servidores STUN qual endereço eles veem (por um
/// socket UDP só do teste), e só <b>lê</b> o endereço WAN do roteador por UPnP (nunca pede porta). Quem abre a porta de verdade é o
/// anfitrião, ao criar a rede. Nada aqui precisa de administrador e nada depende de um servidor do ScreenFlow.
/// </summary>
public static class ConnectivityProbe
{
    public static async Task<ProbeResult> RunAsync(int port, string? exePath, CancellationToken cancellation, TimeSpan? stunTimeout = null, TimeSpan? upnpTimeout = null)
    {
        var local = CandidateGatherer.EnumerateLocal().Where(a => a.IsUp).ToList();
        var ipv4 = local.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address).ToList();
        var ipv6 = local.Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsTemporaryIpv6).Select(a => a.Address).ToList();

        var stun = await StunAsync(stunTimeout ?? TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(false);
        var upnp = await ReadUpnpAsync(upnpTimeout ?? TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false);

        var report = Connectivity.Analyze(new ConnectivityInputs(ipv4, ipv6, stun.Mapped, stun.Mapping, upnp, StunTried: true));
        var context = ContextFor(port, exePath, ipv6.FirstOrDefault(Connectivity.IsGlobalIpv6));
        return new ProbeResult(report, context, DateTimeOffset.UtcNow) { ObservedIpv4 = stun.Mapped?.Address };
    }

    private static async Task<StunResult> StunAsync(TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            var servers = new List<IPEndPoint>();
            foreach (var entry in Stun.DefaultServers)
            {
                var colon = entry.LastIndexOf(':');
                if (colon <= 0 || !int.TryParse(entry[(colon + 1)..], out var serverPort)) continue;
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    limit.CancelAfter(timeout);
                    var addresses = await Dns.GetHostAddressesAsync(entry[..colon], AddressFamily.InterNetwork, limit.Token).ConfigureAwait(false);
                    if (addresses.Length > 0) servers.Add(new IPEndPoint(addresses[0], serverPort));
                }
                catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !cancellation.IsCancellationRequested)) { }
                if (servers.Count == 2) break;
            }
            if (servers.Count == 0) return new StunResult(null, NatMapping.Unknown, null);
            using var transport = new UdpDatagramTransport(0, allowIpv6: false);
            if (servers.Count == 1)
                return new StunResult(await Stun.QueryAsync(transport, servers[0], timeout, cancellation).ConfigureAwait(false), NatMapping.Unknown, null);
            return await StunProbe.RunAsync(transport, servers[0], servers[1], timeout, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            Log.Info($"Diagnóstico: STUN indisponível ({e.GetType().Name}).");
            return new StunResult(null, NatMapping.Unknown, null);
        }
    }

    /// <summary>
    /// Procura o roteador por UPnP e lê o endereço WAN dele. Sem mapear nada: o estado fica <see cref="UpnpState.NotTried"/> quando achou
    /// (o diagnóstico não conclui "recusou" sem ter pedido) e <see cref="UpnpState.NotFound"/> quando ninguém respondeu.
    /// </summary>
    private static async Task<UpnpStatus> ReadUpnpAsync(TimeSpan timeout, CancellationToken cancellation)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(timeout);
            var routers = await UpnpDiscovery.FindAsync(TimeSpan.FromSeconds(Math.Min(2, timeout.TotalSeconds)), limit.Token).ConfigureAwait(false);
            if (routers.Count == 0) return new UpnpStatus(UpnpState.NotFound, null, 0, null);
            foreach (var location in routers)
            {
                using var client = new UpnpClient(location);
                if (!await client.InitializeAsync(limit.Token).ConfigureAwait(false)) continue;
                var wan = await client.GetExternalAddressAsync(limit.Token).ConfigureAwait(false);
                if (wan is not null) return new UpnpStatus(UpnpState.NotTried, wan, 0, "Roteador com UPnP achado; o diagnóstico só leu o endereço WAN e não pediu nenhuma porta.");
            }
            return new UpnpStatus(UpnpState.NotTried, null, 0, "Roteador com UPnP achado, mas ele não informou o endereço WAN.");
        }
        catch (Exception e) when ((e is OperationCanceledException && !cancellation.IsCancellationRequested) || e is HttpRequestException or SocketException or IOException)
        {
            return new UpnpStatus(UpnpState.NotFound, null, 0, null);
        }
    }

    /// <summary>Os valores reais deste PC para os guias: gateway, endereço, máscara e MAC da placa que sai pela internet. O que não existe fica nulo.</summary>
    public static GuideContext ContextFor(int port, string? exePath, IPAddress? globalIpv6)
    {
        string? gateway = null, lan = null, mask = null, mac = null;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var properties = nic.GetIPProperties();
                var route = properties.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                var unicast = properties.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                if (route is null || unicast is null) continue;
                gateway = route.Address.ToString();
                lan = unicast.Address.ToString();
                mask = unicast.IPv4Mask?.ToString();
                var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                mac = bytes.Length == 6 ? string.Join('-', bytes.Select(b => b.ToString("X2"))) : null;
                break;
            }
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { }
        return new GuideContext(gateway, lan, mask, port, globalIpv6?.ToString(), exePath, mac, Firmware: null);
    }

    /// <summary>O relatório em texto para a pessoa guardar ou mandar a quem ajuda. Os endereços públicos saem mascarados e não há nenhum segredo.</summary>
    public static string Export(ProbeResult result, string? guideName = null)
    {
        var report = result.Report;
        var lines = new List<string>
        {
            "Diagnóstico da Rede privada do ScreenFlow",
            $"Medido em {result.At.ToLocalTime():dd/MM/yyyy HH:mm}",
            "",
            $"IPv4 público visto: {report.PublicIpv4Masked}",
            $"Alcançável de fora (IPv4): {(report.HostLikelyReachableFromInternet ? "provavelmente sim" : "não comprovado")}",
            $"Precisa de ajuda de um terceiro para conectar: {(report.NeedsThirdPartyToConnect ? "sim" : "não")}",
            "",
            "O que foi medido (com o grau de certeza):",
        };
        lines.AddRange(report.Evidence.Select(e => $"- [{CertaintyText(e.Certainty)}] {e.Reason}"));
        lines.Add("");
        lines.Add("Próximas ações recomendadas:");
        lines.AddRange((report.Actions.Count == 0 ? [NextAction.None] : report.Actions).Select(a => "- " + ActionText(a)));
        if (guideName is not null) lines.Add("Guia escolhido: " + guideName);
        lines.Add($"Porta UDP: {result.Context.UdpPort}");
        lines.Add("Nenhum IP completo, senha ou chave está neste arquivo.");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>A ação recomendada em português. Abrir porta nunca aparece como solução para CGNAT (o diagnóstico nem recomenda isso nesse caso).</summary>
    public static string ActionText(NextAction action) => action switch
    {
        NextAction.CheckWindowsFirewall => "Conferir a regra do Firewall do Windows (só para o ScreenFlow, UDP).",
        NextAction.EnableUpnp => "Ativar o UPnP no modem (opcional): o ScreenFlow abre só a porta dele e remove ao encerrar.",
        NextAction.ReserveLocalAddress => "Reservar o IP deste PC no modem (reserva DHCP).",
        NextAction.ForwardUdpPort => "Encaminhar a porta UDP do ScreenFlow no modem (só uma regra, sem DMZ).",
        NextAction.AskIspForPublicIpv4OrIpv6 => "Pedir à operadora um IPv4 público ou IPv6. Abrir porta no modem não resolve CGNAT.",
        NextAction.AllowIpv6InFirewall => "Liberar a porta UDP do ScreenFlow no firewall IPv6 do modem, sem desligá-lo.",
        NextAction.CheckModemWanAddress => "Conferir o endereço WAN na página do modem e comparar com o endereço público.",
        NextAction.UseRelayIfAvailable => "Só um relay resolveria, e este ScreenFlow ainda não tem relay.",
        _ => "Nada a fazer: este PC tem como receber conexões.",
    };

    public static string CertaintyText(Certainty certainty) => certainty switch
    {
        Certainty.High => "certeza alta",
        Certainty.Medium => "certeza média",
        _ => "certeza baixa",
    };
}
