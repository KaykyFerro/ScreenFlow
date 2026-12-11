using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.3) Três saídas de som independentes: voz da chamada, avisos e transmissões.</summary>
public class AudioOutputSettingsTests
{
    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"screenflow-audio-{Guid.NewGuid():N}.json");

    [Fact]
    public void DefaultsKeepTheOldBehaviour()
    {
        var settings = new AppSettings { SpeakerId = "fone" };
        Assert.Equal("fone", settings.ResolveNotificationSpeaker()); // os avisos seguiam a voz
        Assert.Null(settings.ResolveStreamSpeaker());                // as transmissões sempre foram na padrão
    }

    [Fact]
    public void EachOutputCanBeADifferentDevice()
    {
        var settings = new AppSettings { SpeakerId = "fone", NotificationSpeakerId = "caixa", StreamSpeakerId = "tv" };
        Assert.Equal("caixa", settings.ResolveNotificationSpeaker());
        Assert.Equal("tv", settings.ResolveStreamSpeaker());
    }

    [Fact]
    public void FollowVoiceAndWindowsDefaultAreDifferentChoices()
    {
        var settings = new AppSettings { SpeakerId = "fone", NotificationSpeakerId = null, StreamSpeakerId = AppSettings.SameAsVoice };
        Assert.Null(settings.ResolveNotificationSpeaker());          // padrão do Windows
        Assert.Equal("fone", settings.ResolveStreamSpeaker());       // a mesma da voz
        settings.SpeakerId = null;
        Assert.Null(settings.ResolveStreamSpeaker());                // voz na padrão: a das transmissões também
    }

    [Fact]
    public void NormalizeCleansBlanksAndNeverLetsTheVoiceFollowItself()
    {
        var settings = new AppSettings { SpeakerId = AppSettings.SameAsVoice, NotificationSpeakerId = "  ", StreamSpeakerId = "" };
        settings.Normalize();
        Assert.Null(settings.SpeakerId);
        Assert.Null(settings.NotificationSpeakerId);
        Assert.Null(settings.StreamSpeakerId);
    }

    [Fact]
    public void OldSettingsFileKeepsNotificationsOnTheVoiceDevice_AndChoicesSurviveReload()
    {
        var path = TempFile();
        try
        {
            File.WriteAllText(path, """{ "SpeakerId": "fone" }""");
            var store = new SettingsStore(path);
            Assert.Equal("fone", store.Current.ResolveNotificationSpeaker());
            Assert.Null(store.Current.ResolveStreamSpeaker());

            store.Current.NotificationSpeakerId = null;
            store.Current.StreamSpeakerId = "tv";
            store.Save();
            var again = new SettingsStore(path);
            Assert.Null(again.Current.NotificationSpeakerId);   // "padrão do Windows" não volta a seguir a voz
            Assert.Equal("tv", again.Current.ResolveStreamSpeaker());
        }
        finally { File.Delete(path); }
    }
}

public class KlipyBuiltInKeyTests
{
    [Fact]
    public void BuiltInKeyIsUsableAndNeverChangesTheUrlPath()
    {
        Assert.True(ScreenFlow.Core.Chat.KlipyApi.IsValidKey(ScreenFlow.Core.Chat.KlipyApi.BuiltInKey));
        var uri = ScreenFlow.Core.Chat.KlipyApi.SearchUri(ScreenFlow.Core.Chat.KlipyApi.BuiltInKey, ScreenFlow.Core.Chat.KlipyKind.Gifs, "gato", 1, "cliente", "BR");
        Assert.StartsWith(ScreenFlow.Core.Chat.KlipyApi.BaseUrl, uri.AbsoluteUri);
        Assert.Contains(ScreenFlow.Core.Chat.KlipyApi.BuiltInKey, uri.AbsolutePath);
    }
}
