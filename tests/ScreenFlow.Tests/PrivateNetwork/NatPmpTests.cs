using System.Buffers.Binary;
using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>Roteador falso que fala PCP e/ou NAT-PMP como as RFCs descrevem. Só simulação: nada aqui é um roteador real.</summary>
internal sealed class FakeGateway
{
    public bool Pcp { get; set; } = true;
    public bool NatPmp { get; set; } = true;
    public bool Silent { get; set; }
    public byte PcpResult { get; set; }
    public ushort NatPmpResult { get; set; }
    public IPAddress Wan { get; set; } = IPAddress.Parse("203.0.113.7");
    public int ExternalPort { get; set; }
    public uint Epoch { get; set; } = 100;
    public uint GrantedLifetime { get; set; }
    public Dictionary<int, (int External, uint Lifetime)> Mappings { get; } = [];
    public List<byte[]> Requests { get; } = [];

    public Task<byte[]?> Exchange(byte[] request, Func<byte[], bool> accept, CancellationToken cancellation)
    {
        Requests.Add(request);
        var reply = Silent ? null : Answer(request);
        return Task.FromResult(reply is not null && accept(reply) ? reply : null);
    }

    private byte[]? Answer(byte[] r)
    {
        if (r[0] == PcpCodec.Version)
        {
            if (!Pcp) return NatPmp ? [0, (byte)(128 + r[1]), 0, 1] : null;
            var b = new byte[60];
            b[0] = 2; b[1] = (byte)(0x80 | r[1]); b[3] = PcpResult;
            var lifetime = BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(4));
            if (lifetime != 0 && GrantedLifetime != 0) lifetime = GrantedLifetime;
            var port = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(40));
            var external = ExternalPort != 0 ? ExternalPort : port;
            if (PcpResult == 0) Track(port, external, lifetime);
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), lifetime);
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), Epoch);
            r.AsSpan(24, 12).CopyTo(b.AsSpan(24));
            b[36] = 17;
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(40), port);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(42), (ushort)external);
            PcpCodec.WriteAddress(b.AsSpan(44), Wan);
            return b;
        }
        if (r[0] != 0 || !NatPmp) return null;
        if (r[1] == 0)
        {
            var b = new byte[12];
            b[1] = 128;
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), NatPmpResult);
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), Epoch);
            Wan.TryWriteBytes(b.AsSpan(8), out _);
            return b;
        }
        if (r[1] == 1)
        {
            var port = BinaryPrimitives.ReadUInt16BigEndian(r.AsSpan(4));
            var lifetime = BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(8));
            var external = ExternalPort != 0 ? ExternalPort : port;
            if (NatPmpResult == 0) Track(port, external, lifetime);
            var b = new byte[16];
            b[1] = 129;
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), NatPmpResult);
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), Epoch);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), port);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), (ushort)(lifetime == 0 ? 0 : external));
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), lifetime);
            return b;
        }
        return null;
    }

    private void Track(int port, int external, uint lifetime)
    {
        if (lifetime == 0) Mappings.Remove(port);
        else Mappings[port] = (external, lifetime);
    }
}

public sealed class NatPmpTests
{
    private static readonly IPAddress Local = IPAddress.Parse("192.168.1.20");

