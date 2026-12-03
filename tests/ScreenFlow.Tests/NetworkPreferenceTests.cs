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
    public void Auto_PrefersRadminThenTailscaleThenLocal()
    {
        Assert.Equal("rd", NetworkPreference.Pick("auto", All, o => o.Kind)!.Name);
        Assert.Equal("ts", NetworkPreference.Pick("auto", All.Where(o => o.Name != "rd").ToList(), o => o.Kind)!.Name);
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
