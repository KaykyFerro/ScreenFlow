using ScreenFlow.Core.Chat;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

public class ChatColumnsTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(0d, null)]
    [InlineData(-50d, null)]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(100d, ChatColumns.MinChannels)]
    [InlineData(300.4d, 300d)]
    [InlineData(9000d, ChatColumns.MaxChannels)]
    public void CleanChannels_StaysInsideTheLimits(double? input, double? expected) => Assert.Equal(expected, ChatColumns.CleanChannels(input));

    [Fact]
    public void CleanMembers_StaysInsideTheLimits()
    {
        Assert.Equal(ChatColumns.MinMembers, ChatColumns.CleanMembers(10));
        Assert.Equal(ChatColumns.MaxMembers, ChatColumns.CleanMembers(2000));
        Assert.Equal(310, ChatColumns.CleanMembers(310));
    }

    [Fact]
    public void Fit_KeepsWhatFits()
        => Assert.Equal((300d, 320d), ChatColumns.Fit(1600, 300, 320));

    [Fact]
    public void Fit_ShrinksMembersFirstThenChannels()
    {
        // 300 + 320 + 380 = 1000: faltam 100 numa área de 900. Os membros descem até 200 (120 de folga) e bastam.
        Assert.Equal((300d, 220d), ChatColumns.Fit(900, 300, 320));
        // Área de 700: membros no mínimo (200) e os canais descem o resto (até o mínimo).
        Assert.Equal((ChatColumns.MinChannels, ChatColumns.MinMembers), ChatColumns.Fit(700, 300, 320));
        // Sem membros: só os canais encolhem.
        Assert.Equal((220d, 0d), ChatColumns.Fit(600, 300, 0));
    }

    [Fact]
    public void Fit_IgnoresAreaNotMeasuredYet() => Assert.Equal((250d, 260d), ChatColumns.Fit(0, 250, 260));

    [Fact]
    public void Settings_RoundTripAndClean()
    {
        var path = Path.Combine(Path.GetTempPath(), $"screenflow-cols-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            Assert.Null(store.Current.ChatChannelsWidth);
            Assert.Null(store.Current.ChatMembersWidth);
            store.Current.ChatChannelsWidth = 5000;
            store.Current.ChatMembersWidth = 280;
            store.Save();
            var again = new SettingsStore(path);
            Assert.Equal(ChatColumns.MaxChannels, again.Current.ChatChannelsWidth);
            Assert.Equal(280, again.Current.ChatMembersWidth);
        }
        finally { File.Delete(path); }
    }
}
