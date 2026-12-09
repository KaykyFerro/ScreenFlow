using System.Diagnostics;
using ScreenFlow.Core.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace ScreenFlow.Tests;

public class FrameReassemblerLimitsTests(ITestOutputHelper output)
{
    private static byte[] Frame(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static List<AssembledFrame> Feed(FrameReassembler reassembler, IEnumerable<MediaChunk> chunks, double startMs = 0)
    {
        var ready = new List<AssembledFrame>();
        var ms = startMs;
        foreach (var chunk in chunks) reassembler.Add(chunk.Header, chunk.Payload.Span, TimeSpan.FromMilliseconds(ms += 0.1), ready);
        return ready;
    }

    private static MediaHeader Header(uint frameId, ushort count, ushort index = 0, bool keyframe = false) => new()
    {
        Type = MediaPacketType.Video, FrameId = frameId, Index = index, Count = count, FecGroupSize = 10,
        Flags = keyframe ? MediaPacketFlags.Keyframe : MediaPacketFlags.None, PayloadLength = 100,
    };

    // ───────────────────────── Count e tamanho ─────────────────────────

    [Fact]
    public void Count_65535_e_rejeitado_sem_alocar_o_frame()
    {
        var reassembler = new FrameReassembler();
        var payload = new byte[100];
        var ready = reassembler.Add(Header(0, ushort.MaxValue), payload, TimeSpan.Zero);
        Assert.Empty(ready);
        Assert.Equal(1, reassembler.PacketsRejected);
        // Nenhum frame ficou aberto: um frame normal em seguida completa.
        var chunks = Packetizer.Packetize(MediaPacketType.Video, 0, Frame(3000), 0, true);
        Assert.Single(Feed(reassembler, chunks));
    }

    [Fact]
    public void Count_no_limite_e_aceito_e_acima_dele_nao()
    {
        var reassembler = new FrameReassembler();
        var payload = new byte[100];
        reassembler.Add(Header(0, Packetizer.MaximumReceivedPacketsPerFrame), payload, TimeSpan.Zero);
        Assert.Equal(0, reassembler.PacketsRejected);
        reassembler.Add(Header(1, Packetizer.MaximumReceivedPacketsPerFrame + 1), payload, TimeSpan.Zero);
        Assert.Equal(1, reassembler.PacketsRejected);
    }

    [Fact]
    public void Limite_cobre_um_keyframe_4K_de_150_Mbps()
    {
        // 0,25 s do maior bitrate de 4K (150 Mbps) em pacotes de payload padrão.
        var bytes = 150_000_000 / 8 / 4;
        var packets = (bytes + Packetizer.DefaultPayloadSize - 1) / Packetizer.DefaultPayloadSize;
        Assert.True(packets <= Packetizer.MaximumReceivedPacketsPerFrame, $"{packets} pacotes");
    }

    [Fact]
    public void Frame_grande_demais_em_bytes_e_recusado()
    {
        // 4.096 pacotes de 8.000 bytes passariam de 32 MB: o teto de 8 MiB barra o excesso.
        var reassembler = new FrameReassembler();
        var payload = new byte[8000];
        var header = Header(0, 4096);
        header.PayloadLength = 8000;
        for (ushort i = 0; i < 1200; i++)
        {
            header.Index = i;
            reassembler.Add(header, payload, TimeSpan.Zero);
        }
        Assert.True(reassembler.PacketsRejected > 100);
    }

    // ───────────────────────── Salto de FrameId ─────────────────────────

    [Fact]
    public void Salto_de_um_bilhao_de_ids_termina_rapido_e_ressincroniza()
    {
        var reassembler = new FrameReassembler();
        Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 0, Frame(4000), 0, true));
        // O frame 1 fica incompleto (só o primeiro pacote), e chega um id 1e9 à frente.
        var partial = Packetizer.Packetize(MediaPacketType.Video, 1, Frame(4000), 0, false);
        reassembler.Add(partial[0].Header, partial[0].Payload.Span, TimeSpan.FromMilliseconds(1));

