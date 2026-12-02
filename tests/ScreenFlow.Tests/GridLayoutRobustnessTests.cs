using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.5.0) A grade de várias transmissões em muitos tamanhos de janela: de uma janela minúscula a um monitor 4K ou
/// ultrawide, de 1 a 16 transmissões. Complementa o <see cref="GridLayoutTests"/> (que confere casos escolhidos) olhando
/// as regras que valem sempre: nenhuma célula sai da área, nenhuma se sobrepõe, todas aparecem e a grade usa a área.
/// </summary>
public class GridLayoutRobustnessTests
{
    public static IEnumerable<object[]> Areas() =>
    [
        [1920, 1040], [2560, 1400], [3840, 2100], [5120, 1440], [1280, 720], [800, 600], [640, 480], [900, 1600], [360, 800], [1200, 300],
    ];

    [Theory]
    [MemberData(nameof(Areas))]
    public void EveryCountFitsInsideTheAreaWithoutOverlapAndWithoutHolesBetweenRows(int width, int height)
    {
        for (var count = 1; count <= 16; count++)
        {
            var cells = GridLayout.Cells(count, width, height);
            Assert.True(cells.Count == count, $"{count} transmissões em {width}x{height} deram {cells.Count} células.");
            for (var a = 0; a < cells.Count; a++)
            {
                var cell = cells[a];
                Assert.True(cell.Width > 0 && cell.Height > 0, $"{count} em {width}x{height}: a célula {a} ficou {cell.Width}x{cell.Height}.");
                Assert.True(cell.X >= 0 && cell.Y >= 0 && cell.Right <= width && cell.Bottom <= height, $"{count} em {width}x{height}: a célula {a} saiu da área.");
                for (var b = a + 1; b < cells.Count; b++)
                {
                    var other = cells[b];
                    var overlap = cell.X < other.Right && other.X < cell.Right && cell.Y < other.Bottom && other.Y < cell.Bottom;
                    Assert.False(overlap, $"{count} em {width}x{height}: as células {a} e {b} se sobrepõem.");
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Areas))]
    public void TheGridUsesMostOfTheAreaAndTheRowsFillTheHeight(int width, int height)
    {
        for (var count = 1; count <= 16; count++)
        {
            var cells = GridLayout.Cells(count, width, height);
            // As linhas juntas cobrem a altura inteira (sem faixa vazia embaixo).
            Assert.Equal(height, cells.Max(c => c.Bottom));
            Assert.Equal(0, cells.Min(c => c.Y));
            // Cada linha cheia usa quase toda a largura (só a divisão inteira sobra, menos que uma célula por linha).
            foreach (var row in cells.GroupBy(c => c.Y))
            {
                var used = row.Sum(c => c.Width);
                var (columns, _) = GridLayout.Shape(count, width, height);
                if (row.Count() == columns) Assert.True(width - used < columns, $"{count} em {width}x{height}: linha usa {used} de {width}.");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Areas))]
    public void CellsKeepTheOrderOfTheStreamsLeftToRightTopToBottom(int width, int height)
    {
        for (var count = 2; count <= 12; count++)
        {
            var cells = GridLayout.Cells(count, width, height);
            for (var i = 1; i < cells.Count; i++)
            {
                var before = cells[i - 1];
                var now = cells[i];
                Assert.True(now.Y > before.Y || (now.Y == before.Y && now.X > before.X), $"{count} em {width}x{height}: a célula {i} veio fora de ordem.");
            }
        }
    }

    [Fact]
    public void ABiggerGridNeverMakesTheCellsBigger()
    {
        // Com mais transmissões, cada uma tem menos área (ou a mesma): nunca mais.
        var previous = double.MaxValue;
        for (var count = 1; count <= 16; count++)
        {
            var smallest = GridLayout.Cells(count, 2560, 1400).Min(c => (double)c.Width * c.Height);
            Assert.True(smallest <= previous + 1, $"Com {count} a menor célula (área {smallest}) ficou maior que com {count - 1} ({previous}).");
            previous = smallest;
        }
    }

    [Theory]
    [InlineData(-1, 1920, 1080)]
    [InlineData(0, 1920, 1080)]
    [InlineData(3, -5, 1080)]
    [InlineData(3, 1920, 0)]
    public void InvalidInputsGiveNoCellsAndNeverThrow(int count, int width, int height)
        => Assert.Empty(GridLayout.Cells(count, width, height));

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 3, 2)]
    [InlineData(4, 40, 30)]
    public void TinyAreasStillGiveUsableCellsOrNoneAtAll(int count, int width, int height)
    {
        // Janela menor que uma célula por coluna (a janela pode ser arrastada até quase nada): ou todas as células
        // têm tamanho, ou a grade não desenha nenhuma. Célula de largura zero seria um vídeo invisível ocupando um lugar.
        var cells = GridLayout.Cells(count, width, height);
        Assert.True(cells.Count == 0 || cells.All(c => c.Width > 0 && c.Height > 0),
            $"{count} em {width}x{height}: {cells.Count(c => c.Width <= 0 || c.Height <= 0)} células sem tamanho.");
    }

    [Fact]
    public void ShapeNeverReturnsMoreCellsThanNeededOrFewer()
    {
        foreach (var (width, height) in new[] { (1920, 1080), (900, 1600), (5120, 1440), (10, 10) })
            for (var count = 1; count <= 24; count++)
            {
                var (columns, rows) = GridLayout.Shape(count, width, height);
                Assert.InRange(columns, 1, count);
                Assert.True(columns * rows >= count, $"{count} em {width}x{height}: {columns}x{rows} não cabe.");
                Assert.True((rows - 1) * columns < count, $"{count} em {width}x{height}: {columns}x{rows} tem uma linha vazia.");
            }
    }
}
