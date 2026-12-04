using ScreenFlow.Infrastructure.Room;
using Xunit;

namespace ScreenFlow.WindowsTests;

public class NoiseSuppressorTests
{
    private static double Rms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (var s in samples) sum += (double)s * s;
        return Math.Sqrt(sum / samples.Length);
    }

    [Fact]
    public void Barulho_de_fundo_constante_fica_mais_baixo()
    {
        using var suppressor = new NoiseSuppressor();
        Assert.True(suppressor.Available);
        var random = new Random(7);
        var noise = new float[48_000];
        for (var i = 0; i < noise.Length; i++) noise[i] = (float)(random.NextDouble() * 2 - 1) * 0.1f;
        var before = Rms(noise.AsSpan(24_000));
        for (var offset = 0; offset + 960 <= noise.Length; offset += 960) suppressor.Process(noise.AsSpan(offset, 960));
        Assert.True(Rms(noise.AsSpan(24_000)) < before * 0.8);
    }

    [Fact]
    public void Quadro_continua_do_mesmo_tamanho_e_sem_valores_invalidos()
    {
        using var suppressor = new NoiseSuppressor();
        var frame = new float[960];
        for (var i = 0; i < frame.Length; i++) frame[i] = MathF.Sin(i * 0.1f) * 2f; // passa de 1: não pode estourar nem virar NaN
        suppressor.Process(frame);
        Assert.All(frame, s => Assert.True(float.IsFinite(s)));
    }
}
