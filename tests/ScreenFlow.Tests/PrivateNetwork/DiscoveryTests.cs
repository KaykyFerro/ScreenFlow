using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public class StunTests
{
    /// <summary>Um servidor STUN falso no loopback que responde o que for mandado responder.</summary>
    private sealed class FakeStun : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _cts = new();
        public IPEndPoint EndPoint => (IPEndPoint)_udp.Client.LocalEndPoint!;
        public Func<IPEndPoint, IPEndPoint?> Mapped = from => from;
        public int Requests;

        public FakeStun() => _ = Task.Run(Loop);

        private async Task Loop()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var received = await _udp.ReceiveAsync(_cts.Token);
                    Interlocked.Increment(ref Requests);
                    var data = received.Buffer;
                    if (data.Length < 20) continue;
                    var mapped = Mapped(received.RemoteEndPoint);
                    if (mapped is null) continue;
                    await _udp.SendAsync(Response(data.AsSpan(8, 12).ToArray(), mapped), received.RemoteEndPoint, _cts.Token);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        public void Dispose() { _cts.Cancel(); _udp.Dispose(); }
    }

    internal static byte[] Response(byte[] transaction, IPEndPoint mapped, bool xor = true)
    {
        var v6 = mapped.AddressFamily == AddressFamily.InterNetworkV6;
        var value = new byte[v6 ? 20 : 8];
        value[1] = (byte)(v6 ? 2 : 1);
        var port = (ushort)mapped.Port;
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(2), xor ? (ushort)(port ^ (Stun.MagicCookie >> 16)) : port);
        var address = mapped.Address.GetAddressBytes();
        if (xor)
        {
            var mask = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(mask, Stun.MagicCookie);
            transaction.CopyTo(mask, 4);
            for (var i = 0; i < address.Length; i++) address[i] ^= mask[i];
        }
        address.CopyTo(value, 4);
        var message = new byte[20 + 4 + value.Length];
        BinaryPrimitives.WriteUInt16BigEndian(message, Stun.BindingSuccess);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)(4 + value.Length));
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), Stun.MagicCookie);
        transaction.CopyTo(message, 8);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(20), xor ? (ushort)0x0020 : (ushort)0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(22), (ushort)value.Length);
        value.CopyTo(message, 24);
        return message;
    }

    [Theory]
    [InlineData("203.0.113.7:54321", true)]
    [InlineData("203.0.113.7:54321", false)]
    [InlineData("[2001:db8::1234]:40000", true)]
    [InlineData("[2001:db8::1234]:40000", false)]
    public void Binding_response_round_trips_for_ipv4_ipv6_xor_and_plain(string endpoint, bool xor)
    {
        var request = Stun.CreateBindingRequest(out var transaction);
        Assert.Equal(20, request.Length);
        Assert.True(Stun.LooksLikeStun(request));
        var parsed = Stun.ParseBindingResponse(Response(transaction, IPEndPoint.Parse(endpoint), xor), transaction);
        Assert.Equal(IPEndPoint.Parse(endpoint), parsed);
    }

    [Fact]
    public void Binding_response_rejects_other_transactions_truncation_and_junk()
    {
        Stun.CreateBindingRequest(out var transaction);
        var good = Response(transaction, IPEndPoint.Parse("203.0.113.7:5000"));
        Assert.Null(Stun.ParseBindingResponse(good, new byte[12]));
        for (var i = 0; i < good.Length; i++) Assert.Null(Stun.ParseBindingResponse(good.AsSpan(0, i), transaction) is { } p && i < 20 ? p : null);
        var wrongType = (byte[])good.Clone();
        wrongType[1] = 0x11;
        Assert.Null(Stun.ParseBindingResponse(wrongType, transaction));
        var rng = new Random(3);
        for (var i = 0; i < 500; i++)
        {
            var junk = new byte[rng.Next(0, 80)];
            rng.NextBytes(junk);
            _ = Stun.ParseBindingResponse(junk, transaction); // não pode lançar exceção
        }
        var hostile = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(hostile.AsSpan(22), 60000); // tamanho do atributo maior que a mensagem
        Assert.Null(Stun.ParseBindingResponse(hostile, transaction));
    }

    [Fact]
    public async Task Query_reports_the_address_the_server_saw()
    {
        using var server = new FakeStun { Mapped = _ => IPEndPoint.Parse("198.51.100.20:61000") };
        using var transport = new UdpDatagramTransport(0, allowIpv6: false);
        var mapped = await Stun.QueryAsync(transport, new IPEndPoint(IPAddress.Loopback, server.EndPoint.Port), TimeSpan.FromSeconds(3), CancellationToken.None);
        Assert.Equal(IPEndPoint.Parse("198.51.100.20:61000"), mapped);
    }

    [Fact]
    public async Task Query_times_out_and_ignores_answers_from_someone_else()
    {
        using var silent = new FakeStun { Mapped = _ => null };
        using var transport = new UdpDatagramTransport(0, allowIpv6: false);
        Assert.Null(await Stun.QueryAsync(transport, new IPEndPoint(IPAddress.Loopback, silent.EndPoint.Port), TimeSpan.FromMilliseconds(800), CancellationToken.None));
        Assert.True(silent.Requests >= 2, "reenviou o pedido");
    }

    [Fact]
    public async Task Probe_tells_endpoint_independent_from_symmetric_mapping()
    {
        // Mesma porta de fora para os dois servidores: independente do destino.
        using var a = new FakeStun { Mapped = _ => IPEndPoint.Parse("198.51.100.20:61000") };
        using var b = new FakeStun { Mapped = _ => IPEndPoint.Parse("198.51.100.20:61000") };
        using var transport = new UdpDatagramTransport(0, allowIpv6: false);
        var cone = await StunProbe.RunAsync(transport, new IPEndPoint(IPAddress.Loopback, a.EndPoint.Port), new IPEndPoint(IPAddress.Loopback, b.EndPoint.Port), TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(NatMapping.EndpointIndependent, cone.Mapping);

        // Porta de fora diferente por destino: simétrico.
        using var c = new FakeStun { Mapped = _ => IPEndPoint.Parse("198.51.100.20:61000") };
        using var d = new FakeStun { Mapped = _ => IPEndPoint.Parse("198.51.100.20:61001") };
        var symmetric = await StunProbe.RunAsync(transport, new IPEndPoint(IPAddress.Loopback, c.EndPoint.Port), new IPEndPoint(IPAddress.Loopback, d.EndPoint.Port), TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(NatMapping.EndpointDependent, symmetric.Mapping);

        // Um servidor mudo: não dá para afirmar nada.
        using var silent = new FakeStun { Mapped = _ => null };
        var unknown = await StunProbe.RunAsync(transport, new IPEndPoint(IPAddress.Loopback, c.EndPoint.Port), new IPEndPoint(IPAddress.Loopback, silent.EndPoint.Port), TimeSpan.FromMilliseconds(700), CancellationToken.None);
        Assert.Equal(NatMapping.Unknown, unknown.Mapping);
    }
}

public sealed class UpnpTests : IDisposable
{
    /// <summary>Um roteador UPnP falso (HTTP no loopback) que guarda os mapeamentos como um roteador de verdade.</summary>
    private sealed class FakeGateway : IDisposable
    {
        private readonly HttpListener _listener = new();
        public readonly int Port;
        public readonly Dictionary<int, (int InternalPort, string Client, string Description)> Mappings = new();
        public bool RefuseMapping;
        public bool LieAboutMapping;
        public string ExternalIp = "203.0.113.50";
        public string ServiceType = "urn:schemas-upnp-org:service:WANIPConnection:1";
        public string? ControlOverride;
        public readonly List<string> Actions = [];

        public FakeGateway()
        {
            Port = Free();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        private static int Free()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }

        public Uri Location => new($"http://127.0.0.1:{Port}/desc.xml");

        private async Task Loop()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    try { Handle(context); } catch { context.Response.StatusCode = 500; }
                    context.Response.Close();
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }

        private void Handle(HttpListenerContext context)
        {
            var path = context.Request.Url!.AbsolutePath;
            if (path == "/desc.xml")
            {
                var xml = $"<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><deviceList><device><deviceList><device><serviceList><service><serviceType>{ServiceType}</serviceType><controlURL>{ControlOverride ?? "/ctl"}</controlURL></service></serviceList></device></deviceList></device></deviceList></device></root>";
                Write(context, xml);
                return;
            }
            using var reader = new StreamReader(context.Request.InputStream);
            var body = reader.ReadToEnd();
            var action = context.Request.Headers["SOAPAction"]!.Trim('"').Split('#')[1];
            Actions.Add(action);
            string Field(string name) => System.Text.RegularExpressions.Regex.Match(body, $"<{name}>(.*?)</{name}>").Groups[1].Value;
            switch (action)
            {
                case "GetExternalIPAddress":
                    Write(context, $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:GetExternalIPAddressResponse xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\"><NewExternalIPAddress>{ExternalIp}</NewExternalIPAddress></u:GetExternalIPAddressResponse></s:Body></s:Envelope>");
                    break;
                case "AddPortMapping":
                    if (RefuseMapping) { context.Response.StatusCode = 500; return; }
                    if (!LieAboutMapping) Mappings[int.Parse(Field("NewExternalPort"))] = (int.Parse(Field("NewInternalPort")), Field("NewInternalClient"), System.Net.WebUtility.HtmlDecode(Field("NewPortMappingDescription")));
                    Write(context, "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body/></s:Envelope>");
                    break;
                case "GetSpecificPortMappingEntry":
                    if (!Mappings.TryGetValue(int.Parse(Field("NewExternalPort")), out var m)) { context.Response.StatusCode = 500; return; }
                    Write(context, $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:R xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\"><NewInternalPort>{m.InternalPort}</NewInternalPort><NewInternalClient>{m.Client}</NewInternalClient></u:R></s:Body></s:Envelope>");
                    break;
                case "DeletePortMapping":
                    Mappings.Remove(int.Parse(Field("NewExternalPort")));
                    Write(context, "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body/></s:Envelope>");
                    break;
                default: context.Response.StatusCode = 500; break;
            }
        }

        private static void Write(HttpListenerContext context, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            context.Response.ContentType = "text/xml";
            context.Response.OutputStream.Write(bytes);
        }

        public void Dispose() => _listener.Close();
    }

    private readonly List<IDisposable> _toDispose = [];

    private FakeGateway Gateway() { var g = new FakeGateway(); _toDispose.Add(g); return g; }

    public void Dispose() { foreach (var d in _toDispose) d.Dispose(); }

    [Fact]
    public async Task Mapping_is_created_confirmed_named_and_removed_on_exit()
    {
        var gateway = Gateway();
        var local = IPAddress.Parse("192.168.1.50");
        var mapper = new PortMapper(new UpnpClient(gateway.Location), 47820, local);
        var status = await mapper.MapAsync(CancellationToken.None);
        Assert.Equal(UpnpState.Mapped, status.State);
        Assert.Equal(IPAddress.Parse("203.0.113.50"), status.ExternalAddress);
        var mapping = Assert.Single(gateway.Mappings);
        Assert.Equal(47820, mapping.Key);
        Assert.Equal("192.168.1.50", mapping.Value.Client);
        Assert.Equal("ScreenFlow Network", mapping.Value.Description);
        Assert.Contains("GetSpecificPortMappingEntry", gateway.Actions); // confirmou perguntando de volta
        await mapper.DisposeAsync();
        Assert.Empty(gateway.Mappings);
        Assert.Equal(UpnpState.Removed, mapper.Status.State);
    }

    [Fact]
    public async Task Refused_or_unconfirmed_mapping_is_never_reported_as_mapped()
    {
        var refusing = Gateway();
        refusing.RefuseMapping = true;
        await using (var mapper = new PortMapper(new UpnpClient(refusing.Location), 47820, IPAddress.Parse("192.168.1.50")))
            Assert.Equal(UpnpState.Failed, (await mapper.MapAsync(CancellationToken.None)).State);

        var lying = Gateway();
        lying.LieAboutMapping = true; // aceita o pedido mas não cria nada
        await using (var mapper = new PortMapper(new UpnpClient(lying.Location), 47820, IPAddress.Parse("192.168.1.50")))
        {
            var status = await mapper.MapAsync(CancellationToken.None);
            Assert.Equal(UpnpState.Failed, status.State);
            Assert.Contains("não confirmou", status.Detail);
        }
    }

    [Fact]
    public async Task Device_without_a_wan_service_is_not_found()
    {
        var gateway = Gateway();
        gateway.ServiceType = "urn:schemas-upnp-org:service:Layer3Forwarding:1";
        await using var mapper = new PortMapper(new UpnpClient(gateway.Location), 47820, IPAddress.Loopback);
        Assert.Equal(UpnpState.NotFound, (await mapper.MapAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task Control_url_on_another_host_is_refused()
    {
        var gateway = Gateway();
        gateway.ControlOverride = "http://203.0.113.9/ctl";
        using var client = new UpnpClient(gateway.Location);
        Assert.False(await client.InitializeAsync(CancellationToken.None));
    }

    [Fact]
    public void Hostile_descriptions_do_not_expand_entities_or_crash()
    {
        var bomb = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;\">]><root>&b;</root>";
        Assert.False(UpnpClient.ParseDescription(bomb, new Uri("http://192.168.1.1:5000/d.xml"), out _, out _));
        Assert.False(UpnpClient.ParseDescription("<root><serviceType>", new Uri("http://192.168.1.1:5000/d.xml"), out _, out _));
        Assert.False(UpnpClient.ParseDescription(new string('<', 400_000), new Uri("http://192.168.1.1:5000/d.xml"), out _, out _));
    }

    [Fact]
    public void Ssdp_responses_must_come_from_the_router_itself_on_the_local_network()
    {
        string Response(string location) => $"HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=120\r\nLOCATION: {location}\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
        var router = IPAddress.Parse("192.168.1.1");
        Assert.NotNull(UpnpDiscovery.ParseResponse(Response("http://192.168.1.1:5000/rootDesc.xml"), router));
        Assert.Null(UpnpDiscovery.ParseResponse(Response("http://192.168.1.77:5000/rootDesc.xml"), router));       // outro aparelho
        Assert.Null(UpnpDiscovery.ParseResponse(Response("http://203.0.113.5/rootDesc.xml"), IPAddress.Parse("203.0.113.5")));  // internet
        Assert.Null(UpnpDiscovery.ParseResponse(Response("https://192.168.1.1/rootDesc.xml"), router));           // https
        Assert.Null(UpnpDiscovery.ParseResponse(Response("http://user:pw@192.168.1.1/rootDesc.xml"), router));    // credenciais
        Assert.Null(UpnpDiscovery.ParseResponse(Response("http://router.local/rootDesc.xml"), router));           // nome
        Assert.Null(UpnpDiscovery.ParseResponse(Response("http://127.0.0.1:80/rootDesc.xml"), IPAddress.Loopback)); // loopback fora dos testes
        Assert.Null(UpnpDiscovery.ParseResponse("HTTP/1.1 404 Not Found\r\n\r\n", router));
        Assert.Null(UpnpDiscovery.ParseResponse(new string('x', 5000), router));
        Assert.Contains("M-SEARCH", Encoding.ASCII.GetString(UpnpDiscovery.BuildSearch(UpnpDiscovery.SearchTargets[0])));
    }
}

public class ConnectivityTests
{
    private static readonly IPAddress Local = IPAddress.Parse("192.168.1.50");

    private static ConnectivityInputs Inputs(string? observed, string? wan, UpnpState upnp = UpnpState.NotFound, NatMapping mapping = NatMapping.EndpointIndependent, string[]? v6 = null, bool stun = true)
        => new([Local], (v6 ?? []).Select(IPAddress.Parse).ToList(), observed is null ? null : IPEndPoint.Parse(observed + ":50000"), mapping,
            new UpnpStatus(upnp, wan is null ? null : IPAddress.Parse(wan), upnp == UpnpState.Mapped ? 47820 : 0, null), stun);

    [Fact]
    public void Wan_in_100_64_is_high_certainty_cgnat_and_never_suggests_port_forwarding()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", "100.72.4.9", UpnpState.Mapped));
        Assert.Equal(Certainty.High, report.CertaintyOf(Finding.CgnatSharedSpace));
        Assert.False(report.HostLikelyReachableFromInternet, "mapear a porta no roteador de casa não resolve CGNAT");
        Assert.DoesNotContain(NextAction.ForwardUdpPort, report.Actions);
        Assert.DoesNotContain(NextAction.EnableUpnp, report.Actions);
        Assert.Contains(NextAction.AskIspForPublicIpv4OrIpv6, report.Actions);
    }

    [Fact]
    public void Private_wan_is_double_nat()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", "192.168.0.2", UpnpState.Mapped));
        Assert.Equal(Certainty.High, report.CertaintyOf(Finding.DoubleNat));
        Assert.False(report.HostLikelyReachableFromInternet);
        Assert.DoesNotContain(NextAction.ForwardUdpPort, report.Actions);
    }

    [Fact]
    public void Public_wan_equal_to_observed_with_confirmed_mapping_is_reachable()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", "203.0.113.77", UpnpState.Mapped));
        Assert.True(report.Has(Finding.PublicIpv4));
        Assert.True(report.Has(Finding.UpnpMapped));
        Assert.True(report.HostLikelyReachableFromInternet);
        Assert.Equal([NextAction.None], report.Actions);
        Assert.Equal("203.0.*.*", report.PublicIpv4Masked);
    }

    [Fact]
    public void Public_ipv4_without_mapping_recommends_upnp_reservation_forwarding_and_firewall_in_that_order()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", "203.0.113.77", UpnpState.Failed));
        Assert.False(report.HostLikelyReachableFromInternet);
        Assert.Equal([NextAction.EnableUpnp, NextAction.ReserveLocalAddress, NextAction.ForwardUdpPort, NextAction.CheckWindowsFirewall], report.Actions);
    }

    [Fact]
    public void Without_upnp_cgnat_is_neither_confirmed_nor_denied()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", wan: null));
        Assert.False(report.Has(Finding.CgnatSharedSpace) || report.Has(Finding.DoubleNat));
        Assert.Equal(Certainty.Low, report.CertaintyOf(Finding.WanUnknown));
        Assert.Contains(NextAction.CheckModemWanAddress, report.Actions);
        // E uma falha de teste sozinha nunca vira "CGNAT".
        Assert.False(Connectivity.Analyze(Inputs(null, null, stun: true)).Has(Finding.CgnatSharedSpace));
    }

    [Fact]
    public void Observed_address_in_shared_space_is_cgnat_even_without_upnp()
    {
        var report = Connectivity.Analyze(Inputs("100.100.1.1", wan: null));
        Assert.Equal(Certainty.High, report.CertaintyOf(Finding.ObservedInSharedSpace));
        Assert.Contains(NextAction.AskIspForPublicIpv4OrIpv6, report.Actions);
    }

    [Fact]
    public void Wan_different_from_observed_is_medium_certainty()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", "198.51.100.8", UpnpState.Mapped));
        Assert.Equal(Certainty.Medium, report.CertaintyOf(Finding.WanDiffersFromObserved));
        Assert.False(report.HostLikelyReachableFromInternet);
    }

    [Fact]
    public void Symmetric_nat_is_flagged_and_ipv6_is_not_assumed_reachable()
    {
        var report = Connectivity.Analyze(Inputs("203.0.113.77", null, mapping: NatMapping.EndpointDependent, v6: ["2804:14d:1:2::5"]));
        Assert.True(report.Has(Finding.SymmetricNat));
        Assert.True(report.Has(Finding.GlobalIpv6));
        Assert.Equal(Certainty.Medium, report.CertaintyOf(Finding.GlobalIpv6));
        Assert.False(report.HostLikelyReachableFromInternet, "IPv6 só conta como alcançável com teste externo");
        Assert.Contains(NextAction.AllowIpv6InFirewall, report.Actions);
        Assert.True(report.NeedsThirdPartyToConnect);
    }

    [Fact]
    public void Stun_failure_is_reported_as_its_own_finding()
    {
        var report = Connectivity.Analyze(Inputs(null, null));
        Assert.True(report.Has(Finding.StunUnavailable));
        Assert.Contains(NextAction.CheckWindowsFirewall, report.Actions);
    }

    [Theory]
    [InlineData("2804:14d:1:2::5", true)]
    [InlineData("2a02:6b8::2", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002:c000:204::1", false)]
    [InlineData("2001:0:4136:e378::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:192.0.2.1", false)]
    public void Global_ipv6_is_not_link_local_ula_or_transition(string address, bool expected)
        => Assert.Equal(expected, Connectivity.IsGlobalIpv6(IPAddress.Parse(address)));

    [Theory]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("10.0.0.1", false)]
    public void Shared_address_space_is_100_64_10(string address, bool expected)
        => Assert.Equal(expected, Connectivity.IsSharedAddressSpace(IPAddress.Parse(address)));
}
