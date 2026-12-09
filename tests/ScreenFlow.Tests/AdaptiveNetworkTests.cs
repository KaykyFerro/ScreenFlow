using System.Text;
using System.Text.Json;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Protocol;
using Xunit;

namespace ScreenFlow.Tests;

public class AdaptiveNetworkTests
{
    private static readonly StreamTarget Profile = new(20_000, 60, Resolution.P1080);

    private static AdaptiveBitrateController Lowered()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 4; i++) controller.Update(new NetworkSample(0.1, 20, 5_000, 60));
        Assert.NotEqual(Profile, controller.Current);
        return controller;
    }

    private static NetworkSample Good(double jitter = 0) => new(0, 20, 20_000, 60, JitterMs: jitter);

    // ───────────────────────── Recebido contra enviado ─────────────────────────

    [Fact]
    public void Receber_menos_de_85_por_cento_do_enviado_por_2_amostras_e_congestionamento()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        // Sem perda, RTT normal, mas chega 70% do que saiu.
        var starved = new NetworkSample(0, 20, 14_000, 60, SentKbps: 20_000);
        Assert.Null(controller.Update(starved));            // uma amostra só é ruído
        var next = controller.Update(starved);
        Assert.NotNull(next);
        Assert.True(next!.BitrateKbps < Profile.BitrateKbps);
        Assert.Contains("recebe", controller.LastReason);
    }

    [Fact]
    public void Uma_amostra_ruim_entre_boas_nao_derruba()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 10; i++)
            Assert.Null(controller.Update(new NetworkSample(0, 20, i % 2 == 0 ? 10_000 : 20_000, 60, SentKbps: 20_000)));
        Assert.Equal(Profile, controller.Current);
    }

    [Fact]
    public void Receber_85_por_cento_ou_mais_nao_e_congestionamento()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 10; i++) Assert.Null(controller.Update(new NetworkSample(0, 20, 17_100, 60, SentKbps: 20_000)));
    }

    [Fact]
    public void Sem_SentKbps_a_regra_nao_vale_assinatura_antiga()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 10; i++) Assert.Null(controller.Update(new NetworkSample(0, 20, 100, 60)));
    }

    [Fact]
    public void Envio_pequeno_demais_nao_serve_de_referencia()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 10; i++) Assert.Null(controller.Update(new NetworkSample(0, 20, 10, 60, SentKbps: 100)));
    }

    // ───────────────────────── Jitter ─────────────────────────

    [Fact]
    public void Jitter_alto_bloqueia_a_subida()
    {
        var controller = Lowered();
        var low = controller.Current;
        for (var i = 0; i < 200; i++) Assert.Null(controller.Update(Good(jitter: 45)));
        Assert.Equal(low, controller.Current);
        // Passou o jitter: sobe de novo.
        StreamTarget? up = null;
        for (var i = 0; i < 20 && up is null; i++) up = controller.Update(Good(jitter: 3));
        Assert.NotNull(up);
    }

    [Fact]
    public void Jitter_alto_zera_a_sequencia_de_amostras_boas()
    {
        var controller = Lowered();
        for (var i = 0; i < controller.UpThreshold - 1; i++) Assert.Null(controller.Update(Good()));
        Assert.Null(controller.Update(Good(jitter: 50)));
        for (var i = 0; i < controller.UpThreshold - 1; i++) Assert.Null(controller.Update(Good()));
        Assert.NotNull(controller.Update(Good()));
    }

    // ───────────────────────── Histerese com backoff ─────────────────────────

    [Fact]
    public void Limiar_de_subida_comeca_em_5()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        Assert.Equal(5, controller.UpThreshold);
    }

    [Fact]
    public void Cair_ate_30_s_depois_de_subir_dobra_o_limiar_5_10_20_60()
    {
        var controller = Lowered();
        var thresholds = new List<int> { controller.UpThreshold };
        for (var round = 0; round < 5; round++)
        {
            // Espera o limiar e sobe.
            StreamTarget? up = null;
            for (var i = 0; i < 200 && up is null; i++) up = controller.Update(Good());
            Assert.NotNull(up);
            // Cai 3 s depois de subir.
            for (var i = 0; i < 3; i++) controller.Update(Good());
            controller.Update(new NetworkSample(0.1, 20, 5_000, 60));
            thresholds.Add(controller.UpThreshold);
        }
        Assert.Equal([5, 10, 20, 60, 60, 60], thresholds);
    }

    [Fact]
    public void Subida_exige_mesmo_o_limiar_maior()
    {
        var controller = Lowered();
        for (var i = 0; i < 5 && controller.Update(Good()) is null; i++) { }   // sobe no 5º
        controller.Update(new NetworkSample(0.1, 20, 5_000, 60));              // cai logo depois
        Assert.Equal(10, controller.UpThreshold);
        var good = 0;
        StreamTarget? up = null;
        while (up is null) { up = controller.Update(Good()); good++; }
        Assert.Equal(10, good);
    }

    [Fact]
    public void Cair_depois_de_mais_de_30_s_nao_dobra_o_limiar()
    {
        var controller = Lowered();
        for (var i = 0; i < 5 && controller.Update(Good()) is null; i++) { }
        // Fica 40 s sem congestionar e sem poder subir mais (jitter alto), depois cai.
        for (var i = 0; i < 40; i++) controller.Update(Good(jitter: 60));
        controller.Update(new NetworkSample(0.1, 20, 5_000, 60));
        Assert.Equal(5, controller.UpThreshold);
    }

    [Fact]
    public void Volta_a_5_depois_de_60_s_sem_congestionamento()
    {
        var controller = Lowered();
        for (var i = 0; i < 5 && controller.Update(Good()) is null; i++) { }
        controller.Update(new NetworkSample(0.1, 20, 5_000, 60));
        Assert.Equal(10, controller.UpThreshold);
        for (var i = 0; i < AdaptiveBitrateController.CalmResetSeconds - 1; i++) controller.Update(Good(jitter: 60));
        Assert.Equal(10, controller.UpThreshold);
        controller.Update(Good(jitter: 60));
        Assert.Equal(5, controller.UpThreshold);
    }

    // ───────────────────────── RTT por viewer ─────────────────────────

    [Fact]
    public void Excesso_de_RTT_vem_da_linha_de_base_de_cada_viewer()
    {
        var aggregator = new LinkAggregator();
        var near = Guid.NewGuid();
        var far = Guid.NewGuid();
        var t = TimeSpan.Zero;
        for (var i = 0; i < 20; i++)
        {
            aggregator.Report(near, new StatsMessage(0, 10, 8_000, 60, 30), t);
            aggregator.Report(far, new StatsMessage(0, 150, 8_000, 60, 30), t);
        }
        // O viewer longe tem 150 ms de RTT normal: não é congestionamento (o RTT máximo sozinho diria que é).
        var worst = aggregator.Worst(t, [near, far], 60)!.Value;
        Assert.Equal(150, worst.RoundTripMs);
        Assert.True(worst.RttExcessMs < 5, $"excesso {worst.RttExcessMs}");
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 10; i++) Assert.Null(controller.Update(worst));

        // O perto passa de 10 para 70 ms: excesso de 60 ms, congestionado.
        aggregator.Report(near, new StatsMessage(0, 70, 8_000, 60, 30), t);
        worst = aggregator.Worst(t, [near, far], 60)!.Value;
        Assert.True(worst.RttExcessMs > 40);
        Assert.NotNull(controller.Update(worst));
    }

    [Fact]
    public void Sem_excesso_informado_o_controle_usa_a_propria_linha_de_base()
    {
        var controller = new AdaptiveBitrateController(Profile, VideoCodec.Hevc);
        for (var i = 0; i < 5; i++) controller.Update(new NetworkSample(0, 20, 20_000, 60));
        Assert.NotNull(controller.Update(new NetworkSample(0, 100, 20_000, 60)));
    }

    // ───────────────────────── Agregação ─────────────────────────

    [Fact]
    public void Amostras_com_mais_de_3_s_ficam_de_fora()
    {
        var aggregator = new LinkAggregator();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        aggregator.Report(a, new StatsMessage(0.2, 300, 100, 5, 30, 80), TimeSpan.FromSeconds(10));
        aggregator.Report(b, new StatsMessage(0.0, 20, 9_000, 60, 30, 2), TimeSpan.FromSeconds(12));
        var worst = aggregator.Worst(TimeSpan.FromSeconds(13.5), [a, b], 60)!.Value;   // a tem 3,5 s
        Assert.Equal(0, worst.LossRate);
        Assert.Equal(9_000, worst.ReceivedKbps);
        Assert.Equal(2, worst.JitterMs);
        Assert.Null(aggregator.Worst(TimeSpan.FromSeconds(30), [a, b], 60));
    }

    [Fact]
    public void Quem_nao_esta_na_lista_ativa_nao_entra_no_pior_caso()
    {
        var aggregator = new LinkAggregator();
        var self = Guid.NewGuid();
        var other = Guid.NewGuid();
        aggregator.Report(self, new StatsMessage(0.5, 500, 0, 0, 0, 200), TimeSpan.Zero);
        aggregator.Report(other, new StatsMessage(0, 20, 9_000, 60, 30, 4), TimeSpan.Zero);
        var worst = aggregator.Worst(TimeSpan.Zero, [other], 60)!.Value;
        Assert.Equal(0, worst.LossRate);
        Assert.Equal(4, worst.JitterMs);
        aggregator.Remove(other);
        Assert.Null(aggregator.Worst(TimeSpan.Zero, [other], 60));
    }

    [Fact]
    public void Pior_caso_pega_o_maior_jitter_e_a_menor_recepcao()
    {
        var aggregator = new LinkAggregator();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        aggregator.Report(a, new StatsMessage(0.01, 20, 9_000, 60, 30, 5), TimeSpan.Zero);
        aggregator.Report(b, new StatsMessage(0.03, 25, 7_000, 50, 30, 40), TimeSpan.Zero);
        var worst = aggregator.Worst(TimeSpan.Zero, [a, b], 55, 8_000)!.Value;
        Assert.Equal(0.03, worst.LossRate);
        Assert.Equal(7_000, worst.ReceivedKbps);
        Assert.Equal(50, worst.DecodeFps);
        Assert.Equal(40, worst.JitterMs);
        Assert.Equal(55, worst.SentFps);
        Assert.Equal(8_000, worst.SentKbps);
    }

    // ───────────────────────── Jitter RFC 3550 ─────────────────────────

    [Fact]
    public void Pacotes_regulares_tem_jitter_zero()
    {
        var jitter = new JitterEstimator();
        for (var i = 0; i < 200; i++) jitter.Add(1_000_000 + i * 20_000L, 5_000_000 + i * 20_000L);
        Assert.Equal(0, jitter.JitterMs, 6);
    }

    [Fact]
    public void Chegada_irregular_converge_para_o_desvio_medio()
    {
        var jitter = new JitterEstimator();
        // Chegadas alternando +-5 ms em volta do ritmo de 20 ms: |D| = 10 ms entre pacotes seguidos.
        for (var i = 0; i < 2_000; i++) jitter.Add(i * 20_000L + (i % 2 == 0 ? 5_000 : -5_000), i * 20_000L);
        Assert.InRange(jitter.JitterMs, 9.5, 10.5);
    }

    [Fact]
    public void Jitter_segue_a_formula_da_RFC_3550()
    {
        var jitter = new JitterEstimator();
        jitter.Add(0, 0);
        jitter.Add(36_000, 20_000);   // D = 16 ms → J = 1 ms
        Assert.Equal(1.0, jitter.JitterMs, 6);
        jitter.Add(56_000, 40_000);   // D = 0 → J = 1 - 1/16
        Assert.Equal(15.0 / 16, jitter.JitterMs, 6);
    }

    [Fact]
    public void Deslocamento_entre_os_relogios_nao_altera_o_jitter()
    {
        var a = new JitterEstimator();
        var b = new JitterEstimator();
        for (var i = 0; i < 100; i++)
        {
            var wobble = (i * 7919 % 13) * 1_000L;
            a.Add(i * 10_000L + wobble, i * 10_000L);
            b.Add(i * 10_000L + wobble + 123_456_789, i * 10_000L);
        }
        Assert.Equal(a.JitterMs, b.JitterMs, 9);
    }

    [Fact]
    public void Salto_de_relogio_e_ignorado()
    {
        var jitter = new JitterEstimator();
        jitter.Add(0, 0);
        jitter.Add(20_000, 20_000);
        jitter.Add(10_020_000, 40_000);   // 10 s: reinício do stream, não jitter
        Assert.Equal(0, jitter.JitterMs, 6);
        jitter.Add(10_040_000, 60_000);
        Assert.True(jitter.JitterMs < 1);
    }

    // ───────────────────────── Compatibilidade do StatsMessage ─────────────────────────

    [Fact]
    public void Mensagem_antiga_sem_jitter_chega_com_zero()
    {
        var json = """{"t":"stats","lossRate":0.01,"roundTripMs":20,"receivedKbps":8000,"decodeFps":60,"latencyMs":30}""";
        var message = Assert.IsType<StatsMessage>(ControlFraming.Deserialize(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(0, message.JitterMs);
        Assert.Equal(8000, message.ReceivedKbps);
    }

    [Fact]
    public void Mensagem_nova_viaja_ida_e_volta_com_o_jitter()
    {
        var frame = ControlFraming.Serialize(new StatsMessage(0.01, 20, 8000, 60, 30, 12.5));
        var message = Assert.IsType<StatsMessage>(ControlFraming.Deserialize(frame.AsSpan(4)));
        Assert.Equal(12.5, message.JitterMs);
    }

    private sealed record StatsDaVersaoAntiga(double LossRate, double RoundTripMs, double ReceivedKbps, double DecodeFps, double LatencyMs);

    [Fact]
    public void Versao_antiga_ignora_o_campo_novo()
    {
        var frame = ControlFraming.Serialize(new StatsMessage(0.01, 20, 8000, 60, 30, 12.5));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var old = JsonSerializer.Deserialize<StatsDaVersaoAntiga>(frame.AsSpan(4), options);
        Assert.NotNull(old);
        Assert.Equal(8000, old!.ReceivedKbps);
        Assert.Contains("jitterMs", Encoding.UTF8.GetString(frame, 4, frame.Length - 4));
    }
}
