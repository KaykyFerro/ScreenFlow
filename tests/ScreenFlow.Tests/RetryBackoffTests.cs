using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

public class RetryBackoffTests
{
    [Fact]
    public void Esperas_de_audio_sao_1_2_5_10_e_depois_desiste()
    {
        var backoff = new RetryBackoff();
        var waits = new List<double>();
        while (backoff.TryNext(out var wait)) waits.Add(wait.TotalSeconds);
        Assert.Equal([1, 2, 5, 10, 10, 10], waits);
        Assert.Equal(6, backoff.Retries);
        Assert.False(backoff.TryNext(out var none));
        Assert.Equal(TimeSpan.Zero, none);
    }

    [Fact]
    public void Esperas_nunca_diminuem_e_somam_menos_de_um_minuto()
    {
        var delays = RetryBackoff.AudioDelays;
        for (var i = 1; i < delays.Count; i++) Assert.True(delays[i] >= delays[i - 1]);
        Assert.True(delays.Aggregate(TimeSpan.Zero, (a, b) => a + b) < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void Reset_recomeca_do_inicio()
    {
        var backoff = new RetryBackoff([TimeSpan.FromSeconds(3)]);
        Assert.True(backoff.TryNext(out _));
        Assert.False(backoff.TryNext(out _));
        backoff.Reset();
        Assert.True(backoff.TryNext(out var wait));
        Assert.Equal(TimeSpan.FromSeconds(3), wait);
        Assert.Equal(1, backoff.MaxRetries);
    }
}
