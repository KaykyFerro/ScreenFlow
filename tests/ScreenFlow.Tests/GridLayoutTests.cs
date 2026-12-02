using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

public class GridLayoutTests
{
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 2, 2)]
    [InlineData(4, 2, 2)]
    [InlineData(6, 3, 2)]
    public void ShapeFitsWideScreens(int count, int columns, int rows)
        => Assert.Equal((columns, rows), GridLayout.Shape(count, 2560, 1400));

    [Fact]
    public void TallAreaStacksVertically()
        => Assert.Equal((1, 2), GridLayout.Shape(2, 900, 1600));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    public void CellsStayInsideAndNeverOverlap(int count)
    {
        var cells = GridLayout.Cells(count, 1920, 1040);
        Assert.Equal(count, cells.Count);
        foreach (var cell in cells)
        {
            Assert.True(cell.Width > 0 && cell.Height > 0);
            Assert.True(cell.X >= 0 && cell.Y >= 0 && cell.Right <= 1920 && cell.Bottom <= 1040);
        }
        for (var a = 0; a < cells.Count; a++)
            for (var b = a + 1; b < cells.Count; b++)
                Assert.False(cells[a].X < cells[b].Right && cells[b].X < cells[a].Right && cells[a].Y < cells[b].Bottom && cells[b].Y < cells[a].Bottom, $"{a} e {b} se sobrepõem");
    }

    [Fact]
    public void IncompleteLastRowIsCentered()
    {
        var cells = GridLayout.Cells(3, 1920, 1000);
        Assert.Equal(new PixelRect(0, 0, 960, 500), cells[0]);
        Assert.Equal(new PixelRect(480, 500, 960, 500), cells[2]);
    }

    [Fact]
    public void EmptyOrInvalidAreaGivesNoCells()
    {
        Assert.Empty(GridLayout.Cells(0, 1920, 1080));
        Assert.Empty(GridLayout.Cells(2, 0, 1080));
    }

    [Fact]
    public void SingleScreenAsksForTheWholeMonitor()
        => Assert.Equal(new GridLayout.CellLimits(2560, 1440, 165), GridLayout.LimitsFor(1, new PixelRect(0, 0, 2560, 1400), 2560, 1440, 165));

    [Theory]
    [InlineData(2, 1280, 1400, 60)]
    [InlineData(4, 1280, 700, 60)]
    [InlineData(6, 853, 700, 30)]
    public void CellsAskForTheirOwnSizeAndFewerFrames(int count, int width, int height, int fps)
    {
        var cell = GridLayout.Cells(count, 2560, 1400)[0];
        var limits = GridLayout.LimitsFor(count, cell, 2560, 1440, 165);
        Assert.Equal(fps, limits.Fps);
        Assert.InRange(limits.Width, 640, width + 1);
        Assert.InRange(limits.Height, 360, height + 1);
    }

    [Fact]
    public void LimitsNeverPassTheMonitorOrDropBelowTheFloor()
    {
        Assert.Equal(new GridLayout.CellLimits(640, 360, 30), GridLayout.LimitsFor(6, new PixelRect(0, 0, 100, 50), 1920, 1080, 30));
        Assert.Equal(60, GridLayout.LimitsFor(2, new PixelRect(0, 0, 960, 540), 1920, 1080, 60).Fps);
    }

    [Fact]
    public void PicksTheBiggestOfferedQualityThatFits()
    {
        string[] offered = ["720p", "1080p", "1440p", "4K"];
        Assert.Equal("1080p", GridLayout.PickResolution(offered, 1100));
        Assert.Equal("4K", GridLayout.PickResolution(offered, 4000));
        Assert.Equal("720p", GridLayout.PickResolution(offered, 300));
        Assert.Null(GridLayout.PickResolution([], 1080));
        Assert.Equal(60, GridLayout.PickFps([30, 60, 120, 165], 100));
        Assert.Equal(30, GridLayout.PickFps([30, 60], 10));
        Assert.Equal(0, GridLayout.PickFps([], 60));
    }
}
