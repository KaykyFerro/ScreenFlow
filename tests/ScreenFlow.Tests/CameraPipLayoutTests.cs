using ScreenFlow.Core.Media;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.5) A webcam do host no player: arrastar, redimensionar e nunca sair da tela.</summary>
public sealed class CameraPipLayoutTests
{
    [Fact]
    public void DefaultCornersMatchTheOldOnes()
    {
        Assert.Equal((1920 - 320 - 24, 24), CameraPipLayout.Place(1920, 1080, 320, 180, -1, -1, 0));
        Assert.Equal((1920 - 320 - 24, 1080 - 180 - 96), CameraPipLayout.Place(1920, 1080, 320, 180, -1, -1, 1));
        Assert.Equal((24, 1080 - 180 - 96), CameraPipLayout.Place(1920, 1080, 320, 180, -1, -1, 2));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(0.3, 0.8)]
    public void FractionsRoundTripAndStayInside(double fx, double fy)
    {
        var (x, y) = CameraPipLayout.Place(1280, 720, 300, 169, fx, fy, 0);
        Assert.InRange(x, 0, 1280 - 300);
        Assert.InRange(y, 0, 720 - 169);
        var (rx, ry) = CameraPipLayout.Fractions(1280, 720, 300, 169, x, y);
        Assert.Equal(fx, rx, 2);
        Assert.Equal(fy, ry, 2);
    }

    [Fact]
    public void PositionStaysInsideWhenThePlayerShrinks()
    {
        var (fx, fy) = CameraPipLayout.Fractions(1920, 1080, 320, 180, 1600, 900);
        var (x, y) = CameraPipLayout.Place(640, 360, 200, 113, fx, fy, 0);
        Assert.True(x + 200 <= 640 && y + 113 <= 360 && x >= 0 && y >= 0);
    }

    [Theory]
    [InlineData(1920, 1080, 0.0, 422)]    // automática: 22% (422), entre 200 e 440
    [InlineData(400, 300, 0.0, 200)]      // automática: no mínimo 200
    [InlineData(1920, 1080, 0.5, 960)]    // escolhida: 50% do player
    public void WidthFollowsTheChoice(double areaWidth, double areaHeight, double fraction, double expected)
        => Assert.Equal(expected, CameraPipLayout.Width(areaWidth, areaHeight, 9 / 16.0, fraction));

    [Fact]
    public void WidthNeverPassesTheLimitsAndHeightFitsToo()
    {
        Assert.True(CameraPipLayout.Width(1920, 1080, 9 / 16.0, 5) <= 1920 * CameraPipLayout.MaxFraction);
        // Câmera quase quadrada num player largo e baixo: a altura também tem de caber.
        var width = CameraPipLayout.Width(1600, 300, 1.4, 0.8);
        Assert.True(width * 1.4 <= 300 * CameraPipLayout.MaxFraction + 1);
        Assert.Equal(CameraPipLayout.MinWidth, CameraPipLayout.Width(0, 0, 0.5, 0.2));
        Assert.True(CameraPipLayout.Width(1000, 600, double.NaN, 0.3) > 0);
    }

    [Fact]
    public void SettingsRejectBadPlacementAndKeepGoodOnes()
    {
        var s = new AppSettings { PlayerCameraX = double.NaN, PlayerCameraY = 0.5, PlayerCameraWidth = 7 };
        s.Normalize();
        Assert.Equal((-1, -1), (s.PlayerCameraX, s.PlayerCameraY));
        Assert.Equal(CameraPipLayout.MaxFraction, s.PlayerCameraWidth);
        s = new AppSettings { PlayerCameraX = 0.25, PlayerCameraY = 0.75, PlayerCameraWidth = 0.3 };
        s.Normalize();
        Assert.Equal((0.25, 0.75, 0.3), (s.PlayerCameraX, s.PlayerCameraY, s.PlayerCameraWidth));
        Assert.Equal(0, new AppSettings { PlayerCameraWidth = -2 }.Also(x => x.Normalize()).PlayerCameraWidth);
    }
}

internal static class AlsoExtension
{
    public static T Also<T>(this T value, Action<T> action) { action(value); return value; }
}
