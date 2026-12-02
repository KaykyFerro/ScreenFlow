using System.Buffers.Binary;
using System.Security.Cryptography;
using ScreenFlow.Core.Files;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.5.0) Mensagens de voz: o arquivo (quadros Opus num contêiner simples), a forma da onda, o campo novo da mensagem
/// do chat e da conversa privada, a pasta do chat guardado, as já ouvidas e a velocidade.
/// </summary>
public sealed class VoiceNoteTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sf-voice-" + Guid.NewGuid().ToString("N"));

    public VoiceNoteTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Quadros "Opus" de mentira (o contêiner não abre o Opus; quem abre é o decodificador, no Windows).</summary>
    private static List<byte[]> Packets(int count, int size = 60)
        => Enumerable.Range(0, count).Select(i => Enumerable.Repeat((byte)(i % 251 + 1), size).ToArray()).ToList();

    private static byte[] Waveform(int bars = VoiceNote.WaveformBars) => Enumerable.Range(0, bars).Select(i => (byte)(i * 5)).ToArray();

    private static ChatVoice SampleVoice(bool withKey = false, int durationMs = 12_340)
        => new(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), 37_000, durationMs, Waveform(),
            withKey ? RandomNumberGenerator.GetBytes(32) : null);

    // ───────────────────────── O arquivo ─────────────────────────

    [Fact]
    public void TheFileRoundTrips()
    {
        var packets = Packets(150, 61);
        var data = VoiceNote.Encode(packets, Waveform());
        var note = VoiceNote.TryDecode(data);
        Assert.NotNull(note);
        Assert.Equal(150 * VoiceNote.FrameMs, note.DurationMs);
        Assert.Equal(Waveform(), note.Waveform);
        Assert.Equal(150, note.Packets.Count);
        for (var i = 0; i < packets.Count; i++) Assert.True(note.Packets[i].Span.SequenceEqual(packets[i]));
        // Cabeçalho de 17 bytes, as barras e 2 bytes de tamanho por quadro: nada a mais.
        Assert.Equal(17 + VoiceNote.WaveformBars + 150 * (2 + 61), data.Length);
    }

    [Fact]
    public void AMinuteAt24KbpsIsSmall()
    {
        // 24 kbps = 60 bytes a cada 20 ms: um minuto fica perto de 190 KB, cinco minutos cabem com folga no limite.
        var minute = VoiceNote.Encode(Packets(3000, 60), Waveform());
        Assert.InRange(minute.Length, 180_000, 200_000);
        Assert.True(VoiceNote.Encode(Packets(VoiceNote.MaxFrames, 60), Waveform()).Length < VoiceNote.MaxBytes);
        Assert.True(VoiceNote.MaxBytes + 28 <= RoomBlob.MaxImageBytes); // cifrada (privada) ainda cabe como arquivo da sala
    }

    [Fact]
    public void WhatComesFromAnotherPcIsChecked()
    {
        var good = VoiceNote.Encode(Packets(20), Waveform(10));
        Assert.NotNull(VoiceNote.TryDecode(good));

        Assert.Null(VoiceNote.TryDecode(good.AsMemory(0, good.Length - 1))); // cortado
        Assert.Null(VoiceNote.TryDecode(good.Concat(new byte[] { 0 }).ToArray())); // sobrando no fim
        Assert.Null(VoiceNote.TryDecode(Array.Empty<byte>()));

        var magic = (byte[])good.Clone();
        magic[0] = (byte)'X';
        Assert.Null(VoiceNote.TryDecode(magic));

        var version = (byte[])good.Clone();
        version[4] = 9;
        Assert.Null(VoiceNote.TryDecode(version));

        var duration = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32BigEndian(duration.AsSpan(8), 999_999); // a duração não bate com os quadros
        Assert.Null(VoiceNote.TryDecode(duration));

        var count = (byte[])good.Clone();
        BinaryPrimitives.WriteInt32BigEndian(count.AsSpan(12), int.MaxValue);
        Assert.Null(VoiceNote.TryDecode(count));

        var bars = (byte[])good.Clone();
        bars[16] = VoiceNote.WaveformBars + 1;
        Assert.Null(VoiceNote.TryDecode(bars));

        var packet = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(17 + 10), 0); // um quadro vazio
        Assert.Null(VoiceNote.TryDecode(packet));
    }

    [Fact]
    public void BadInputIsRefusedWhenWriting()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VoiceNote.Encode([], Waveform()));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoiceNote.Encode(Packets(VoiceNote.MaxFrames + 1), Waveform()));
        Assert.Throws<ArgumentOutOfRangeException>(() => VoiceNote.Encode(Packets(3), Waveform(VoiceNote.WaveformBars + 1)));
        Assert.Throws<ArgumentException>(() => VoiceNote.Encode([new byte[VoiceNote.MaxPacketBytes + 1]], Waveform()));
        Assert.Throws<ArgumentException>(() => VoiceNote.Encode([Array.Empty<byte>()], Waveform()));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(499, "0:00")]
    [InlineData(500, "0:01")]
    [InlineData(7_400, "0:07")]
    [InlineData(59_600, "1:00")]
    [InlineData(92_000, "1:32")]
    [InlineData(300_000, "5:00")]
    [InlineData(-5, "0:00")]
    public void ClockReadsLikeWhatsApp(int milliseconds, string expected) => Assert.Equal(expected, VoiceNote.Clock(milliseconds));

    // ───────────────────────── Gravando ─────────────────────────

    [Fact]
    public void LevelGoesFromSilenceToFullScale()
    {
        Assert.Equal(0, VoiceNoteBuilder.Level(new float[960]));
        Assert.Equal(0, VoiceNoteBuilder.Level([]));
        var full = Enumerable.Repeat(1f, 960).ToArray();
        Assert.Equal(1, VoiceNoteBuilder.Level(full), 3);
        // −26 dBFS (uma fala normal depois do ajuste automático) fica no meio.
        var speech = Enumerable.Repeat((float)Math.Pow(10, -26 / 20.0), 960).ToArray();
        Assert.Equal(0.5, VoiceNoteBuilder.Level(speech), 2);
    }

    [Fact]
    public void BuilderMakesTheFileTheWaveformAndStopsAtTheLimit()
    {
        var builder = new VoiceNoteBuilder();
        var loud = Enumerable.Repeat(0.3f, 960).ToArray();
        var quiet = new float[960];
        for (var i = 0; i < 100; i++) Assert.True(builder.Add(new byte[50], i % 2 == 0 ? loud : quiet));
        Assert.Equal(2000, builder.DurationMs);
        Assert.Equal(100, builder.Frames);
        Assert.False(builder.Add(Array.Empty<byte>(), loud)); // quadro vazio não entra
        Assert.Equal(100, builder.Frames);

        var note = VoiceNote.TryDecode(builder.Build());
        Assert.NotNull(note);
        Assert.Equal(2000, note.DurationMs);
        Assert.Equal(VoiceNote.WaveformBars, note.Waveform.Length);
        Assert.Equal(builder.Waveform(), note.Waveform);

        var full = new VoiceNoteBuilder();
        var frames = 0;
        while (full.Add(new byte[2], quiet)) frames++;
        Assert.Equal(VoiceNote.MaxFrames, frames);
        Assert.True(full.IsFull);
        Assert.Equal(VoiceNote.MaxDurationMs, full.DurationMs);

        builder.Clear();
        Assert.Equal(0, builder.Frames);
        Assert.Equal(0, builder.LastLevel);
    }

    [Fact]
    public void BigPacketsStopBeforeTheFileGetsTooBig()
    {
        var builder = new VoiceNoteBuilder();
        var samples = new float[960];
        while (builder.Add(new byte[VoiceNote.MaxPacketBytes], samples)) { }
        Assert.True(builder.IsFull);
        Assert.True(builder.Frames < VoiceNote.MaxFrames);
        Assert.True(builder.Build().Length <= VoiceNote.MaxBytes);
    }

    [Fact]
    public void WaveformTakesThePeakOfEachPieceAndLiftsQuietRecordings()
    {
        // 96 quadros em 48 barras: cada barra é o maior de dois.
        var levels = Enumerable.Range(0, 96).Select(i => i % 2 == 0 ? 0.1f : 0.9f).ToList();
        var bars = VoiceNoteBuilder.Bars(levels, 48);
        Assert.Equal(48, bars.Length);
        Assert.All(bars, b => Assert.InRange(b, 229, 230)); // 0,9 de 255

        // Uma gravação baixa (pico 0,3) aparece com altura: o desenho da fala, não o volume absoluto.
        var quiet = Enumerable.Range(0, 48).Select(i => i == 10 ? 0.3f : 0.15f).ToList();
        var lifted = VoiceNoteBuilder.Bars(quiet, 48);
        Assert.InRange(lifted[10], 229, 230);
        Assert.InRange(lifted[0], 114, 115);

        // Menos quadros que barras: uma barra por quadro. Silêncio total fica no chão.
        Assert.Equal(3, VoiceNoteBuilder.Bars([0.5f, 0.6f, 0.7f], 48).Length);
        Assert.All(VoiceNoteBuilder.Bars(Enumerable.Repeat(0f, 100).ToList(), 48), b => Assert.Equal(0, b));
        Assert.Empty(VoiceNoteBuilder.Bars([], 48));
    }

    [Fact]
    public void LiveBarsStayPutWhileTheRecordingGrows()
    {
        var all = Enumerable.Range(0, 23).Select(i => i / 100f).ToArray(); // 23 quadros gravados até agora
        var recent = all[^12..]; // a gravação devolve só os últimos 12
        var bars = VoiceNoteBuilder.LiveBars(recent, totalFrames: 23, framesPerBar: 5, bars: 10);
        // Barras dos quadros 15–19 e 20–22 (a última ainda enchendo); a 10–14 já não está toda nos últimos 12.
        Assert.Equal(2, bars.Length);
        Assert.Equal((byte)Math.Round(0.19 * 255), bars[0]);
        Assert.Equal((byte)Math.Round(0.22 * 255), bars[1]);

        // Um quadro depois, as barras antigas não mudam (contadas desde o começo da gravação).
        var more = Enumerable.Range(0, 24).Select(i => i / 100f).ToArray();
        var next = VoiceNoteBuilder.LiveBars(more[^14..], totalFrames: 24, framesPerBar: 5, bars: 10);
        Assert.Equal(bars[0], next[^2]);

        // Cabe só o tanto pedido, ficando as mais novas.
        var many = VoiceNoteBuilder.LiveBars(Enumerable.Repeat(0.5f, 100).ToArray(), 100, 5, 4);
        Assert.Equal(4, many.Length);
        Assert.Empty(VoiceNoteBuilder.LiveBars([], 0, 5, 10));
    }

    // ───────────────────────── Velocidade ─────────────────────────

    [Fact]
    public void SpeedButtonGoesOneOneAndAHalfTwo()
    {
        Assert.Equal(1.5, VoiceNote.NextSpeed(1));
        Assert.Equal(2, VoiceNote.NextSpeed(1.5));
        Assert.Equal(1, VoiceNote.NextSpeed(2));
        Assert.Equal(1, VoiceNote.CleanSpeed(double.NaN));
        Assert.Equal(2, VoiceNote.CleanSpeed(7));
        Assert.Equal(1.5, VoiceNote.CleanSpeed(1.4));
        Assert.Equal("1×", VoiceNote.SpeedText(1));
        Assert.Equal("1,5×", VoiceNote.SpeedText(1.5));
        Assert.Equal("2×", VoiceNote.SpeedText(2));
    }

    [Fact]
    public void SpeedIsSavedCleaned()
    {
        var settings = new AppSettings { VoiceNoteSpeed = 9 };
        settings.Normalize();
        Assert.Equal(2, settings.VoiceNoteSpeed);
        settings.VoiceNoteSpeed = double.PositiveInfinity;
        settings.Normalize();
        Assert.Equal(1, settings.VoiceNoteSpeed);
    }

    // ───────────────────────── Na mensagem ─────────────────────────

    [Fact]
    public void VoiceFieldRoundTripsWithAndWithoutTheKey()
    {
        var open = SampleVoice();
        Assert.True(ChatVoices.TryDecode(ChatVoices.Encode(open, withKey: false), withKey: false, out var back));
        Assert.Equal(open.Id, back.Id);
        Assert.Equal(open.Size, back.Size);
        Assert.Equal(open.DurationMs, back.DurationMs);
        Assert.Equal(open.Waveform, back.Waveform);
        Assert.Null(back.Key);

        var secret = SampleVoice(withKey: true);
        Assert.True(ChatVoices.TryDecode(ChatVoices.Encode(secret, withKey: true), withKey: true, out var opened));
        Assert.Equal(secret.Key, opened.Key);
        // Sem a chave quando ela é pedida (ou o contrário), não lê.
        Assert.False(ChatVoices.TryDecode(ChatVoices.Encode(open, withKey: false), withKey: true, out _));
        Assert.Throws<ArgumentException>(() => ChatVoices.Encode(open, withKey: true));
    }

    [Fact]
    public void BrokenVoiceFieldsAreRejected()
    {
        var encoded = ChatVoices.Encode(SampleVoice(), withKey: false);
        Assert.False(ChatVoices.TryDecode(encoded.AsSpan(0, 20), false, out _));
        Assert.False(ChatVoices.TryDecode(encoded.Concat(new byte[] { 1 }).ToArray(), false, out _));
        var longer = (byte[])encoded.Clone();
        BinaryPrimitives.WriteInt32BigEndian(longer.AsSpan(20), VoiceNote.MaxDurationMs + 1); // mais de 5 minutos
        Assert.False(ChatVoices.TryDecode(longer, false, out _));
        var bigger = (byte[])encoded.Clone();
        BinaryPrimitives.WriteInt32BigEndian(bigger.AsSpan(16), RoomBlob.MaxImageBytes + 1);
        Assert.False(ChatVoices.TryDecode(bigger, false, out _));
        Assert.False(SampleVoice() with { Id = "../../x" } is { IsValid: true });
        Assert.False(SampleVoice() with { DurationMs = 0 } is { IsValid: true });
        Assert.False(SampleVoice() with { Key = new byte[5] } is { IsValid: true });
    }

    [Fact]
    public void ChatMessageCarriesTheVoiceAndOldVersionsSeeAPlaceholder()
    {
        var voice = SampleVoice(durationMs: 83_000);
        var message = new RoomChatMessage(Guid.NewGuid(), "Bruno", 3, DateTimeOffset.UtcNow, string.Empty, Channel: "jogos", Voice: voice);
        var packet = RoomPacket.Chat(Guid.NewGuid(), message);
        Assert.True(packet.Length <= RoomPacket.MaximumSize);
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(packet), out var back));
        Assert.NotNull(back.Voice);
        Assert.Equal(voice.Id, back.Voice.Id);
        Assert.Equal(voice.Waveform, back.Voice.Waveform);
        Assert.Equal(83_000, back.Voice.DurationMs);
        Assert.Null(back.Voice.Key);
        Assert.Equal("jogos", back.Channel);
        // Quem está numa versão antiga lê o aviso; a nova mostra o player, sem repetir o aviso.
        Assert.Equal(voice.Placeholder, back.Text);
        Assert.Contains("1:23", back.Text);
        Assert.Equal(string.Empty, back.Caption);
    }

    [Fact]
    public void VoiceAndFileTravelTogetherAndAKeyNeverGoesToAChannel()
    {
        var file = new ChatFile(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), "notas.pdf", 2048,
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            47803, ChatFileKind.File, 0, ["26.1.2.3"]);
        var both = new RoomChatMessage(Guid.NewGuid(), "Ana", 4, DateTimeOffset.UtcNow, "ouve isso", File: file, Voice: SampleVoice());
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(RoomPacket.Chat(Guid.NewGuid(), both)), out var back));
        Assert.NotNull(back.File);
        Assert.NotNull(back.Voice);
        Assert.Equal("ouve isso", back.Caption);

        // A chave de uma mensagem de voz privada nunca vai para um canal: o campo nem vai.
        var secret = new RoomChatMessage(Guid.NewGuid(), "Ana", 5, DateTimeOffset.UtcNow, "oi", Voice: SampleVoice(withKey: true));
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(RoomPacket.Chat(Guid.NewGuid(), secret)), out var leaked));
        Assert.Null(leaked.Voice);
    }

    [Fact]
    public void DirectMessageCarriesTheVoiceWithItsKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sender = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        var voice = SampleVoice(withKey: true);
        var body = DirectCrypto.SealMessage(key, sender, recipient, 11, DateTimeOffset.UtcNow, new DirectPayload(string.Empty, Voice: voice));
        Assert.True(RoomPacket.Direct(sender, body).Length <= RoomPacket.MaximumSize);
        Assert.True(DirectCrypto.TryOpenMessage(key, sender, recipient, body, out _, out _, out var back));
        Assert.NotNull(back.Voice);
        Assert.Equal(voice.Id, back.Voice.Id);
        Assert.Equal(voice.Key, back.Voice.Key);
        Assert.Equal(string.Empty, back.Text);

        // Com texto longo, o texto encolhe para caber junto com a voz.
        var full = DirectCrypto.SealMessage(key, sender, recipient, 12, DateTimeOffset.UtcNow,
            new DirectPayload(string.Concat(Enumerable.Repeat("é😀", 400)), Voice: voice));
        Assert.True(RoomPacket.Direct(sender, full).Length <= RoomPacket.MaximumSize);
        Assert.True(DirectCrypto.TryOpenMessage(key, sender, recipient, full, out _, out _, out var trimmed));
        Assert.NotNull(trimmed.Voice);
    }

    [Fact]
    public void ThePrivateFileOnlyOpensWithTheKeyFromTheMessage()
    {
        var data = VoiceNote.Encode(Packets(30), Waveform());
        var (sealedBlob, key) = DirectCrypto.SealBlob(data);
        Assert.Null(VoiceNote.TryDecode(sealedBlob)); // quem baixou da sala não ouve nada
        Assert.Null(DirectCrypto.OpenBlob(sealedBlob, RandomNumberGenerator.GetBytes(32)));
        Assert.NotNull(VoiceNote.TryDecode(DirectCrypto.OpenBlob(sealedBlob, key)!));
    }

    [Fact]
    public void ConversationListShowsTheVoice()
    {
        var record = new DirectRecord(1, Guid.NewGuid(), DateTimeOffset.UtcNow, string.Empty, Voice: SampleVoice(durationMs: 7_000));
        Assert.Equal("🎤 Mensagem de voz (0:07)", DirectChat.Preview(record));
        Assert.Equal("🎤 olha", DirectChat.Preview(record with { Text = "olha" }));
    }

    // ───────────────────────── Guardado ─────────────────────────

    [Fact]
    public void ArchiveKeepsTheVoiceFileAndTheMessage()
    {
        var data = VoiceNote.Encode(Packets(40), Waveform());
        var voice = new ChatVoice(RoomBlob.IdOf(data), data.Length, 800, Waveform());
        var message = new RoomChatMessage(Guid.NewGuid(), "Ana Lu", 77, new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero), voice.Placeholder, Voice: voice);
        using (var archive = new ChatArchive(_folder, time => time.ToOffset(TimeSpan.FromHours(-3)).DateTime))
        {
            archive.Add(message);
            archive.AddVoice(voice.Id, data);
            archive.AddVoice(voice.Id, new byte[] { 1, 2, 3 }); // o conteúdo não bate com o id: não grava
            Assert.True(archive.Flush(TimeSpan.FromSeconds(5)));
            Assert.Equal(data, archive.ReadVoice(voice.Id));
            Assert.Null(archive.ReadVoice("../../etc"));
        }
        var day = File.ReadAllText(Path.Combine(_folder, ChatArchive.FolderName, "geral", "2026-11-27.txt"));
        Assert.Contains($"[mensagem de voz, 0:01: ../{ChatArchive.VoicesFolder}/{voice.Id}{ChatArchive.VoiceExtension}]", day);
        Assert.DoesNotContain("atualize o ScreenFlow", day);

        using var again = new ChatArchive(_folder, time => time.DateTime);
        var loaded = Assert.Single(again.LoadRecent());
        Assert.Equal(voice.Id, loaded.Voice?.Id);
        Assert.Equal(voice.Waveform, loaded.Voice?.Waveform);
        Assert.Equal(string.Empty, loaded.Caption);
    }

    [Fact]
    public void ArchiveNeverKeepsAPrivateVoiceKey()
    {
        var secret = SampleVoice(withKey: true);
        var message = new RoomChatMessage(Guid.NewGuid(), "Ana Lu", 78, DateTimeOffset.UtcNow, "oi", Voice: secret);
        using (var archive = new ChatArchive(_folder, time => time.DateTime))
        {
            archive.Add(message);
            Assert.True(archive.Flush(TimeSpan.FromSeconds(5)));
        }
        foreach (var file in Directory.GetFiles(Path.Combine(_folder, ChatArchive.FolderName, ChatArchive.HistoryFolder)))
            Assert.DoesNotContain(Convert.ToBase64String(secret.Key!), File.ReadAllText(file));
        using var again = new ChatArchive(_folder, time => time.DateTime);
        Assert.Null(Assert.Single(again.LoadRecent()).Voice);
    }

    [Fact]
    public void PlayedNotesSurviveARestartOnlyWithTheKey()
    {
        var path = Path.Combine(_folder, "ouvidas.dat");
        var key = RandomNumberGenerator.GetBytes(32);
        var ids = Enumerable.Range(0, 3).Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()).ToList();
        var played = new PlayedVoiceNotes(path, key);
        Assert.True(played.Add(ids[0]));
        Assert.False(played.Add(ids[0])); // já estava
        Assert.True(played.Add(ids[1]));
        Assert.False(played.Add("nada-a-ver"));

        var again = new PlayedVoiceNotes(path, key);
        Assert.True(again.Contains(ids[0]));
        Assert.True(again.Contains(ids[1]));
        Assert.False(again.Contains(ids[2]));
        Assert.DoesNotContain(ids[0], File.ReadAllText(path)); // cifrado no disco

        var otherPc = new PlayedVoiceNotes(path, RandomNumberGenerator.GetBytes(32));
        Assert.False(otherPc.Contains(ids[0]));

        var memoryOnly = new PlayedVoiceNotes(null, null);
        Assert.True(memoryOnly.Add(ids[2]));
        Assert.True(memoryOnly.Contains(ids[2]));
    }

    [Fact]
    public void PlayedNotesKeepTheMostRecent()
    {
        var path = Path.Combine(_folder, "muitas.dat");
        var key = RandomNumberGenerator.GetBytes(32);
        var played = new PlayedVoiceNotes(path, key, maxEntries: 20);
        var ids = Enumerable.Range(0, 30).Select(i => i.ToString("x32")).ToList();
        foreach (var id in ids) played.Add(id);
        Assert.False(played.Contains(ids[9]));
        Assert.True(played.Contains(ids[10]));
        Assert.True(played.Contains(ids[^1]));

        var again = new PlayedVoiceNotes(path, key, maxEntries: 20);
        Assert.True(again.Contains(ids[^1]));
        Assert.True(again.Contains(ids[10]));
        Assert.False(again.Contains(ids[9]));
    }

    [Fact]
    public void TheFullListStillFitsOneRecord()
    {
        // Todas as ouvidas vão num registro só do arquivo cifrado: o máximo precisa caber nele.
        var ids = Enumerable.Range(0, PlayedVoiceNotes.MaxEntries).Select(i => i.ToString("x32")).ToArray();
        Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ids).Length < EncryptedLog.MaxRecordBytes);
    }
}
