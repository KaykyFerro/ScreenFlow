using ScreenFlow.Infrastructure.Capture;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>(1.7.0) Fundo da câmera: o modelo de recorte vem dentro do programa e roda na CPU; o resto é composição.</summary>
public sealed unsafe class CameraBackgroundTests
{
    private static byte[] Frame(int w, int h)
    {
        var data = new byte[w * h * 4];
        for (var i = 0; i < data.Length; i += 4) { data[i] = (byte)(i / 4 % 251); data[i + 1] = (byte)(i / 4 / w % 241); data[i + 2] = 90; data[i + 3] = 255; }
        return data;
    }

    [Fact]
    public void SemEfeitoOQuadroSaiIgual()
    {
        using var processor = new CameraBackgroundProcessor();
        var source = Frame(320, 180);
        var output = new byte[source.Length];
        fixed (byte* p = source) Assert.False(processor.Process(p, 320 * 4, 320, 180, output, CameraEffectMode.None, 0));
        Assert.Equal(source, output);
    }

    [Fact]
    public void DesfocarRodaOModeloEMedeOCusto()
    {
        using var processor = new CameraBackgroundProcessor();
        var source = Frame(640, 360);
        var output = new byte[source.Length];
        bool applied;
        fixed (byte* p = source) applied = processor.Process(p, 640 * 4, 640, 360, output, CameraEffectMode.Blur, 0);
        Assert.True(applied, "o modelo de recorte deveria carregar");
        Assert.True(processor.Available);
        Assert.True(processor.AverageMs > 0);
        Assert.Equal(source.Length, output.Length);
    }

    [Fact]
    public void ImagemSemArquivoDesfocaEmVezDeFalhar()
    {
        using var processor = new CameraBackgroundProcessor((_, _) => null);
        var source = Frame(320, 180);
        var output = new byte[source.Length];
        fixed (byte* p = source) Assert.True(processor.Process(p, 320 * 4, 320, 180, output, CameraEffectMode.Image, 1));
    }

    [Fact]
    public void ImagemDeFundoInvalidaNaoAbre()
    {
        Assert.Null(CameraBackgroundImage.Load(null, 64, 36));
        Assert.Null(CameraBackgroundImage.Load(Path.Combine(Path.GetTempPath(), "nao-existe.png"), 64, 36));
        var fake = Path.Combine(Path.GetTempPath(), $"fundo-{Guid.NewGuid():N}.png");
        File.WriteAllText(fake, "isto não é uma imagem");
        try { Assert.Null(CameraBackgroundImage.Load(fake, 64, 36)); }
        finally { File.Delete(fake); }
        var exe = Path.Combine(Path.GetTempPath(), $"fundo-{Guid.NewGuid():N}.exe");
        File.WriteAllText(exe, "x");
        try { Assert.Null(CameraBackgroundImage.Load(exe, 64, 36)); } // extensão que não é de imagem
        finally { File.Delete(exe); }
    }
}