        var watch = Stopwatch.StartNew();
        var far = Packetizer.Packetize(MediaPacketType.Video, 1_000_000_000, Frame(4000, 2), 0, true);
        var ready = Feed(reassembler, far, 2);
        // Um keyframe completo com id muito à frente (SkipToKeyframe) e os Tick seguintes também não podem demorar.
        reassembler.Tick(TimeSpan.FromMilliseconds(500));
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds < 200, $"levou {watch.ElapsedMilliseconds} ms");
        Assert.Equal(1, reassembler.Resyncs);
        var frame = Assert.Single(ready);
        Assert.Equal(1_000_000_000u, frame.FrameId);
        Assert.True(frame.Keyframe);
    }

    [Fact]
    public void Salto_de_2_elevado_a_31_tambem_termina_rapido()
    {
        var reassembler = new FrameReassembler();
        Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 10, Frame(2000), 0, true));
        var watch = Stopwatch.StartNew();
        var jump = Packetizer.Packetize(MediaPacketType.Video, int.MaxValue - 5u, Frame(2000), 0, true);
        Feed(reassembler, jump, 5);
        reassembler.Tick(TimeSpan.FromSeconds(1));
        Assert.True(watch.ElapsedMilliseconds < 200);
        Assert.Equal(1, reassembler.Resyncs);
    }

    [Fact]
    public void Host_reiniciado_com_ids_pequenos_nao_fica_ignorado_para_sempre()
    {
        var reassembler = new FrameReassembler();
        for (uint id = 50_000; id < 50_005; id++) Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, id, Frame(2000), 0, id == 50_000));
        // O host reiniciou e recomeça do id 0 com um keyframe.
        var ready = Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 0, Frame(2000, 9), 0, true), 100);
        var frame = Assert.Single(ready);
        Assert.Equal(0u, frame.FrameId);
        Assert.Equal(1, reassembler.Resyncs);
        // E os seguintes entregam em ordem.
        var next = Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 1, Frame(2000, 10), 0, false), 101);
        Assert.Equal(1u, Assert.Single(next).FrameId);
    }

    [Fact]
    public void Pacote_atrasado_dentro_de_1024_frames_continua_sendo_ignorado()
    {
        var reassembler = new FrameReassembler();
        for (uint id = 100; id < 110; id++) Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, id, Frame(2000), 0, id == 100));
        var late = Packetizer.Packetize(MediaPacketType.Video, 105, Frame(2000), 0, false);
        Assert.Empty(Feed(reassembler, late, 50));
        Assert.Equal(0, reassembler.Resyncs);
    }

    [Fact]
    public void Salto_pequeno_de_ids_nao_ressincroniza()
    {
        var reassembler = new FrameReassembler();
        Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 0, Frame(2000), 0, true));
        Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 500, Frame(2000), 0, true), 10);
        Assert.Equal(0, reassembler.Resyncs);
    }

    [Fact]
    public void Resync_marca_lacuna_para_o_viewer_pedir_keyframe()
    {
        var reassembler = new FrameReassembler();
        Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 0, Frame(2000), 0, true));
        var ready = Feed(reassembler, Packetizer.Packetize(MediaPacketType.Video, 5_000_000, Frame(2000), 0, false), 10);
        Assert.True(Assert.Single(ready).AfterGap);
    }

    // ───────────────────────── Alocação e pool ─────────────────────────

    [Fact]
    public void Frames_continuam_identicos_com_buffers_reaproveitados_e_FEC()
    {
        var reassembler = new FrameReassembler();
        var ready = new List<AssembledFrame>();
        var expected = new Dictionary<uint, byte[]>();
        double ms = 0;
        for (uint id = 0; id < 200; id++)
        {
            var data = Frame(5_000 + (int)(id % 7) * 913, (int)id);
            expected[id] = data;
            var chunks = Packetizer.Packetize(MediaPacketType.Video, id, data, 0, id % 30 == 0, fecGroupSize: 5, spreadFec: id % 2 == 0);
            // Perde um pacote de dados por frame em alguns frames: o FEC reconstrói.
            var drop = id % 3 == 0 ? chunks.FindIndex(c => c.Header.Type == MediaPacketType.Video && c.Header.Index == 2) : -1;
            for (var i = 0; i < chunks.Count; i++)
            {
                if (i == drop) continue;
                reassembler.Add(chunks[i].Header, chunks[i].Payload.Span, TimeSpan.FromMilliseconds(ms += 0.05), ready);
            }
        }
        Assert.Equal(200, ready.Count);
        foreach (var frame in ready) Assert.Equal(expected[frame.FrameId], frame.Data);
        Assert.True(reassembler.PacketsRecoveredByFec > 0);
    }

    [Fact]
    public void Alocacao_por_pacote_fica_perto_do_proprio_frame_entregue()
    {
        const int Frames = 400;
        var frameBytes = Frame(100_000);
        var chunks = new List<MediaChunk>();
        for (uint f = 0; f < Frames; f++)
            chunks.AddRange(Packetizer.Packetize(MediaPacketType.Video, f, frameBytes, 0, f % 60 == 0, fecGroupSize: 10, spreadFec: true));

        long Measure(bool reuseList)
        {
            var reassembler = new FrameReassembler();
            var ready = new List<AssembledFrame>(4);
            // Aquece (JIT, pool).
            for (var i = 0; i < 300; i++) reassembler.Add(chunks[i].Header, chunks[i].Payload.Span, TimeSpan.Zero, ready);
            reassembler = new FrameReassembler();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var ms = 0.0;
            foreach (var chunk in chunks)
            {
                var now = TimeSpan.FromMilliseconds(ms += 0.1);
                if (reuseList)
                {
                    ready.Clear();
                    reassembler.Add(chunk.Header, chunk.Payload.Span, now, ready);
                }
                else reassembler.Add(chunk.Header, chunk.Payload.Span, now);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var viaLista = Measure(reuseList: false);
        var reaproveitando = Measure(reuseList: true);
        output.WriteLine($"{chunks.Count} pacotes, {Frames} frames de {frameBytes.Length} bytes (a entrega de cada frame já custa {frameBytes.Length} bytes)");
        output.WriteLine($"com List nova por pacote: {viaLista / (double)chunks.Count:0} B/pacote; lista reaproveitada: {reaproveitando / (double)chunks.Count:0} B/pacote");

        // Antes da mudança: ~2.270 B/pacote (cópia de cada pedaço + lista + frame entregue). Agora só o frame entregue (~1.040 B/pacote).
        Assert.True(reaproveitando / (double)chunks.Count < 1_300, $"{reaproveitando / (double)chunks.Count:0} B por pacote");
        Assert.True(reaproveitando < viaLista);
    }
}
