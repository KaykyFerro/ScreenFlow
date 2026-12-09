using ScreenFlow.Core.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace ScreenFlow.Tests;

public class RetransmitBudgetTests(ITestOutputHelper output)
{
    private const int Packet = 1_200 + MediaHeader.Size + 16;

    [Fact]
    public void Balde_comeca_cheio_e_aceita_um_keyframe_perdido()
    {
        var budget = new RetransmitBudget();
        // 50 Mbps de stream: 25% = 12,5 Mbps = 1,56 MB/s; o balde guarda 0,5 s = 780 KB (~640 pacotes).
        var taken = 0;
        for (var i = 0; i < 512; i++) if (budget.TryTake(Packet, TimeSpan.Zero, 50_000)) taken++;
        Assert.Equal(512, taken);
        Assert.Equal(0, budget.DroppedPackets);
    }

    [Fact]
    public void Enchente_de_NACK_fica_limitada_a_25_por_cento_do_bitrate()
    {
        var budget = new RetransmitBudget();
        const int kbps = 20_000; // 20 Mbps = 2,5 MB/s de stream
        long offered = 0;
        // Um viewer ruim pede 512 pacotes a cada 10 ms durante 5 s (sem limite, o host reenviaria tudo).
        for (var ms = 0; ms < 5_000; ms += 10)
        {
            var now = TimeSpan.FromMilliseconds(ms);
            offered += 512L * Packet;
            for (var i = 0; i < 512; i++)
                if (!budget.TryTake(Packet, now, kbps)) break; // o resto do pedido é descartado, como no host
        }
        var rate = 2_500_000 * 0.25;
        var ceiling = rate * 5 + rate * RetransmitBudget.BurstSeconds + Packet;
        output.WriteLine($"oferecido {offered / 1_000_000.0:0.0} MB, enviado {budget.AllowedBytes / 1_000_000.0:0.0} MB em 5 s " +
                         $"({budget.AllowedBytes * 8 / 5 / 1_000_000.0:0.0} Mbps), descartado {budget.DroppedBytes / 1_000_000.0:0.0} MB");
        Assert.True(budget.AllowedBytes <= ceiling, $"{budget.AllowedBytes} > {ceiling}");
        Assert.True(budget.AllowedBytes >= rate * 5 * 0.9);
        Assert.True(budget.DroppedPackets > 0);
    }

    [Fact]
    public void Saldo_volta_com_o_tempo()
    {
        var budget = new RetransmitBudget();
        while (budget.TryTake(Packet, TimeSpan.Zero, 8_000)) { }
        Assert.False(budget.TryTake(Packet, TimeSpan.Zero, 8_000));
        Assert.True(budget.TryTake(Packet, TimeSpan.FromSeconds(1), 8_000));
    }

    [Fact]
    public void Bitrate_baixo_tem_piso_de_1_Mbps()
    {
        var budget = new RetransmitBudget();
        Assert.Equal(RetransmitBudget.MinBytesPerSecond, budget.RateFor(500));
        Assert.Equal(250_000, budget.RateFor(8_000), 1); // 8 Mbps = 1 MB/s; 25% = 250 KB/s
    }

    [Fact]
    public void Um_viewer_nao_gasta_o_balde_do_outro()
    {
        var a = new RetransmitBudget();
        var b = new RetransmitBudget();
        while (a.TryTake(Packet, TimeSpan.Zero, 10_000)) { }
        Assert.True(b.TryTake(Packet, TimeSpan.Zero, 10_000));
    }

    [Fact]
    public void Fila_urgente_apaga_as_retransmissoes_mais_antigas_acima_do_teto()
    {
        var queue = new PacedQueue<int>(SendPacing.RateBytesPerSecond(30), TimeSpan.Zero);
        for (var i = 0; i < 100; i++) queue.EnqueueUrgent(i, 1_000, TimeSpan.Zero);
        Assert.Equal(100_000, queue.UrgentBytes);
        var dropped = queue.TrimUrgentTo(40_000);
        Assert.Equal(60, dropped);
        Assert.Equal(40_000, queue.UrgentBytes);
        var batch = new List<int>();
        queue.Take(TimeSpan.FromSeconds(1), batch);
        Assert.Equal(60, batch[0]);          // o mais antigo que sobrou
        Assert.Equal(99, batch[^1]);
        Assert.DoesNotContain(0, batch);
    }

    [Fact]
    public void Trim_urgente_nao_mexe_na_fila_de_video()
    {
        var queue = new PacedQueue<int>(SendPacing.RateBytesPerSecond(30), TimeSpan.Zero);
        queue.EnqueueBurst(Enumerable.Range(0, 10).Select(i => (i, 1_200)), TimeSpan.Zero);
        queue.EnqueueUrgent(-1, 1_000, TimeSpan.Zero);
        Assert.Equal(0, queue.TrimUrgentTo(1_000));
        Assert.Equal(1, queue.TrimUrgentTo(0));
        Assert.Equal(10, queue.Count);
    }
}