    [Fact]
    public void Pcp_request_matches_the_rfc_layout()
    {
        var nonce = Enumerable.Range(1, 12).Select(i => (byte)i).ToArray();
        var b = PcpCodec.MapRequest(Local, nonce, 47820, 47820, null, 7200);
        Assert.Equal(60, b.Length);
        Assert.Equal(2, b[0]);
        Assert.Equal(1, b[1]);
        Assert.Equal(7200u, BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(4)));
        Assert.Equal(Local, PcpCodec.ReadAddress(b.AsSpan(8)));
        Assert.Equal(nonce, b[24..36]);
        Assert.Equal(17, b[36]);
        Assert.Equal(47820, BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(40)));
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0 }, b[44..60]);
    }

    [Fact]
    public void Nat_pmp_request_matches_the_rfc_layout()
    {
        Assert.Equal(new byte[] { 0, 0 }, NatPmpCodec.ExternalAddressRequest());
        Assert.Equal(new byte[] { 0, 1, 0, 0, 0xBA, 0xCC, 0xBA, 0xCC, 0, 0, 0x1C, 0x20 }, NatPmpCodec.MapRequest(47820, 47820, 7200));
    }

    [Theory]
    [InlineData("100.70.1.2", WanKind.Shared)]
    [InlineData("100.127.255.254", WanKind.Shared)]
    [InlineData("192.168.0.1", WanKind.Private)]
    [InlineData("10.1.2.3", WanKind.Private)]
    [InlineData("203.0.113.7", WanKind.Public)]
    [InlineData("100.128.0.1", WanKind.Public)]
    public void Wan_address_is_classified(string address, WanKind expected)
        => Assert.Equal(expected, PortMappingStatus.Classify(IPAddress.Parse(address)));

    [Fact]
    public async Task Pcp_maps_and_confirms_and_removes_on_dispose()
    {
        var gateway = new FakeGateway();
        var mapper = new GatewayPortMapper(gateway.Exchange, Local, 47820);
        var status = await mapper.MapAsync(CancellationToken.None);
        Assert.Equal(MappingProtocol.Pcp, status.Protocol);
        Assert.True(status.Confirmed);
        Assert.True(status.Announceable);
        Assert.Equal(47820, status.ExternalPort);
        Assert.Equal(WanKind.Public, status.Wan);
        Assert.True(gateway.Mappings.ContainsKey(47820));
        await mapper.DisposeAsync();
        Assert.Empty(gateway.Mappings);
        Assert.False(mapper.Status.Confirmed);
        await mapper.DisposeAsync(); // segunda vez não faz nada
    }

    [Fact]
    public async Task Router_without_pcp_falls_back_to_nat_pmp()
    {
        var gateway = new FakeGateway { Pcp = false, ExternalPort = 50001 };
        await using var mapper = new GatewayPortMapper(gateway.Exchange, Local, 47820);
        var status = await mapper.MapAsync(CancellationToken.None);
        Assert.Equal(MappingProtocol.NatPmp, status.Protocol);
        Assert.True(status.Confirmed);
        Assert.Equal(50001, status.ExternalPort);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), status.ExternalAddress);
    }

    [Fact]
    public async Task Cgnat_wan_is_confirmed_but_never_announced()
    {
        // O caso do usuário: o roteador mapeia, mas o WAN dele é 100.64/10. A porta existe só dentro da operadora.
        var gateway = new FakeGateway { Wan = IPAddress.Parse("100.72.10.20") };
        await using var mapper = new GatewayPortMapper(gateway.Exchange, Local, 47820);
        var status = await mapper.MapAsync(CancellationToken.None);
        Assert.True(status.Confirmed);
        Assert.Equal(WanKind.Shared, status.Wan);
        Assert.False(status.Announceable);
    }

    [Fact]
    public async Task Refusal_is_reported_and_not_confirmed()
    {
        var gateway = new FakeGateway { PcpResult = PcpCodec.NotAuthorized };
        await using var mapper = new GatewayPortMapper(gateway.Exchange, Local, 47820);
        var status = await mapper.MapAsync(CancellationToken.None);
        Assert.True(status.Requested);
        Assert.False(status.Confirmed);
        Assert.Contains("recusou", status.Detail);
        Assert.Empty(gateway.Mappings);
    }

    [Fact]
    public async Task Silent_router_is_reported_as_no_answer()
    {
        var gateway = new FakeGateway { Silent = true };
        await using var mapper = new GatewayPortMapper(gateway.Exchange, Local, 47820);
        var status = await mapper.MapAsync(CancellationToken.None);
        Assert.Equal(MappingProtocol.None, status.Protocol);
        Assert.False(status.Confirmed);
        Assert.Contains("não respondeu", status.Detail);
    }

    [Fact]
    public async Task Response_with_another_nonce_is_ignored()
    {
        var gateway = new FakeGateway();
        GatewayExchange tampered = async (request, accept, ct) =>
        {
            var reply = await gateway.Exchange(request, _ => true, ct);
            if (reply is null || reply[0] != 2) return reply is not null && accept(reply) ? reply : null;
            reply[24] ^= 0xFF;
            return accept(reply) ? reply : null;
        };
        await using var mapper = new GatewayPortMapper(tampered, Local, 47820);
        var status = await mapper.MapAsync(CancellationToken.None);
        // A resposta PCP forjada foi rejeitada; o NAT-PMP do mesmo roteador respondeu.
        Assert.Equal(MappingProtocol.NatPmp, status.Protocol);
    }

    [Fact]
    public async Task Lease_is_renewed_before_it_expires()
    {
        var gateway = new FakeGateway { GrantedLifetime = 1 };
        await using var mapper = new GatewayPortMapper(gateway.Exchange, Local, 47820) { MinRenew = TimeSpan.FromMilliseconds(30) };
        await mapper.MapAsync(CancellationToken.None);
        var before = gateway.Requests.Count;
        for (var i = 0; i < 100 && gateway.Requests.Count <= before + 1; i++) await Task.Delay(20);
        Assert.True(gateway.Requests.Count > before + 1);
        Assert.True(mapper.Status.Confirmed);
    }
}

public sealed class ProbeNatPmpTests
{
    [Fact]
    public async Task Probe_reads_the_wan_by_nat_pmp_without_mapping_anything()
    {
        var gateway = new FakeGateway { Wan = IPAddress.Parse("100.72.10.20") };
        var wan = await ConnectivityProbe.ReadNatPmpWanAsync(gateway.Exchange, CancellationToken.None);
        Assert.Equal(IPAddress.Parse("100.72.10.20"), wan);
        Assert.Empty(gateway.Mappings);
        Assert.All(gateway.Requests, r => Assert.Equal(new byte[] { 0, 0 }, r));
    }

    [Fact]
    public async Task Silent_gateway_gives_no_wan()
        => Assert.Null(await ConnectivityProbe.ReadNatPmpWanAsync(new FakeGateway { Silent = true }.Exchange, CancellationToken.None));

    [Fact]
    public void Export_says_which_p2p_stage_failed_without_full_addresses()
    {
        var snapshot = NetworkSnapshot.Idle with
        {
            Role = NetworkRole.Guest,
            Path = PathKind.None,
            P2P = new P2PView("sinal.exemplo", true, "Nenhum par de candidatos respondeu (UDP bloqueado?).", ScreenFlow.Core.PrivateNetwork.Ice.P2PStage.Failed, PathKind.None,
                ScreenFlow.Core.PrivateNetwork.Ice.NatBehavior.EndpointDependent, ScreenFlow.Core.PrivateNetwork.Ice.NatBehavior.Unknown, 0, 0, 0, ["O servidor TURN recusou a credencial."], null, null, null),
        };
        var lines = string.Join("\n", ConnectivityProbe.NetworkSection(snapshot));
        Assert.Contains("Etapa do P2P: falhou", lines);
        Assert.Contains("NAT simétrico", lines);
        Assert.Contains("TURN recusou", lines);
        Assert.Contains("sem caminho confirmado", lines);
    }
}
