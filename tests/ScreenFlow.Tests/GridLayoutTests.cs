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

    [Theory]
    [InlineData(1, 452, 710)]
    [InlineData(3, 452, 710)]
    [InlineData(2, 1600, 700)]
    [InlineData(5, 1280, 720)]
    [InlineData(4, 300, 200)]
    public void FitCellsAreAlwaysSixteenByNineInsideTheAreaAndNeverOverlap(int count, int width, int height)
    {
        var cells = GridLayout.FitCells(count, width, height, 8);
        Assert.Equal(count, cells.Count);
        foreach (var cell in cells)
        {
            Assert.InRange(Math.Abs(cell.Width / (double)cell.Height - 16.0 / 9), 0, 0.05);
            Assert.True(cell.X >= 0 && cell.Y >= 0 && cell.Right <= width && cell.Bottom <= height, $"{cell} sai de {width}x{height}");
        }
        for (var a = 0; a < cells.Count; a++)
            for (var b = a + 1; b < cells.Count; b++)
                Assert.False(cells[a].X < cells[b].Right && cells[b].X < cells[a].Right && cells[a].Y < cells[b].Bottom && cells[b].Y < cells[a].Bottom);
    }

    [Fact]
    public void ThreePeopleInANarrowWindowStackAtTheSizeOfTheReferenceScreenshot()
    {
        // A janela estreita da referência (≈452 × 710): três quadros 16:9 empilhados, centralizados, de uns 400 px de largura.
        var cells = GridLayout.FitCells(3, 452, 710, 8);
        Assert.All(cells, c => Assert.InRange(c.Width, 380, 452));
        Assert.Equal(cells[0].X, cells[2].X);
        Assert.True(cells[1].Y > cells[0].Bottom && cells[2].Y > cells[1].Bottom);
    }

    [Fact]
    public void TwoPeopleInAWideShortWindowDoNotStretchIntoTallColumns()
    {
        var cells = GridLayout.FitCells(2, 1600, 700, 8);
        // Lado a lado, no formato 16:9 (antes viravam duas colunas de 796 × 700).
        Assert.All(cells, c => Assert.True(c.Height < c.Width * 0.6));
        Assert.Equal(cells[0].Y, cells[1].Y);
    }

    [Fact]
    public void FitCellsWithAnIncompleteLastRowCenterIt()
    {
        var cells = GridLayout.FitCells(3, 1600, 900, 8);
        // Três: a linha de baixo (ou de cima) tem um quadro só e fica no meio.
        var lone = cells.GroupBy(c => c.Y).First(g => g.Count() == 1).Single();
        Assert.InRange(Math.Abs(lone.X + lone.Width / 2 - 800), 0, 2);
    }
}
