using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>Status, atividade, atalhos globais e avisos (1.7.0).</summary>
public class PresenceTests
{
    private static readonly Guid Me = Guid.Parse("8a3f0c1e-2b4d-4e6f-9a1b-3c5d7e9f1a2b");

    private static RoomPresence RoundTrip(RoomPresence presence)
    {
        Assert.True(RoomPacket.TryReadPresence(RoomPacket.Body(RoomPacket.Presence(Me, presence)), out var read));
        return read;
    }

    [Fact]
    public void CustomStatusTravelsAndIsCleaned()
    {
        var read = RoundTrip(new RoomPresence("Kayky", "1.7.0", PresenceFlags.Channels, CustomStatus: "🎮 jogando\n até tarde\u202E"));
        Assert.Equal("🎮 jogando até tarde", read.CustomStatus);
        Assert.Null(RoundTrip(new RoomPresence("Kayky", "1.7.0", PresenceFlags.Channels)).CustomStatus);
    }

    [Fact]
    public void CustomStatusIsCutWithoutBreakingAnEmoji()
    {
        var clean = UserStatuses.CleanCustom(new string('a', 39) + "😀😀");
        Assert.True(clean.Length <= UserStatuses.MaxCustomLength);
        Assert.False(char.IsHighSurrogate(clean[^1]));
        Assert.Equal(string.Empty, UserStatuses.CleanCustom("  \u202E \n"));
    }

    [Fact]
    public void CustomStatusWithBadUtf8IsIgnored()
    {
        var packet = RoomPacket.Presence(Me, new RoomPresence("Kayky", "1.7.0", PresenceFlags.Channels, CustomStatus: "abc"));
        var bad = packet.Concat(new byte[] { 10, 2, 0xC3, 0x28 }).ToArray();
        Assert.True(RoomPacket.TryReadPresence(RoomPacket.Body(bad), out var read));
        Assert.Equal("abc", read.CustomStatus);
    }

    [Theory]
    [InlineData(ChannelNotifyMode.All, false, true)]
    [InlineData(ChannelNotifyMode.All, true, true)]
    [InlineData(ChannelNotifyMode.MentionsOnly, false, false)]
    [InlineData(ChannelNotifyMode.MentionsOnly, true, true)]
    [InlineData(ChannelNotifyMode.Muted, false, false)]
    [InlineData(ChannelNotifyMode.Muted, true, false)]
    public void ChannelNotifyModesDecideWhatCounts(ChannelNotifyMode mode, bool mentionsMe, bool counts)
        => Assert.Equal(counts, ChannelNotifications.Counts(mode, mentionsMe));

    [Fact]
    public void ChannelNotifyChoicesAreKeyedAndNormalized()
    {
        var server = Guid.NewGuid();
        Assert.Equal($"{server:N}|geral", ChannelNotifications.Key(server, " Geral "));
        Assert.Equal("rede|geral", ChannelNotifications.Key(null, "geral"));
        var map = new Dictionary<string, byte>
        {
            ["rede|geral"] = (byte)ChannelNotifyMode.Muted,
            ["rede|todas"] = (byte)ChannelNotifyMode.All,   // o normal não é guardado
            ["rede|lixo"] = 9,                               // modo que não existe
            ["sem-barra"] = (byte)ChannelNotifyMode.Muted,
            [new string('a', 200) + "|x"] = (byte)ChannelNotifyMode.Muted,
        };
        var clean = ChannelNotifications.Normalize(map);
        Assert.Single(clean);
        Assert.Equal(ChannelNotifyMode.Muted, ChannelNotifications.Get(clean, "rede|geral"));
        Assert.Equal(ChannelNotifyMode.All, ChannelNotifications.Get(clean, "rede|outro"));
        Assert.Equal(ChannelNotifyMode.All, ChannelNotifications.Get(null, "rede|geral"));
        var many = Enumerable.Range(0, 2000).ToDictionary(n => $"rede|c{n}", _ => (byte)ChannelNotifyMode.MentionsOnly);
        Assert.Equal(ChannelNotifications.MaxEntries, ChannelNotifications.Normalize(many).Count);
    }

    [Fact]
    public void SettingsNormalizeDropsBadChannelChoices()
    {
        var settings = new AppSettings { ChannelNotifications = new Dictionary<string, byte> { ["rede|a"] = 2, ["x"] = 2 } };
        settings.Normalize();
        Assert.Equal(["rede|a"], settings.ChannelNotifications.Keys);
    }

    [Theory]
    [InlineData(UserStatus.Available)]
    [InlineData(UserStatus.Idle)]
    [InlineData(UserStatus.DoNotDisturb)]
    [InlineData(UserStatus.Invisible)]
    public void StatusAndActivityTravelInThePresence(UserStatus status)
    {
        var read = RoundTrip(new RoomPresence("Kayky", "1.7.0", PresenceFlags.Channels, Status: status, Activity: "Minecraft"));
        Assert.Equal(status, read.Status);
        Assert.Equal("Minecraft", read.Activity);
    }

