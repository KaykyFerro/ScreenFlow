using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

public class CaptureRecoveryTests
{
    [Fact]
    public void Janela_desiste_depois_de_4_falhas_seguidas()
    {
        var policy = CaptureRecoveryPolicy.For(window: true);
        long now = 0;
        for (var i = 1; i < CaptureRecoveryPolicy.WindowMaxFailures; i++)
        {
            var step = policy.Failed(now += 1000);
            Assert.False(step.GiveUp);
            Assert.Equal(i, step.Failures);
            Assert.True(step.Wait > TimeSpan.Zero);
        }
        var last = policy.Failed(now += 1000);
        Assert.True(last.GiveUp);
        Assert.Equal(TimeSpan.Zero, last.Wait);
    }

    [Fact]
    public void Monitor_tem_mais_tentativas_que_janela()
    {
        Assert.True(CaptureRecoveryPolicy.ScreenMaxFailures > CaptureRecoveryPolicy.WindowMaxFailures);
        var policy = CaptureRecoveryPolicy.For(window: false);
        for (var i = 0; i < CaptureRecoveryPolicy.ScreenMaxFailures - 1; i++) Assert.False(policy.Failed(i).GiveUp);
        Assert.True(policy.Failed(99).GiveUp);
    }

    [Fact]
    public void Espera_cresce_e_tem_teto()
    {
        var policy = new CaptureRecoveryPolicy(50);
        var waits = Enumerable.Range(0, 12).Select(i => policy.Failed(i).Wait).ToArray();
        for (var i = 1; i < waits.Length; i++) Assert.True(waits[i] >= waits[i - 1]);
        Assert.Equal(TimeSpan.FromSeconds(5), waits[^1]);
    }

    [Fact]
    public void Captura_estavel_por_5_segundos_zera_a_contagem()
    {
        var policy = CaptureRecoveryPolicy.For(window: true);
        policy.Failed(0);
        policy.Failed(1000);
        policy.Failed(2000);
        Assert.Equal(3, policy.Failures);
        policy.Started(3000);
        // Caiu 6 s depois de subir: é uma queda nova, não a mesma falha se repetindo.
        var step = policy.Failed(9000);
        Assert.False(step.GiveUp);
        Assert.Equal(1, step.Failures);
    }

    [Fact]
    public void Captura_que_cai_logo_depois_de_subir_continua_contando()
    {
        var policy = CaptureRecoveryPolicy.For(window: true);
        long now = 0;
        CaptureRecoveryStep step = default;
        // Sobe e cai em 1 s, sempre: nunca fica estável, então a contagem não zera e acaba desistindo.
        for (var i = 0; i < CaptureRecoveryPolicy.WindowMaxFailures; i++)
        {
            policy.Started(now);
            step = policy.Failed(now += 1000);
        }
        Assert.True(step.GiveUp);
    }

    [Fact]
    public void Reset_zera_a_contagem()
    {
        var policy = CaptureRecoveryPolicy.For(window: true);
        policy.Failed(0);
        policy.Failed(1);
        policy.Reset();
        Assert.Equal(0, policy.Failures);
        Assert.Equal(1, policy.Failed(2).Failures);
    }

    [Fact]
    public void Limite_minimo_e_uma_falha()
    {
        Assert.True(new CaptureRecoveryPolicy(0).Failed(0).GiveUp);
    }
}
