using ScreenFlow.Core;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.3) Transmitir todos os monitores numa imagem só: a conta da área, da escala e do mouse remoto.</summary>
public class MonitorLayoutTests
{
    private static DisplayMonitor Monitor(string name, int x, int y, int width, int height, bool primary = false, int hz = 60)
        => new(name, name, width, height, hz, primary, x, y);

    private static readonly DisplayMonitor Main = Monitor(@"\\.\DISPLAY1", 0, 0, 1920, 1080, primary: true, hz: 144);
    private static readonly DisplayMonitor Left = Monitor(@"\\.\DISPLAY2", -1920, 0, 1920, 1080);
    private static readonly DisplayMonitor Above = Monitor(@"\\.\DISPLAY3", 0, -1080, 1920, 1080);

    [Fact]
    public void OneMonitorIsNotWorthCombining()
    {
        Assert.False(MonitorLayout.CanCombine([Main]));
        Assert.True(MonitorLayout.CanCombine([Main, Left]));
        Assert.Null(MonitorLayout.Find([Main], MonitorLayout.AllId));
    }

    [Fact]
    public void BoundingBoxFollowsWhereWindowsPutsTheMonitors()
    {
        // Um monitor à esquerda do principal tem X negativo no Windows.
        Assert.Equal((-1920, 0, 3840, 1080), MonitorLayout.BoundingBox([Main, Left]));
        Assert.Equal((-1920, -1080, 3840, 2160), MonitorLayout.BoundingBox([Main, Left, Above]));
    }

    [Fact]
    public void OffsetsPlaceEachMonitorInsideTheCombinedImage()
    {
        var all = new[] { Main, Left, Above };
        Assert.Equal((1920, 1080), MonitorLayout.OffsetOf(Main, all));
        Assert.Equal((0, 1080), MonitorLayout.OffsetOf(Left, all));
        Assert.Equal((1920, 0), MonitorLayout.OffsetOf(Above, all));
    }

    [Fact]
    public void UnevenMonitorsLeaveTheRestBlackAndKeepSizesEven()
    {
        var small = Monitor("small", 1920, 0, 1281, 721);
        var (x, y, width, height) = MonitorLayout.BoundingBox([Main, small]);
        Assert.Equal((0, 0), (x, y));
        Assert.Equal(0, width % 2);
        Assert.Equal(0, height % 2);
        Assert.True(width >= 1920 + 1281 && height >= 1080);
    }

    [Fact]
    public void CombinedMonitorCoversEverythingAndNeverLooksLikeARealOne()
    {
        var combined = MonitorLayout.Combine([Main, Left]);
        Assert.True(MonitorLayout.IsAll(combined.DeviceName));
        Assert.Equal((3840, 1080, -1920, 0), (combined.Width, combined.Height, combined.X, combined.Y));
        Assert.Equal(144, combined.RefreshRateHz);
        Assert.False(combined.IsPrimary);
        Assert.Equal(combined, MonitorLayout.Find([Main, Left], MonitorLayout.AllId));
        Assert.Equal(Left, MonitorLayout.Find([Main, Left], Left.DeviceName));

        var target = CaptureTarget.AllMonitors([Main, Left]);
        Assert.Equal(CaptureKind.Monitor, target.Kind);
        Assert.Equal((3840, 1080), (target.Width, target.Height));
        Assert.Contains("2", target.Label);
    }

    [Fact]
    public void TwoSideBySideScreensKeepTheChosenQualityBudgetInsteadOfShrinkingToHalfHeight()
    {
        // A caixa de 1080p deixava 3840×1080 em 1920×540; o orçamento de pixels dá uma imagem bem mais alta.
        Assert.Equal((1920, 540), Resolution.P1080.FitTo(3840, 1080));
        var (w, h) = Resolution.P1080.FitToPixels(3840, 1080);
        Assert.True(h > 700, $"{w}x{h}");
        Assert.True((long)w * h <= Resolution.P1080.Pixels);
        Assert.True((long)w * h > Resolution.P1080.Pixels * 0.95);
        Assert.Equal(0, w % 2);
        Assert.Equal(0, h % 2);
        Assert.Equal(3840 / 1080.0, w / (double)h, 1); // dimensões pares mexem na 3ª casa
    }

    [Fact]
    public void FitToPixelsNeverUpscalesAndNeverPassesTheEncoderWidthLimit()
    {
        Assert.Equal((1280, 720), Resolution.P2160.FitToPixels(1280, 720));
        var (w, h) = Resolution.P2160.FitToPixels(11520, 2160); // três 4K lado a lado
        Assert.True(w <= Resolution.MaxEncodeWidth, $"{w}x{h}");
        Assert.True(h >= 2);
        Assert.Equal((Resolution.P1080.Width, Resolution.P1080.Height), Resolution.P1080.FitToPixels(0, 0));
    }

    [Fact]
    public void RemoteMouseOnTheCombinedImageLandsOnTheRightScreen()
    {
        var all = new[] { Main, Left };
        var combined = MonitorLayout.Combine(all);
        var virtualScreen = new ScreenRect(-1920, 0, 3840, 1080);
        var area = new RemoteInputArea(new ScreenRect(combined.X, combined.Y, combined.Width, combined.Height), virtualScreen);

        var farRight = area.Map(65535, 32768)!.Value;   // canto direito da imagem = monitor principal
        Assert.True(area.ToPixels(farRight.X, farRight.Y).X >= 1900);
        var farLeft = area.Map(0, 32768)!.Value;        // canto esquerdo = o monitor à esquerda (X negativo)
        Assert.True(area.ToPixels(farLeft.X, farLeft.Y).X <= -1900);
        var middle = area.Map(32768, 32768)!.Value;     // o meio da imagem é a divisa dos dois
        Assert.InRange(area.ToPixels(middle.X, middle.Y).X, -40, 40);
    }
}