    [Fact]
    public void PresenceWithoutTheNewFieldsIsAvailableAndHasNoActivity()
    {
        var read = RoundTrip(new RoomPresence("Kayky", "1.6.4", PresenceFlags.Channels));
        Assert.Equal(UserStatus.Available, read.Status);
        Assert.Null(read.Activity);
    }

    [Fact]
    public void ActivityIsCleanedAndCut()
    {
        var read = RoundTrip(new RoomPresence("Ana", "1.7.0", PresenceFlags.None, Activity: "  Jogo\u0007  muito   \n longo " + new string('x', 200)));
        Assert.NotNull(read.Activity);
        Assert.True(read.Activity!.Length <= RoomPacket.MaxNameLength);
        Assert.DoesNotContain('\u0007', read.Activity);
        Assert.DoesNotContain("  ", read.Activity);
    }

    [Fact]
    public void UnknownStatusByteBecomesAvailable()
    {
        Assert.Equal(UserStatus.Available, UserStatuses.FromByte(77));
        Assert.Equal(UserStatus.DoNotDisturb, UserStatuses.FromByte(2));
    }

    [Fact]
    public void StatusAndOtherFieldsCoexistWithChannelsAndAvatar()
    {
        var channels = new ValueList<RoomChannel>([new RoomChannel(RoomChannelKind.Text, "pedidos"), new RoomChannel(RoomChannelKind.Voice, "Sala 1")]);
        var read = RoundTrip(new RoomPresence("Luna", "1.7.0", PresenceFlags.Channels, Channels: channels, Status: UserStatus.Idle, Activity: "Valorant"));
        Assert.Equal(UserStatus.Idle, read.Status);
        Assert.Equal(2, read.CreatedChannels.Count);
    }

    [Fact]
    public void PresenceChangeOfStatusIsADifferentPresence()
    {
        var a = new RoomPresence("Ana", "1.7.0", PresenceFlags.None);
        Assert.NotEqual(a, a with { Status = UserStatus.DoNotDisturb });
        Assert.NotEqual(a, a with { Activity = "Fortnite" });
    }

    [Fact]
    public void StatusSummaryTextsAreInPortuguese()
    {
        Assert.Equal("Disponível", UserStatuses.Label(UserStatus.Available));
        Assert.Equal("Ausente", UserStatuses.Label(UserStatus.Idle));
        Assert.Equal("Não perturbar", UserStatuses.Label(UserStatus.DoNotDisturb));
        Assert.Equal("Invisível", UserStatuses.Label(UserStatus.Invisible));
        Assert.Equal("Offline", UserStatuses.Summary(UserStatus.Invisible, "Minecraft"));
        Assert.Equal("Minecraft", UserStatuses.Summary(UserStatus.Available, " Minecraft "));
        Assert.Equal("Ausente · Chrome", UserStatuses.Summary(UserStatus.Idle, "Chrome"));
        Assert.False(UserStatuses.AppearsOnline(UserStatus.Invisible));
        Assert.True(UserStatuses.AppearsOnline(UserStatus.DoNotDisturb));
    }

    [Fact]
    public void OnlyAvailableBecomesIdleByItself()
    {
        var long_ = TimeSpan.FromMinutes(30);
        Assert.Equal(UserStatus.Idle, PresenceRules.Effective(UserStatus.Available, long_, 10, busy: false));
        Assert.Equal(UserStatus.Available, PresenceRules.Effective(UserStatus.Available, TimeSpan.FromMinutes(3), 10, busy: false));
        Assert.Equal(UserStatus.DoNotDisturb, PresenceRules.Effective(UserStatus.DoNotDisturb, long_, 10, busy: false));
        Assert.Equal(UserStatus.Invisible, PresenceRules.Effective(UserStatus.Invisible, long_, 10, busy: false));
        // Na voz ou transmitindo, parado no teclado não é ausente; com a opção em 0, nunca é.
        Assert.Equal(UserStatus.Available, PresenceRules.Effective(UserStatus.Available, long_, 10, busy: true));
        Assert.Equal(UserStatus.Available, PresenceRules.Effective(UserStatus.Available, long_, 0, busy: false));
        Assert.Equal(UserStatus.Idle, PresenceRules.Effective(UserStatus.Available, TimeSpan.FromMinutes(10), 10, busy: false));
    }

    [Fact]
    public void IdleMinutesAreLimited()
    {
        Assert.Equal(0, PresenceRules.CleanIdleMinutes(-5));
        Assert.Equal(0, PresenceRules.CleanIdleMinutes(0));
        Assert.Equal(1, PresenceRules.CleanIdleMinutes(1));
        Assert.Equal(PresenceRules.MaxIdleMinutes, PresenceRules.CleanIdleMinutes(99999));
    }

    [Fact]
    public void ActivityIsHiddenWhenInvisibleOrDisabled()
    {
        Assert.Equal("Minecraft", PresenceRules.PublishedActivity(true, UserStatus.Available, "Minecraft"));
        Assert.Equal("Minecraft", PresenceRules.PublishedActivity(true, UserStatus.DoNotDisturb, "Minecraft"));
        Assert.Null(PresenceRules.PublishedActivity(false, UserStatus.Available, "Minecraft"));
        Assert.Null(PresenceRules.PublishedActivity(true, UserStatus.Invisible, "Minecraft"));
        Assert.Null(PresenceRules.PublishedActivity(true, UserStatus.Available, "  "));
        Assert.Null(PresenceRules.PublishedActivity(true, UserStatus.Available, null));
    }

