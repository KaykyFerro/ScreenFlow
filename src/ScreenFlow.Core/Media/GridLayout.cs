namespace ScreenFlow.Core.Media;

/// <summary>
/// (1.5.0) Divide uma área em células para ver várias transmissões lado a lado. Escolhe o número de colunas que deixa
/// cada célula o maior possível para um vídeo 16:9; a última linha, se incompleta, fica centralizada.
/// </summary>
public static class GridLayout
{
    private const double VideoRatio = 16.0 / 9.0;

    /// <summary>Quantas colunas e linhas usar para <paramref name="count"/> células numa área.</summary>
    public static (int Columns, int Rows) Shape(int count, int width, int height)
    {
        if (count <= 1) return (1, 1);
        var bestColumns = 1;
        var bestScore = -1.0;
        for (var columns = 1; columns <= count; columns++)
        {
            var rows = (count + columns - 1) / columns;
            var cellWidth = (double)width / columns;
            var cellHeight = (double)height / rows;
            // O que cabe de um vídeo 16:9 dentro da célula.
            var fitWidth = Math.Min(cellWidth, cellHeight * VideoRatio);
            var score = fitWidth * (fitWidth / VideoRatio);
            if (score > bestScore + 1e-6)
            {
                bestScore = score;
                bestColumns = columns;
            }
        }
        return (bestColumns, (count + bestColumns - 1) / bestColumns);
    }

    /// <summary>As células (em pixels, dentro de 0,0 até largura × altura) para <paramref name="count"/> janelas.</summary>
    public static IReadOnlyList<PixelRect> Cells(int count, int width, int height)
    {
        if (count <= 0 || width <= 0 || height <= 0) return [];
        var (columns, rows) = Shape(count, width, height);
        var result = new List<PixelRect>(count);
        for (var row = 0; row < rows; row++)
        {
            var inRow = Math.Min(columns, count - row * columns);
            var y0 = height * row / rows;
            var y1 = height * (row + 1) / rows;
            // Linha incompleta: as células ficam do mesmo tamanho das de cima e centralizadas.
            var cellWidth = width / columns;
            var offset = (width - cellWidth * inRow) / 2;
            for (var column = 0; column < inRow; column++)
                result.Add(new PixelRect(offset + cellWidth * column, y0, cellWidth, y1 - y0));
        }
        return result;
    }

    /// <summary>Os limites de vídeo que uma célula da grade pede ao host (resolução e FPS que ela consegue mostrar).</summary>
    public readonly record struct CellLimits(int Width, int Height, int Fps);

    /// <summary>
    /// O que pedir ao host para uma célula: a resolução do tamanho dela (nunca menos que 640 × 360) e menos FPS quando há
    /// muitas telas (60 até 4, 30 com 5 ou mais), sem passar do que o monitor faz. Uma tela só pede o máximo do monitor.
    /// </summary>
    public static CellLimits LimitsFor(int count, PixelRect cell, int monitorWidth, int monitorHeight, int monitorFps)
    {
        if (count <= 1 || cell.IsEmpty) return new CellLimits(monitorWidth, monitorHeight, monitorFps);
        var fps = Math.Min(monitorFps, count >= 5 ? 30 : 60);
        return new CellLimits(Math.Clamp(cell.Width, 640, monitorWidth), Math.Clamp(cell.Height, 360, monitorHeight), Math.Max(1, fps));
    }

    /// <summary>
    /// A maior resolução da lista do host (como "720p", "1440p" ou "4K") cuja altura cabe em <paramref name="maxHeight"/>;
    /// se nenhuma cabe, a menor. Null com a lista vazia.
    /// </summary>
    public static string? PickResolution(IEnumerable<string> offered, int maxHeight)
    {
        var parsed = offered.Select(label => (Label: label, Height: HeightOf(label))).Where(r => r.Height > 0).OrderBy(r => r.Height).ToList();
        if (parsed.Count == 0) return null;
        var fits = parsed.Where(r => r.Height <= maxHeight).ToList();
        return (fits.Count > 0 ? fits[^1] : parsed[0]).Label;
    }

    /// <summary>O maior FPS da lista que não passa de <paramref name="max"/>; se nenhum cabe, o menor. 0 com a lista vazia.</summary>
    public static int PickFps(IEnumerable<int> offered, int max)
    {
        var rates = offered.Where(f => f > 0).OrderBy(f => f).ToList();
        if (rates.Count == 0) return 0;
        var fits = rates.Where(f => f <= max).ToList();
        return fits.Count > 0 ? fits[^1] : rates[0];
    }

    private static int HeightOf(string label)
    {
        var text = label.Trim();
        if (text.Equals("4K", StringComparison.OrdinalIgnoreCase)) return 2160;
        if (text.Equals("8K", StringComparison.OrdinalIgnoreCase)) return 4320;
        return text.EndsWith('p') && int.TryParse(text.AsSpan(0, text.Length - 1), out var height) ? height : 0;
    }
}
