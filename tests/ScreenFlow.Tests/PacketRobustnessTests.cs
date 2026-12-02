using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using ScreenFlow.Core.Files;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.5.0) Tudo que chega da rede é lixo até provar o contrário: qualquer PC da rede do Radmin pode mandar um pacote
/// torto, cortado ou de propósito malicioso. Aqui cada leitor de pacote e de arquivo da 1.5.0 (servidores por rede,
/// chat privado, arquivos, mensagens de voz e figurinhas) recebe bytes aleatórios e versões cortadas e mexidas de
/// dados válidos, e a regra é sempre a mesma: devolver "não" sem lançar exceção e sem travar.
/// </summary>
public class PacketRobustnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 20, 0, 0, TimeSpan.Zero);
    private static readonly Guid Me = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Other = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa");

    // ───────────────────────── Amostras válidas ─────────────────────────

    private static byte[] Png(int width, int height)
    {
        var data = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };
        data.AddRange("IHDR"u8.ToArray());
        var size = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(size, width);
        BinaryPrimitives.WriteInt32BigEndian(size.AsSpan(4), height);
        data.AddRange(size);
        data.AddRange(new byte[] { 8, 6, 0, 0, 0, 1, 2, 3, 4 });
        data.AddRange(Enumerable.Repeat((byte)7, 40));
        return [.. data];
    }

    private static byte[] StickerFile()
    {
        var audio = VoiceNote.Encode(Enumerable.Range(0, 20).Select(i => Enumerable.Repeat((byte)(i + 1), 60).ToArray()).ToList(), [10, 200, 30]);
        return Sticker.Write(64, 48, [new StickerFrame(100, 0, 0, 64, 48, StickerFrameFormat.Png, Png(64, 48)), new StickerFrame(80, 0, 0, 64, 48, StickerFrameFormat.Png, Png(64, 48))],
            loops: 2, audio: audio, audioDelayMs: 100);
    }

    private static byte[] VoiceFile()
        => VoiceNote.Encode(Enumerable.Range(0, 40).Select(i => Enumerable.Repeat((byte)(i % 200 + 1), 60).ToArray()).ToList(),
            Enumerable.Range(0, VoiceNote.WaveformBars).Select(i => (byte)(i * 3)).ToArray());

    private static string HexId(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static ChatFile SampleFile() => new(HexId(16), "fotos.zip", 123_456_789, HexId(32), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        47803, FileNames.KindOf("fotos.zip"), 0, ["26.1.2.3", "100.64.0.9"]);

    private static ChatVoice SampleVoice(bool withKey) => new(HexId(16), 37_000, 12_340, Enumerable.Range(0, VoiceNote.WaveformBars).Select(i => (byte)i).ToArray(),
        withKey ? RandomNumberGenerator.GetBytes(32) : null);

    private static ChatSticker SampleSticker(bool withKey) => new(HexId(16), 180_000, 512, 400, true, 3_500, "Gato dançando", withKey ? RandomNumberGenerator.GetBytes(32) : null);

    private static byte[] Body(byte[] packet) => RoomPacket.Body(packet).ToArray();

    // ───────────────────────── Os leitores ─────────────────────────

    /// <summary>Cada leitor, com o nome (para a mensagem de erro) e as amostras válidas de onde sair as versões estragadas.</summary>
    private static IEnumerable<(string Name, Action<byte[]> Read, byte[][] Valid)> Readers()
    {
        var peers = new[] { new RoomPeerHint(Other, new IPEndPoint(IPAddress.Parse("26.0.0.7"), 47802)) };
        var channels = new SpaceChannelTable();
        channels.Create(RoomChannelKind.Text, "memes", Me, Now, out _);
        channels.Create(RoomChannelKind.Voice, "festa", Me, Now, out _);
        var chatBase = new RoomChatMessage(Me, "Kayky", 7, Now, "oi", Channel: "memes");
        var key = RandomNumberGenerator.GetBytes(32);
        using var ana = DirectIdentity.Create();
        using var bia = DirectIdentity.Create();
        using var exchange = new RoomKeyExchange();
        var pair = ana.PairKey(bia.PublicKey, Me, Other)!;
        var direct = DirectCrypto.SealMessage(pair, Me, Other, 9, Now,
            new DirectPayload("oi 🎮", null, SampleFile(), SampleVoice(true), SampleSticker(true)));
        var ack = DirectCrypto.SealAck(pair, Me, Other, 9);
        var seal = RoomSeal.Seal(RoomPacket.Leave(Me), Me, RoomKeys.Tag(key), 1, RoomKeys.Key(key, 1));
        var voicePacket = new byte[RoomPacket.MaximumSize];
        var voiceLength = RoomPacket.WriteVoice(voicePacket, Me, 5, 120, new byte[40], new byte[40]);
        var chunk = new byte[RoomPacket.MaximumSize];
        var chunkLength = RoomPacket.WriteBlobChunk(chunk, Me, RandomNumberGenerator.GetBytes(RoomBlob.IdBytes), new byte[900], 0);

        yield return ("Chat com arquivo", b => RoomPacket.TryReadChat(b, out _), [Body(RoomPacket.Chat(Me, chatBase with { File = SampleFile(), Text = "x" }))]);
        yield return ("Chat com voz", b => RoomPacket.TryReadChat(b, out _), [Body(RoomPacket.Chat(Me, chatBase with { Voice = SampleVoice(false), Text = "x" }))]);
        yield return ("Chat com figurinha", b => RoomPacket.TryReadChat(b, out _), [Body(RoomPacket.Chat(Me, chatBase with { Sticker = SampleSticker(false), Text = "x" }))]);
        yield return ("Confirmação do chat", b => RoomPacket.TryReadChatAck(b, out _, out _), [Body(RoomPacket.ChatAck(Me, Other, 7))]);
        yield return ("Presença com canais e chave", b => RoomPacket.TryReadPresence(b, out _), [Body(RoomPacket.Presence(Me, new RoomPresence("Kayky", "1.5.0", PresenceFlags.None,
            IdentityKey: bia.PublicKey, VoiceChannel: "festa", Channels: new ValueList<RoomChannel>([new RoomChannel(RoomChannelKind.Text, "memes")]))))]);
        yield return ("Lista de PCs do servidor", b => RoomPacket.TryReadPeerList(b, out _), [Body(RoomPacket.PeerList(Me, peers))]);
        yield return ("Tabela de canais do servidor", b => RoomPacket.TryReadChannelTable(b, out _), RoomPacket.ChannelTable(Me, channels.Snapshot()).Select(Body).ToArray());
        yield return ("Operação de canal", b => RoomPacket.TryReadChannelOp(b, out _, out _, out _),
            [Body(RoomPacket.ChannelOp(Me, RoomChannelOperation.Rename, RoomChannelKind.Text, "memes", "memes 2"))]);
        yield return ("Anúncio do servidor", b => RoomPacket.TryReadServerInfo(b, out _), [Body(RoomPacket.ServerInfo(Me, new RoomServerInfo("Amigos", "1.5.0", HexId(8), true, true, 3, 1)))]);
        yield return ("Sondagem do servidor", b => RoomPacket.TryReadServerProbe(b, out _, out _), [Body(RoomPacket.ServerProbe(Me, "1.5.0", RoomPacket.ServerProof("senha", "abc", Me)))]);
        yield return ("Repasse do servidor", b => RoomPacket.TryReadRelay(b, Me, out _, out _), [Body(RoomPacket.Relay(Me, RoomPacket.Leave(Me), [Other]))]);
        yield return ("Troca de chave da sala", b => RoomPacket.TryReadRekey(b, out _, out _, out _, out _), [Body(RoomPacket.Rekey(Me, Other, 3, exchange.PublicKey, new byte[RoomSeal.NonceBytes + RoomKeys.SecretBytes + RoomSeal.TagBytes]))]);
        yield return ("Lista de membros", b => RoomPacket.TryReadRoster(b, out _, out _), [Body(RoomPacket.Roster(Me, true, [Me, Other]))]);
        yield return ("Pedido de anexo", b => RoomPacket.TryReadBlobRequest(b, out _, out _), [Body(RoomPacket.BlobRequest(Me, HexId(16), [0, 2, 5]))]);
        yield return ("Parte de anexo", b => RoomPacket.TryReadBlobChunk(b, out _, out _, out _, out _), [RoomPacket.Body(chunk.AsSpan(0, chunkLength)).ToArray()]);
        yield return ("Voz da sala", b => RoomPacket.TryReadVoice(b, out _, out _, out _, out _), [RoomPacket.Body(voicePacket.AsSpan(0, voiceLength)).ToArray()]);
        yield return ("Cabeçalho do pacote", b => RoomPacket.TryReadHeader(b, out _, out _), [RoomPacket.Leave(Me)]);
        yield return ("Prefixo do pacote lacrado", b => RoomSeal.TryReadPrefix(b, out _, out _), [seal]);
        yield return ("Abrir pacote lacrado", b => RoomSeal.TryOpen(b, Me, RoomKeys.Key(key, 1)), [seal]);
        yield return ("Mensagem privada (destino)", b => DirectCrypto.TryReadRecipient(b, out _), [direct]);
        yield return ("Mensagem privada (abrir)", b => DirectCrypto.TryOpenMessage(pair, Me, Other, b, out _, out _, out _), [direct]);
        yield return ("Confirmação privada", b => DirectCrypto.TryOpenAck(pair, Me, Other, b, out _), [ack]);
        yield return ("Anexo privado", b => DirectCrypto.OpenBlob(b, key), [DirectCrypto.SealBlob(new byte[300]).Sealed]);
        yield return ("Campo do arquivo", b => ChatFiles.TryDecode(b, out _), [ChatFiles.Encode(SampleFile())]);
        yield return ("Campo da voz (sala)", b => ChatVoices.TryDecode(b, false, out _), [ChatVoices.Encode(SampleVoice(false), false)]);
        yield return ("Campo da voz (privada)", b => ChatVoices.TryDecode(b, true, out _), [ChatVoices.Encode(SampleVoice(true), true)]);
        yield return ("Campo da figurinha (sala)", b => ChatStickers.TryDecode(b, false, out _), [ChatStickers.Encode(SampleSticker(false), false)]);
        yield return ("Campo da figurinha (privada)", b => ChatStickers.TryDecode(b, true, out _), [ChatStickers.Encode(SampleSticker(true), true)]);
        yield return ("Arquivo da mensagem de voz", b => VoiceNote.TryDecode(b), [VoiceFile()]);
        yield return ("Arquivo da figurinha", b => Sticker.TryRead(b), [StickerFile()]);
        yield return ("Pedido de download", b => FileTransferProtocol.TryReadRequest(b, out _, out _, out _, out _),
            [FileTransferProtocol.Request(RandomNumberGenerator.GetBytes(16), 4096, RandomNumberGenerator.GetBytes(16), key)]);
        yield return ("Resposta de download", b => FileTransferProtocol.TryReadResponse(b, out _, out _, out _),
            [FileTransferProtocol.Response(FileTransferStatus.Ok, 123_456, RandomNumberGenerator.GetBytes(16))]);
        yield return ("Convite do servidor", b => SpaceInvite.TryParse(System.Text.Encoding.UTF8.GetString(b), out _), [System.Text.Encoding.UTF8.GetBytes(SpaceInvite.Create("Família").ToCode())]);
    }

    private static IEnumerable<byte[]> Damaged(byte[] valid, Random random)
    {
        yield return [];
        yield return [0];
        for (var length = 0; length < valid.Length; length += Math.Max(1, valid.Length / 120)) yield return valid[..length];
        yield return valid[..^1];
        for (var i = 0; i < 250; i++)
        {
            var copy = (byte[])valid.Clone();
            var edits = random.Next(1, 4);
            for (var e = 0; e < edits; e++)
            {
                var at = random.Next(copy.Length);
                copy[at] = random.Next(4) switch { 0 => 0x00, 1 => 0xFF, 2 => 0x7F, _ => (byte)random.Next(256) };
            }
            yield return copy;
        }
        // Uma cauda de lixo e dois pacotes colados um no outro.
        yield return [.. valid, .. RandomNumberGenerator.GetBytes(64)];
        yield return [.. valid, .. valid];
    }

    [Fact]
    public void EveryReaderTakesDamagedPacketsWithoutThrowing()
    {
        var random = new Random(1502);
        var checkedReaders = 0;
        foreach (var (name, read, samples) in Readers())
        {
            Assert.NotEmpty(samples);
            foreach (var valid in samples)
            {
                Assert.NotEmpty(valid);
                // A amostra boa passa pelo leitor sem erro (garante que o teste lê de verdade e não só falha direto).
                var exception = Record.Exception(() => read(valid));
                Assert.True(exception is null, $"{name}: a amostra válida lançou {exception}");
                foreach (var damaged in Damaged(valid, random))
                {
                    exception = Record.Exception(() => read(damaged));
                    Assert.True(exception is null, $"{name}: {damaged.Length} bytes lançou {exception}");
                }
            }
            checkedReaders++;
        }
        Assert.True(checkedReaders >= 30);
    }

    [Fact]
    public void EveryReaderTakesRandomBytesWithoutThrowing()
    {
        var random = new Random(47802);
        foreach (var (name, read, _) in Readers())
        {
            for (var round = 0; round < 600; round++)
            {
                var data = new byte[random.Next(0, round % 7 == 0 ? 3000 : 120)];
                random.NextBytes(data);
                var exception = Record.Exception(() => read(data));
                Assert.True(exception is null, $"{name}: {data.Length} bytes aleatórios lançaram {exception}");
            }
        }
    }

    // ───────────────────────── Números que mentem ─────────────────────────

    [Fact]
    public void ABrokenFieldNeverAcceptsWhatTheValidatorWouldRefuse()
    {
        // Se o leitor diz "sim", o que ele entrega tem que passar na validação: nada de nome com "..", tamanho absurdo ou
        // porta zero entrando no app só porque o campo estava "bem formado".
        var random = new Random(7);
        var valid = ChatFiles.Encode(SampleFile());
        var accepted = 0;
        foreach (var damaged in Damaged(valid, random))
        {
            if (!ChatFiles.TryDecode(damaged, out var file)) continue;
            accepted++;
            Assert.True(file.IsValid, $"O leitor aceitou um arquivo inválido: {file.Name} / {file.Size} / porta {file.Port}");
            Assert.Equal(FileNames.Clean(file.Name), file.Name);
        }
        Assert.True(accepted > 0, "Nenhuma versão mexida passou: o teste não está exercitando o caminho de sucesso.");

        foreach (var damaged in Damaged(ChatVoices.Encode(SampleVoice(false), false), random))
        {
            if (!ChatVoices.TryDecode(damaged, false, out var voice)) continue;
            Assert.InRange(voice.DurationMs, 1, VoiceNote.MaxDurationMs);
            Assert.Equal(VoiceNote.WaveformBars, voice.Waveform.Length);
        }

        foreach (var damaged in Damaged(ChatStickers.Encode(SampleSticker(false), false), random))
        {
            if (!ChatStickers.TryDecode(damaged, false, out var sticker)) continue;
            Assert.True(sticker.Name.Length <= ChatSticker.MaxNameLength);
            Assert.True(sticker.Width > 0 && sticker.Height > 0);
        }
    }

    [Fact]
    public void FilesThatLieAboutTheirSizeAreNotTrusted()
    {
        // Contêiner de mensagem de voz dizendo ter milhões de quadros e figurinha dizendo ter milhões de pixels: o leitor
        // confere o que declara contra o que veio e contra os limites, sem alocar o que o cabeçalho pede.
        var voice = VoiceFile();
        var lying = (byte[])voice.Clone();
        for (var offset = 4; offset < Math.Min(17, lying.Length); offset++)
        {
            var copy = (byte[])lying.Clone();
            copy[offset] = 0xFF;
            var started = DateTime.UtcNow;
            var note = VoiceNote.TryDecode(copy);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
            if (note is not null) Assert.True(note.Packets.Count <= VoiceNote.MaxFrames);
        }

        var sticker = StickerFile();
        for (var offset = 4; offset < Math.Min(40, sticker.Length); offset++)
        {
            var copy = (byte[])sticker.Clone();
            copy[offset] = 0xFF;
            var started = DateTime.UtcNow;
            var read = Sticker.TryRead(copy);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
            if (read is not null) Assert.True(read.Frames.Count <= Sticker.MaxFrames && read.Width <= Sticker.MaxSide && read.Height <= Sticker.MaxSide);
        }
    }

    [Fact]
    public void AnotherPersonsPacketsNeverOpenWithoutTheirKey()
    {
        using var ana = DirectIdentity.Create();
        using var bia = DirectIdentity.Create();
        using var eve = DirectIdentity.Create();
        var pair = ana.PairKey(bia.PublicKey, Me, Other)!;
        var body = DirectCrypto.SealMessage(pair, Me, Other, 1, Now, new DirectPayload("segredo"));

        // Quem está no meio (a Eve) tem a chave dela com cada um, nunca a da conversa.
        Assert.NotEqual(pair, eve.PairKey(bia.PublicKey, Me, Other));
        Assert.NotEqual(pair, eve.PairKey(ana.PublicKey, Me, Other));
        var wrong = eve.PairKey(bia.PublicKey, Me, Other)!;
        Assert.False(DirectCrypto.TryOpenMessage(wrong, Me, Other, body, out _, out _, out _));
        Assert.False(DirectCrypto.TryOpenAck(wrong, Me, Other, DirectCrypto.SealAck(pair, Me, Other, 1), out _));
        Assert.Null(DirectCrypto.OpenBlob(DirectCrypto.SealBlob([1, 2, 3, 4]).Sealed, wrong));
        // Chaves de tamanho errado ou de pessoa nenhuma não podem derrubar o app.
        Assert.Null(ana.PairKey("lixo", Me, Other));
        Assert.Null(ana.PairKey(string.Empty, Me, Other));
        Assert.Null(ana.PairKey(Convert.ToBase64String(new byte[65]), Me, Other));
    }
}
