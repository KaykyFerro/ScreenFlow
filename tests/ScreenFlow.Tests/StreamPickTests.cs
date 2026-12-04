using ScreenFlow.Core;
using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

public class StreamPickTests
{
    private static readonly MutedApp Spotify = new("spotify.exe", "Spotify");
    private static readonly MutedApp Chrome = new("chrome.exe", "Google Chrome");
    private static readonly MutedApp Game = new("valorant.exe", "Valorant");

    [Fact]
    public void DefaultSound_WindowGetsOnlyItsAppSound()
    {
        var sound = StreamPicks.DefaultSound(CaptureKind.Window, @"C:\Games\VALORANT.exe", [Spotify, Game], perAppSupported: true, soundWanted: true);
        Assert.Equal(StreamSound.App(Game), sound);
        Assert.Equal("Só o som de Valorant", sound.Label);
    }

    [Fact]
    public void DefaultSound_FallsBackToThePc()
    {
        // Monitor, app sem som na lista, Windows sem separação por app: o som do PC.
        Assert.Equal(StreamSound.WholePc, StreamPicks.DefaultSound(CaptureKind.Monitor, null, [Spotify], true, true));
        Assert.Equal(StreamSound.WholePc, StreamPicks.DefaultSound(CaptureKind.Window, "notepad.exe", [Spotify], true, true));
        Assert.Equal(StreamSound.WholePc, StreamPicks.DefaultSound(CaptureKind.Window, "spotify.exe", [Spotify], perAppSupported: false, true));
        Assert.Equal(StreamSound.WholePc, StreamPicks.DefaultSound(CaptureKind.Window, null, [Spotify], true, true));
    }

    [Fact]
    public void DefaultSound_KeepsSoundOff()
        => Assert.Equal(StreamSound.Off, StreamPicks.DefaultSound(CaptureKind.Window, "spotify.exe", [Spotify], true, soundWanted: false));

    [Fact]
    public void SoundOptions_OffPcThenAppsPlayingFirstWithoutRepeats()
    {
        var options = StreamPicks.SoundOptions([(Chrome, false), (Spotify, true), (Game, false), (Spotify, false)], perAppSupported: true, allowOff: true);
        Assert.Equal(["Sem som", "Som do PC (sem a voz da chamada)", "Só o som de Spotify", "Só o som de Google Chrome", "Só o som de Valorant"], options.Select(o => o.Label));
    }

    [Fact]
    public void SoundOptions_PartyHasNoOffAndOldWindowsHasNoApps()
    {
        Assert.DoesNotContain(StreamSound.Off, StreamPicks.SoundOptions([(Spotify, true)], true, allowOff: false));
        Assert.Equal([StreamSound.Off, StreamSound.WholePc], StreamPicks.SoundOptions([(Spotify, true)], perAppSupported: false, allowOff: true));
    }
}
