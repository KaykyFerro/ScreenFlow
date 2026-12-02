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
}
