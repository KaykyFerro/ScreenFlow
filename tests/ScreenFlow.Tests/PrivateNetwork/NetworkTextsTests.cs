using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public sealed class NetworkTextsTests
{
    [Theory]
    [InlineData(PathKind.RelayIpv4)]
    [InlineData(PathKind.RelayIpv6)]
    public void Relay_is_never_described_as_direct(PathKind path)
    {
        var text = NetworkTexts.Path(path);
        Assert.Contains("relay", text);
        Assert.Contains("não é direto", text);
        Assert.False(NetworkTexts.IsDirect(path));
        Assert.True(NetworkTexts.IsRelay(path));
    }

    [Fact]
    public void Unconfirmed_path_says_so()
        => Assert.Equal("sem caminho confirmado", NetworkTexts.Path(PathKind.None));

    [Fact]
    public void Cgnat_mapping_is_confirmed_but_explained_as_unreachable()
    {
        var view = PortMappingView.From(new PortMappingStatus(MappingProtocol.Upnp, true, true, IPAddress.Parse("100.72.1.2"), 47820, WanKind.Shared, 3600, null), false);
        var text = NetworkTexts.PortMapping(47820, view);
        Assert.Contains("CGNAT", text);
        Assert.Contains("ninguém de fora chega", text);
        Assert.DoesNotContain("aberta", text);
    }

    [Fact]
    public void Public_mapping_does_not_claim_reachability()
    {
        var view = PortMappingView.From(new PortMappingStatus(MappingProtocol.Pcp, true, true, IPAddress.Parse("203.0.113.7"), 50000, WanKind.Public, 7200, null), true);
        var text = NetworkTexts.PortMapping(47820, view);
        Assert.Contains("confirmada pelo roteador", text);
        Assert.Contains("não comprovado", text);
        Assert.Contains("50000", text);
    }

    [Fact]
    public void Requested_but_refused_is_not_confirmed()
    {
        var view = PortMappingView.From(new PortMappingStatus(MappingProtocol.NatPmp, true, false, null, 0, WanKind.Unknown, 0, "O roteador recusou o NAT-PMP."), false);
        Assert.Contains("NÃO confirmado", NetworkTexts.PortMapping(47820, view));
        Assert.Contains("não pedido", NetworkTexts.PortMapping(47820, null));
    }

    [Fact]
    public void Mapping_view_masks_the_address_and_survives_the_control_channel()
    {
        var view = PortMappingView.From(new PortMappingStatus(MappingProtocol.Pcp, true, true, IPAddress.Parse("203.0.113.77"), 50000, WanKind.Public, 7200, null), false);
        Assert.DoesNotContain("203.0.113.77", view.ExternalMasked);
        var snapshot = NetworkSnapshot.Idle with
        {
            Mapping = view,
            P2P = new P2PView("sinal.exemplo", true, "ok", P2PStage.Connected, PathKind.RelayIpv4, NatBehavior.EndpointDependent, NatBehavior.Unknown,
                0, 0, 1, ["um problema"], 40, 2, 0.5),
        };
        var frame = ControlCodec.Frame(new ControlResponse { Ok = true, Snapshot = snapshot });
        using var stream = new MemoryStream(frame);
        var back = ControlCodec.ReadAsync<ControlResponse>(stream, CancellationToken.None).GetAwaiter().GetResult()!.Snapshot!;
        Assert.Equal(view, back.Mapping);
        Assert.Equal(PathKind.RelayIpv4, back.P2P!.Path);
        Assert.Equal(["um problema"], back.P2P.Problems);
    }

    [Theory]
    [InlineData("203.0.113.9", true)]
    [InlineData("2804:14c:5a:1::10", true)]
    [InlineData("26.12.34.56", false)]      // Radmin VPN
    [InlineData("100.101.102.103", false)]  // Tailscale / CGNAT
    [InlineData("fd7a:115c:a1e0::1", false)] // Tailscale IPv6 (ULA)
    [InlineData("192.168.1.20", false)]
    [InlineData("fe80::1", false)]
    public void Internet_address_excludes_lan_and_overlay_vpns(string address, bool expected)
        => Assert.Equal(expected, Connectivity.IsInternetAddress(IPAddress.Parse(address)));

    [Fact]
    public void Inbound_reach_is_only_proven_by_a_direct_peer_from_the_internet()
    {
        static MemberView M(PathKind path, bool internet) => new("m", "x", "f", PeerState.Online, "10.0.0.2", path, 10, null, 0, 0, MemberPermissions.ReachHost, internet);
        Assert.StartsWith("não comprovado: nenhum", NetworkTexts.InboundReach([]));
        Assert.Contains("mesma rede local", NetworkTexts.InboundReach([M(PathKind.Ipv4Direct, false)]));
        Assert.Contains("relay", NetworkTexts.InboundReach([M(PathKind.RelayIpv4, false)]));
        Assert.StartsWith("conexão direta de fora comprovada", NetworkTexts.InboundReach([M(PathKind.Ipv6Direct, true)]));
    }
}
