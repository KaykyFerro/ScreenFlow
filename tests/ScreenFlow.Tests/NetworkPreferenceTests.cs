using ScreenFlow.Core.Network;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

public class NetworkPreferenceTests
{
    private sealed record Option(string Name, NetworkKind Kind);

    private static readonly IReadOnlyList<Option> All =
    [
        new("lan", NetworkKind.Local), new("ts", NetworkKind.Tailscale), new("rd", NetworkKind.Radmin), new("x", NetworkKind.Other),
    ];

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("Radmin", "radmin")]
    [InlineData(" TAILSCALE ", "tailscale")]
    [InlineData("local", "local")]
    [InlineData("zerotier", "auto")]
    public void Clean_KeepsOnlyKnownValues(string? input, string expected) => Assert.Equal(expected, NetworkPreference.Clean(input));

    [Fact]
    public void Auto_PrefersTailscaleThenRadminThenLocal()
    {
        // (1.7.3) Tailscale primeiro; o Radmin VPN só quando o Tailscale não está ligado.
        Assert.Equal("ts", NetworkPreference.Pick("auto", All, o => o.Kind)!.Name);
        Assert.Equal("rd", NetworkPreference.Pick("auto", All.Where(o => o.Name != "ts").ToList(), o => o.Kind)!.Name);
        Assert.Equal("lan", NetworkPreference.Pick("auto", All.Where(o => o.Kind is NetworkKind.Local or NetworkKind.Other).ToList(), o => o.Kind)!.Name);
        Assert.Equal("x", NetworkPreference.Pick("auto", All.Where(o => o.Kind == NetworkKind.Other).ToList(), o => o.Kind)!.Name);
    }

    [Theory]
    [InlineData("tailscale", "ts")]
    [InlineData("local", "lan")]
    [InlineData("radmin", "rd")]
    public void Chosen_WinsWhenItIsUp(string preference, string expected)
        => Assert.Equal(expected, NetworkPreference.Pick(preference, All, o => o.Kind)!.Name);

    [Fact]
    public void Chosen_FallsBackToAutoWhenItIsNotUp()
    {
        var withoutTailscale = All.Where(o => o.Kind != NetworkKind.Tailscale).ToList();
        Assert.Equal("rd", NetworkPreference.Pick("tailscale", withoutTailscale, o => o.Kind)!.Name);
        var withoutRadmin = All.Where(o => o.Kind != NetworkKind.Radmin).ToList();
        Assert.Equal("ts", NetworkPreference.Pick("radmin", withoutRadmin, o => o.Kind)!.Name);
    }

    [Fact]
    public void Rank_PutsTailscaleBeforeRadmin()
    {
        Assert.True(NetworkPreference.Rank(NetworkKind.Tailscale) < NetworkPreference.Rank(NetworkKind.Radmin));
        Assert.True(NetworkPreference.Rank(NetworkKind.Radmin) < NetworkPreference.Rank(NetworkKind.Local));
        Assert.True(NetworkPreference.Rank(NetworkKind.Local) < NetworkPreference.Rank(NetworkKind.Other));
    }

    [Fact]
    public void Candidates_TryTailscaleBeforeRadminWhenBothAreUp()
    {
        IReadOnlyList<LocalNetworkAddress> local =
        [
            new("Radmin VPN", System.Net.IPAddress.Parse("26.5.5.5"), NetworkKind.Radmin, true),
            new("Tailscale", System.Net.IPAddress.Parse("100.70.0.1"), NetworkKind.Tailscale, true),
        ];
        var host = new[] { System.Net.IPAddress.Parse("26.10.20.30"), System.Net.IPAddress.Parse("100.64.1.2") };
        Assert.Equal(["100.64.1.2", "26.10.20.30"], ConnectionCandidates.Order(host, local).Select(a => a.ToString()));
    }

    [Fact]
    public void RoomPeer_MovesToTailscaleRightAwayAndStaysThere()
    {
        var table = new ScreenFlow.Core.Room.RoomPeerTable();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var radmin = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("26.10.20.30"), 47802);
        var tailscale = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("100.64.1.2"), 47802);
        var lan = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("192.168.0.9"), 47802);
        table.Update(id, new ScreenFlow.Core.Room.RoomPresence("PC", "1.7.3", ScreenFlow.Core.Room.PresenceFlags.None), radmin, now);
        // O mesmo PC chega pelo Tailscale: troca na hora (sem esperar o Radmin ficar quieto).
        Assert.Equal(tailscale, table.Touch(id, tailscale, now.AddMilliseconds(100))!.EndPoint);
        // Pacotes pelo Radmin não puxam de volta enquanto o Tailscale responde.
        Assert.Equal(tailscale, table.Touch(id, radmin, now.AddSeconds(1))!.EndPoint);
        Assert.Equal(tailscale, table.Touch(id, tailscale, now.AddSeconds(2))!.EndPoint);
        // Uma rede local não passa na frente de um caminho que está respondendo (continua como antes).
        Assert.Equal(tailscale, table.Touch(id, lan, now.AddSeconds(3))!.EndPoint);
        // O Tailscale parou: depois de 5 s, o Radmin volta a valer.
        Assert.Equal(radmin, table.Touch(id, radmin, now.AddSeconds(8))!.EndPoint);
    }

    [Fact]
    public void NoOptions_GivesNull() => Assert.Null(NetworkPreference.Pick("radmin", new List<Option>(), o => o.Kind));

    [Fact]
    public void Settings_DefaultsAndRoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"screenflow-net-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            Assert.True(store.Current.LiveOverlay);
            Assert.False(store.Current.SingleWindow);
            Assert.Equal("auto", store.Current.PreferredNetwork);
            store.Current.SingleWindow = true;
            store.Current.LiveOverlay = false;
            store.Current.PreferredNetwork = "tailscale";
            store.Save();
            var loaded = new SettingsStore(path);
            Assert.True(loaded.Current.SingleWindow);
            Assert.False(loaded.Current.LiveOverlay);
            Assert.Equal("tailscale", loaded.Current.PreferredNetwork);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