    [Theory]
    [InlineData("explorer.exe")]
    [InlineData("C:\\Windows\\ShellExperienceHost.exe")]
    [InlineData("ScreenFlow.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void ShellAndOwnAppAreNotActivities(string? exe)
    {
        Assert.True(ActivityNames.IsIgnored(exe));
        Assert.Equal(string.Empty, ActivityNames.Friendly(exe, "Qualquer", "Qualquer"));
    }

    [Fact]
    public void ActivityNameUsesProductThenDescriptionThenFileName()
    {
        Assert.Equal("Minecraft Launcher", ActivityNames.Friendly("javaw.exe", "Minecraft Launcher", "Java"));
        Assert.Equal("Java Platform", ActivityNames.Friendly("javaw.exe", "  ", "Java Platform"));
        Assert.Equal("valorant", ActivityNames.Friendly(@"D:\Games\valorant.exe", null, null));
        Assert.Equal(string.Empty, ActivityNames.Friendly("   ", null, null));
        Assert.True(ActivityNames.Friendly("a.exe", new string('Z', 300), null).Length <= ActivityNames.MaxLength);
    }

    [Theory]
    [InlineData("Ctrl+Shift+M", "Ctrl+Shift+M")]
    [InlineData("shift+ctrl+m", "Ctrl+Shift+M")]
    [InlineData("alt + F9", "Alt+F9")]
    [InlineData("Win+Ctrl+Space", "Ctrl+Win+Space")]
    [InlineData("Ctrl+OemTilde", "Ctrl+OemTilde")]
    public void HotkeysParseAndNormalize(string text, string expected)
    {
        Assert.True(HotkeySpec.TryParse(text, out var spec));
        Assert.Equal(expected, spec.ToString());
        Assert.Equal(expected, HotkeySpec.Clean(text));
    }

    [Theory]
    [InlineData("M")]
    [InlineData("F8")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Ctrl+M")]
    [InlineData("Ctrl+M+K")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+Ç")]
    [InlineData("Ctrl+Banana")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidHotkeysAreRejected(string? text)
    {
        Assert.False(HotkeySpec.TryParse(text, out _));
        Assert.Equal(string.Empty, HotkeySpec.Clean(text));
    }

    [Fact]
    public void DoNotDisturbSilencesEverything()
    {
        foreach (var source in Enum.GetValues<NoticeSource>().Where(s => !NotificationPolicy.IsCritical(s)))
            Assert.Equal(NoticeDecision.None, NotificationPolicy.Decide(source, UserStatus.DoNotDisturb, true, true, true, true));
    }

    [Fact]
    public void NotificationTogglesAreRespected()
    {
        Assert.Equal(new NoticeDecision(true, true), NotificationPolicy.Decide(NoticeSource.DirectMessage, UserStatus.Available, true, false, false, true));
        Assert.Equal(new NoticeDecision(true, false), NotificationPolicy.Decide(NoticeSource.ChannelMessage, UserStatus.Available, true, false, false, true));
        Assert.Equal(new NoticeDecision(false, false), NotificationPolicy.Decide(NoticeSource.ChannelMessage, UserStatus.Available, true, false, false, false));
        Assert.Equal(new NoticeDecision(false, true), NotificationPolicy.Decide(NoticeSource.PersonLive, UserStatus.Idle, false, false, true, true));
        // Invisível e Ausente ainda recebem aviso: só Não perturbar silencia.
        Assert.True(NotificationPolicy.Decide(NoticeSource.DirectMessage, UserStatus.Invisible, true, true, true, true).Toast);
    }

    [Fact]
    public void SettingsKeepDefaultsAndCleanBadValues()
    {
        var defaults = new AppSettings();
        Assert.Equal(UserStatus.Available, defaults.Status);
        Assert.True(defaults.ShowActivity);
        Assert.False(defaults.GlobalHotkeys);
        Assert.Equal(PresenceRules.DefaultIdleMinutes, defaults.AutoIdleMinutes);
        var bad = new AppSettings { Status = (UserStatus)99, AutoIdleMinutes = 100000, MuteHotkey = "M", DeafenHotkey = "shift+ctrl+d", DoNotDisturbHotkey = "lixo", BroadcastHotkey = "Ctrl+alt+b" };
        bad.Normalize();
        Assert.Equal(UserStatus.Available, bad.Status);
        Assert.Equal(PresenceRules.MaxIdleMinutes, bad.AutoIdleMinutes);
        Assert.Equal(string.Empty, bad.MuteHotkey);
        Assert.Equal("Ctrl+Shift+D", bad.DeafenHotkey);
        Assert.Equal(string.Empty, bad.DoNotDisturbHotkey);
        Assert.Equal("Ctrl+Alt+B", bad.BroadcastHotkey);
        Assert.Equal(string.Empty, defaults.BroadcastHotkey);
    }
}
