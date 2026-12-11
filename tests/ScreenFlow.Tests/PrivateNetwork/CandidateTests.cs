using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public sealed class CandidateTests
{
    private static LocalAddress L(string ip, string adapter = "Ethernet", bool up = true, bool temp = false) => new(adapter, IPAddress.Parse(ip), up, temp);

    [Fact]
    public void Candidates_are_ordered_ipv6_then_upnp_then_public_ipv4_then_lan()
    {
        var found = CandidateGatherer.Gather(
            [L("192.168.0.10"), L("203.0.113.7"), L("2804:14d:1:2::5")],
            47900, mappedByUpnp: new IPEndPoint(IPAddress.Parse("198.51.100.9"), 51000));
        Assert.Equal(
            [CandidateSource.Ipv6Global, CandidateSource.MappedPort, CandidateSource.PublicIpv4, CandidateSource.Lan],
            found.Select(c => c.Source).ToArray());
        Assert.Equal(51000, found[1].Endpoint.Port);              // a porta mapeada é a de fora, não a local
        Assert.Equal(47900, found[0].Endpoint.Port);
    }

    [Fact]
    public void Unusable_addresses_never_reach_the_invite()
    {
        var found = CandidateGatherer.Gather([
            L("127.0.0.1", "lo"), L("169.254.9.9"), L("fe80::1"), L("::1"), L("ff02::1"),
            L("2002:c000:204::1"), L("2001:0:1:2::3"), L("2001:db8::1"),         // 6to4, Teredo, documentação
            L("192.168.1.5", up: false),                                          // interface desligada
            L("10.0.0.2"),
        ], 47900);
        var only = Assert.Single(found);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.2"), 47900), only.Endpoint);
    }

    [Fact]
    public void Radmin_tailscale_and_the_own_virtual_prefix_are_left_out()
    {
        var found = CandidateGatherer.Gather([
            L("26.10.20.30", "Radmin VPN"),           // 26/8 não é "privado": não pode virar IPv4 público
            L("100.101.102.103", "Tailscale"),
            L("10.77.3.1", "ScreenFlow"),              // o próprio adaptador virtual
            L("192.168.0.10"),
        ], 47900, ownPrefix: new Ipv4Prefix(0x0A4D0300, 24));
        Assert.Equal([new IPEndPoint(IPAddress.Parse("192.168.0.10"), 47900)], found.Select(c => c.Endpoint).ToArray());
    }

    [Fact]
    public void Temporary_ipv6_is_only_a_fallback()
    {
        var both = CandidateGatherer.Gather([L("2804:14d:1:2::5"), L("2804:14d:1:2:aaaa:bbbb:cccc:dddd", temp: true)], 47900);
        Assert.Equal(IPAddress.Parse("2804:14d:1:2::5"), Assert.Single(both).Endpoint.Address);

        var onlyTemp = CandidateGatherer.Gather([L("2804:14d:1:2:aaaa:bbbb:cccc:dddd", temp: true)], 47900);
        Assert.Single(onlyTemp);
    }

    [Fact]
    public void Upnp_mapping_must_be_a_public_address_and_lan_can_be_turned_off()
    {
        var privateMapped = CandidateGatherer.Gather([], 47900, mappedByUpnp: new IPEndPoint(IPAddress.Parse("192.168.0.1"), 5000));
        Assert.Empty(privateMapped);                                    // WAN privado = outro NAT, não é endereço de contato
        var cgnatMapped = CandidateGatherer.Gather([], 47900, mappedByUpnp: new IPEndPoint(IPAddress.Parse("100.72.1.1"), 5000));
        Assert.Empty(cgnatMapped);                                      // CGNAT: abrir porta aqui não adianta

        Assert.Empty(CandidateGatherer.Gather([L("192.168.0.10")], 47900, includeLan: false));
    }

    [Fact]
    public void The_public_address_typed_by_the_person_goes_before_the_lan_candidates()
    {
        var found = CandidateGatherer.Gather([L("192.168.0.10"), L("2804:14d:1:2::5")], 47900).Select(c => c.Endpoint).ToList();
        var withManual = CandidateGatherer.WithManualPublic(found, IPAddress.Parse("198.51.100.20"), 47900);
        Assert.Equal(
            ["[2804:14d:1:2::5]:47900", "198.51.100.20:47900", "192.168.0.10:47900"],
            withManual.Select(e => e.ToString()).ToArray());
        Assert.Equal("198.51.100.20:47900", CandidateGatherer.WithManualPublic([], IPAddress.Parse("198.51.100.20"), 47900).Single().ToString());
    }

    [Theory]
    [InlineData("192.168.1.1")]   // rede interna
    [InlineData("10.4.0.2")]
    [InlineData("100.72.1.1")]    // CGNAT: abrir porta aqui não adianta
    [InlineData("127.0.0.1")]
    [InlineData("169.254.3.3")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    public void A_private_cgnat_or_special_address_is_never_added_as_a_public_one(string address)
    {
        List<IPEndPoint> before = [new IPEndPoint(IPAddress.Parse("192.168.0.10"), 47900)];
        Assert.Equal(before, CandidateGatherer.WithManualPublic(before, IPAddress.Parse(address), 47900));
    }

    [Fact]
    public void The_typed_public_address_is_not_repeated_and_respects_the_cap_and_a_bad_port()
    {
        var known = new IPEndPoint(IPAddress.Parse("198.51.100.20"), 47900);
        Assert.Single(CandidateGatherer.WithManualPublic([known], IPAddress.Parse("198.51.100.20"), 47900));
        Assert.Empty(CandidateGatherer.WithManualPublic([], IPAddress.Parse("198.51.100.20"), 0));
        Assert.Empty(CandidateGatherer.WithManualPublic([], IPAddress.Parse("198.51.100.20"), 70000));
        Assert.Empty(CandidateGatherer.WithManualPublic([], null, 47900));

        var many = Enumerable.Range(1, 8).Select(i => new IPEndPoint(IPAddress.Parse($"192.168.0.{i}"), 47900)).ToList();
        var capped = CandidateGatherer.WithManualPublic(many, IPAddress.Parse("198.51.100.20"), 47900);
        Assert.Equal(Invite.MaxEndpoints, capped.Count);
        Assert.Equal("198.51.100.20:47900", capped[0].ToString());   // o endereço da pessoa tem prioridade sobre os de rede local que sobram
    }

    [Fact]
    public void Result_is_deduplicated_capped_and_rejects_a_bad_port()
    {
        var many = Enumerable.Range(1, 30).Select(i => L($"192.168.0.{i}")).Append(L("192.168.0.1")).ToList();
        var found = CandidateGatherer.Gather(many, 47900);
        Assert.Equal(Invite.MaxEndpoints, found.Count);
        Assert.Equal(found.Count, found.Select(c => c.Endpoint).Distinct().Count());
        Assert.Empty(CandidateGatherer.Gather(many, 0));
        Assert.Empty(CandidateGatherer.Gather(many, 70000));
    }

    [Fact]
    public void Enumerating_this_machine_never_throws()
    {
        var local = CandidateGatherer.EnumerateLocal();
        Assert.NotNull(local);
        _ = CandidateGatherer.Gather(local, 47900);
    }
}
