using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.5.0) Figurinhas: o arquivo (quadros PNG/JPEG e o som em Opus), o campo novo do chat e da conversa privada, a pasta
/// do chat guardado, a biblioteca (pacotes, favoritas, recentes, busca) e o arquivo de pacote (.sfpack) com as proteções.
/// </summary>
public sealed class StickerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sf-sticker-" + Guid.NewGuid().ToString("N"));

    public StickerTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────────────────── Imagens de mentira (o contêiner só lê o cabeçalho) ─────────────────────────

    /// <summary>Um PNG com o cabeçalho certo (o contêiner confere só o tamanho; quem abre a imagem é o Windows).</summary>
    private static byte[] Png(int width, int height, int filler = 40)
    {
        var data = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };
        data.AddRange("IHDR"u8.ToArray());
        var size = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(size, width);
        BinaryPrimitives.WriteInt32BigEndian(size.AsSpan(4), height);
        data.AddRange(size);
        data.AddRange(new byte[] { 8, 6, 0, 0, 0, 1, 2, 3, 4 });
        data.AddRange(Enumerable.Repeat((byte)7, filler));
        return [.. data];
    }

    /// <summary>Um JPEG com APP0 e o SOF (0xC0, ou 0xC2 progressivo) dizendo o tamanho.</summary>
    private static byte[] Jpeg(int width, int height, byte sof = 0xC0, int filler = 60)
    {
        var data = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        data.AddRange("JFIF\0"u8.ToArray());
        data.AddRange(new byte[] { 1, 1, 0, 0, 1, 0, 1, 0, 0 });
        data.AddRange(new byte[] { 0xFF, sof, 0x00, 0x11, 8 });
        data.Add((byte)(height >> 8)); data.Add((byte)height);
        data.Add((byte)(width >> 8)); data.Add((byte)width);
        data.AddRange(new byte[] { 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1 });
        data.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x02 });
        data.AddRange(Enumerable.Repeat((byte)5, filler));
        data.AddRange(new byte[] { 0xFF, 0xD9 });
        return [.. data];
    }

    private static byte[] Audio(int frames = 50)
        => VoiceNote.Encode(Enumerable.Range(0, frames).Select(i => Enumerable.Repeat((byte)(i % 200 + 1), 80).ToArray()).ToList(), [10, 200, 30]);

    private static byte[] StaticSticker(int side = 256, int filler = 40) => Sticker.Write(side, side, [new StickerFrame(0, 0, 0, side, side, StickerFrameFormat.Png, Png(side, side, filler))]);

    private static byte[] AnimatedSticker(bool withAudio = true)
    {
        var frames = new List<StickerFrame>
        {
            new(100, 0, 0, 320, 240, StickerFrameFormat.JpegAlpha, Jpeg(320, 240), Png(320, 240)),
            new(80, 10, 20, 100, 50, StickerFrameFormat.Jpeg, Jpeg(100, 50)),
            new(120, 0, 0, 320, 240, StickerFrameFormat.Png, Png(320, 240)),
        };
        return Sticker.Write(320, 240, frames, loops: 3, audio: withAudio ? Audio() : default, audioDelayMs: 250);
    }

    // ───────────────────────── O arquivo ─────────────────────────

    [Fact]
    public void StaticStickerRoundTrips()
    {
        var data = StaticSticker();
        var sticker = Sticker.TryRead(data);
        Assert.NotNull(sticker);
        Assert.Equal(256, sticker.Width);
        Assert.False(sticker.IsAnimated);
        Assert.False(sticker.HasAudio);
        Assert.True(sticker.HasAlpha);
        Assert.Equal(0, sticker.DurationMs);
        var frame = Assert.Single(sticker.Frames);
        Assert.Equal(StickerFrameFormat.Png, frame.Format);
        Assert.Equal(Png(256, 256), frame.Color.ToArray());
    }

    [Fact]
    public void AnimatedStickerWithSoundRoundTrips()
    {
        var data = AnimatedSticker();
        var sticker = Sticker.TryRead(data);
        Assert.NotNull(sticker);
        Assert.True(sticker.IsAnimated);
        Assert.Equal(3, sticker.Frames.Count);
        Assert.Equal(300, sticker.DurationMs);
        Assert.Equal(3, sticker.Loops);
        Assert.Equal(250, sticker.AudioDelayMs);
        Assert.True(sticker.HasAudio);
        Assert.Equal(50 * VoiceNote.FrameMs, sticker.AudioMs);
        Assert.Equal(Audio(), sticker.AudioBytes.ToArray());
        Assert.Equal((10, 20, 100, 50), (sticker.Frames[1].X, sticker.Frames[1].Y, sticker.Frames[1].Width, sticker.Frames[1].Height));
        Assert.Equal(Png(320, 240), sticker.Frames[0].Alpha.ToArray());
        Assert.True(sticker.Frames[1].Alpha.IsEmpty);

        var silent = Sticker.TryRead(AnimatedSticker(withAudio: false));
        Assert.NotNull(silent);
        Assert.False(silent.HasAudio);
        Assert.Equal(0, silent.AudioMs);
    }

    [Fact]
    public void ImageSizesAreReadFromTheHeaders()
    {
        Assert.Equal((300, 200), Sticker.PngSize(Png(300, 200)));
        Assert.Equal((512, 77), Sticker.JpegSize(Jpeg(512, 77)));
        Assert.Equal((64, 48), Sticker.JpegSize(Jpeg(64, 48, sof: 0xC2)));
        Assert.Null(Sticker.PngSize(Jpeg(10, 10)));
        Assert.Null(Sticker.JpegSize(Png(10, 10)));
        Assert.Null(Sticker.JpegSize([0xFF, 0xD8, 0xFF, 0xDA, 0, 2, 1, 2])); // dados antes de dizer o tamanho
        Assert.Null(Sticker.PngSize(Png(0, 10)));
    }

    [Fact]
    public void WhatComesFromAnotherPcIsChecked()
    {
        var good = AnimatedSticker();
        Assert.NotNull(Sticker.TryRead(good));
        // Cortado, com sobra, com outra versão ou outra assinatura.
        Assert.Null(Sticker.TryRead(good[..^1]));
        Assert.Null(Sticker.TryRead(good.Append((byte)0).ToArray()));
        var version = (byte[])good.Clone(); version[4] = 9;
        Assert.Null(Sticker.TryRead(version));
        var magic = (byte[])good.Clone(); magic[0] = (byte)'X';
        Assert.Null(Sticker.TryRead(magic));
        // Marca de som sem som, ou marca desconhecida.
        var marks = (byte[])good.Clone(); marks[5] |= 0x80;
        Assert.Null(Sticker.TryRead(marks));
        // Tamanho da figurinha maior que o limite.
        var wide = (byte[])good.Clone(); BinaryPrimitives.WriteUInt16BigEndian(wide.AsSpan(6), 4000);
        Assert.Null(Sticker.TryRead(wide));
        // A duração no cabeçalho não bate com a soma dos quadros.
        var duration = (byte[])good.Clone(); BinaryPrimitives.WriteInt32BigEndian(duration.AsSpan(16), 999);
        Assert.Null(Sticker.TryRead(duration));
        // Um quadro que diz ser maior do que é (o PNG/JPEG não bate com o retângulo).
        var rect = (byte[])good.Clone(); BinaryPrimitives.WriteUInt16BigEndian(rect.AsSpan(24 + 19 + 6), 101);
        Assert.Null(Sticker.TryRead(rect));
        Assert.Null(Sticker.TryRead(new byte[10]));
        Assert.Null(Sticker.TryRead(Array.Empty<byte>()));
    }

    [Fact]
    public void BadStickersAreRefusedWhenWriting()
    {
        // O primeiro quadro precisa cobrir tudo.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, [new StickerFrame(0, 5, 0, 95, 100, StickerFrameFormat.Png, Png(95, 100))]));
        // Quadro saindo da figurinha.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100,
            [new StickerFrame(100, 0, 0, 100, 100, StickerFrameFormat.Jpeg, Jpeg(100, 100)), new StickerFrame(100, 60, 60, 50, 50, StickerFrameFormat.Jpeg, Jpeg(50, 50))]));
        // A imagem não tem o tamanho que o quadro diz.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, [new StickerFrame(0, 0, 0, 100, 100, StickerFrameFormat.Png, Png(99, 100))]));
        // JPEG com transparência sem o PNG da transparência.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, [new StickerFrame(0, 0, 0, 100, 100, StickerFrameFormat.JpegAlpha, Jpeg(100, 100))]));
        // Estática com tempo, animada sem tempo.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, [new StickerFrame(100, 0, 0, 100, 100, StickerFrameFormat.Png, Png(100, 100))]));
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100,
            [new StickerFrame(0, 0, 0, 100, 100, StickerFrameFormat.Png, Png(100, 100)), new StickerFrame(0, 0, 0, 100, 100, StickerFrameFormat.Png, Png(100, 100))]));
        // Animação longa demais.
        var slow = Enumerable.Range(0, 3).Select(_ => new StickerFrame(Sticker.MaxDelayMs, 0, 0, 100, 100, StickerFrameFormat.Png, Png(100, 100))).ToList();
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, slow));
        // Grande demais para ir pela sala.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, [new StickerFrame(0, 0, 0, 100, 100, StickerFrameFormat.Png, Png(100, 100, Sticker.MaxBytes))]));
        // Som que não é o contêiner de som.
        Assert.Throws<ArgumentException>(() => Sticker.Write(100, 100, [new StickerFrame(0, 0, 0, 100, 100, StickerFrameFormat.Png, Png(100, 100))], audio: new byte[] { 1, 2, 3 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Sticker.Write(600, 100, [new StickerFrame(0, 0, 0, 600, 100, StickerFrameFormat.Png, Png(600, 100))]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Sticker.Write(100, 100, []));
    }

    [Fact]
    public void FrameTimingFollowsTheDelaysAndTheRepetitions()
    {
        int[] delays = [100, 50, 200];
        Assert.Equal(0, Sticker.FrameAt(delays, 0, 0));
        Assert.Equal(0, Sticker.FrameAt(delays, 0, 99));
        Assert.Equal(1, Sticker.FrameAt(delays, 0, 100));
        Assert.Equal(2, Sticker.FrameAt(delays, 0, 150));
        Assert.Equal(0, Sticker.FrameAt(delays, 0, 350)); // segunda volta
        Assert.Equal(2, Sticker.FrameAt(delays, 2, 700)); // tocou duas vezes e parou no último
        Assert.Equal(0, Sticker.FrameAt([0], 0, 5000));
        Assert.Equal("Animada · com som (0:04)", Sticker.Describe(true, 4_000));
        Assert.Equal("Estática", Sticker.Describe(false, 0));
    }

    // ───────────────────────── No chat ─────────────────────────

    private static ChatSticker SampleSticker(bool withKey = false, string name = "Gato dançando")
        => new(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), 180_000, 512, 400, true, 3_500, name,
            withKey ? RandomNumberGenerator.GetBytes(32) : null);

    [Fact]
    public void StickerFieldRoundTripsWithAndWithoutTheKey()
    {
        var open = SampleSticker();
        Assert.True(ChatStickers.TryDecode(ChatStickers.Encode(open, withKey: false), withKey: false, out var back));
        Assert.Equal(open.Id, back.Id);
        Assert.Equal((180_000, 512, 400, true, 3_500, "Gato dançando"), (back.Size, back.Width, back.Height, back.Animated, back.AudioMs, back.Name));
        Assert.Null(back.Key);

        var secret = SampleSticker(withKey: true);
        Assert.True(ChatStickers.TryDecode(ChatStickers.Encode(secret, withKey: true), withKey: true, out var opened));
        Assert.Equal(secret.Key, opened.Key);
        Assert.Throws<ArgumentException>(() => ChatStickers.Encode(open, withKey: true));
    }

    [Fact]
    public void BrokenStickerFieldsAreRejected()
    {
        var value = ChatStickers.Encode(SampleSticker(), withKey: false);
        Assert.False(ChatStickers.TryDecode(value[..^1], withKey: false, out _));
        Assert.False(ChatStickers.TryDecode(value, withKey: true, out _));
        var noAudioMark = (byte[])value.Clone(); noAudioMark[24] &= 0xFD; // diz que não tem som mas tem duração
        Assert.False(ChatStickers.TryDecode(noAudioMark, withKey: false, out _));
        var unknownMark = (byte[])value.Clone(); unknownMark[24] |= 0x40;
        Assert.False(ChatStickers.TryDecode(unknownMark, withKey: false, out _));
        var huge = (byte[])value.Clone(); BinaryPrimitives.WriteUInt16BigEndian(huge.AsSpan(20), 9000);
        Assert.False(ChatStickers.TryDecode(huge, withKey: false, out _));
        var badName = (byte[])value.Clone(); badName[^1] = 0xFF; // UTF-8 inválido
        Assert.False(ChatStickers.TryDecode(badName, withKey: false, out _));
        Assert.False(SampleSticker() with { Size = 0 } is { IsValid: true });
        Assert.False(SampleSticker() with { Width = 4 } is { IsValid: true });
        Assert.False(SampleSticker() with { Name = new string('a', 41) } is { IsValid: true });
    }

    [Fact]
    public void NamesAreCleaned()
    {
        Assert.Equal("Gato dançando", ChatStickers.CleanName("  Gato\tdançando\n "));
        Assert.Equal(string.Empty, ChatStickers.CleanName("\u0007"));
        // (auditoria 1.5.0) Marcas de direção e espaços invisíveis saem; o juntador dos emojis fica.
        Assert.Equal("gatoexe.png", ChatStickers.CleanName("gato\u202Eexe.png\u200B"));
        Assert.Equal("👨\u200D👩", ChatStickers.CleanName("👨\u200D👩"));
        Assert.Equal(40, ChatStickers.CleanName(new string('x', 90)).Length);
        Assert.Equal("🖼️ Figurinha: Oi · atualize o ScreenFlow para ver", ChatStickers.Placeholder("Oi"));
        Assert.Equal("🖼️ Figurinha · atualize o ScreenFlow para ver", ChatStickers.Placeholder(""));
    }

    [Fact]
    public void ChatMessageCarriesTheStickerAndOldVersionsSeeAPlaceholder()
    {
        var sticker = SampleSticker();
        var message = new RoomChatMessage(Guid.NewGuid(), "Bruno", 3, DateTimeOffset.UtcNow, string.Empty, Channel: "memes", Sticker: sticker);
        var packet = RoomPacket.Chat(Guid.NewGuid(), message);
        Assert.True(packet.Length <= RoomPacket.MaximumSize);
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(packet), out var back));
        Assert.NotNull(back.Sticker);
        Assert.Equal(sticker.Id, back.Sticker.Id);
        Assert.Equal(sticker.Name, back.Sticker.Name);
        Assert.Null(back.Sticker.Key);
        Assert.Equal("memes", back.Channel);
        Assert.Equal(sticker.Placeholder, back.Text);
        Assert.Equal(string.Empty, back.Caption);

        // A chave de uma figurinha privada nunca vai para um canal: o campo nem vai.
        var secret = message with { Sticker = SampleSticker(withKey: true), Text = "oi" };
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(RoomPacket.Chat(Guid.NewGuid(), secret)), out var leaked));
        Assert.Null(leaked.Sticker);
        Assert.Equal("oi", leaked.Text);
    }

    [Fact]
    public void DirectMessageCarriesTheStickerWithItsKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sender = Guid.NewGuid();
        var recipient = Guid.NewGuid();
        var sticker = SampleSticker(withKey: true, name: new string('é', 40));
        var body = DirectCrypto.SealMessage(key, sender, recipient, 11, DateTimeOffset.UtcNow, new DirectPayload(string.Empty, Sticker: sticker));
        Assert.True(RoomPacket.Direct(sender, body).Length <= RoomPacket.MaximumSize);
        Assert.True(DirectCrypto.TryOpenMessage(key, sender, recipient, body, out _, out _, out var back));
        Assert.NotNull(back.Sticker);
        Assert.Equal(sticker.Key, back.Sticker.Key);
        Assert.Equal(sticker.Name, back.Sticker.Name);

        var record = new DirectRecord(1, sender, DateTimeOffset.UtcNow, string.Empty, Sticker: SampleSticker(name: "Joinha"));
        Assert.Equal("🖼️ Figurinha: Joinha", DirectChat.Preview(record));
        Assert.Equal("🖼️ Figurinha", DirectChat.Preview(record with { Sticker = SampleSticker(name: "") }));
    }

    [Fact]
    public void ThePrivateStickerOnlyOpensWithTheKeyFromTheMessage()
    {
        var data = AnimatedSticker();
        var (sealedBlob, key) = DirectCrypto.SealBlob(data);
        Assert.True(sealedBlob.Length <= RoomBlob.MaxImageBytes);
        Assert.Null(Sticker.TryRead(sealedBlob));
        Assert.Null(DirectCrypto.OpenBlob(sealedBlob, RandomNumberGenerator.GetBytes(32)));
        Assert.NotNull(Sticker.TryRead(DirectCrypto.OpenBlob(sealedBlob, key)!));
        // O maior arquivo possível ainda cabe cifrado.
        Assert.True(Sticker.MaxBytes + 12 + 16 <= RoomBlob.MaxImageBytes);
    }

    [Fact]
    public void ArchiveKeepsTheStickerFileButNeverAPrivateKey()
    {
        var data = AnimatedSticker();
        var sticker = new ChatSticker(RoomBlob.IdOf(data), data.Length, 320, 240, true, 1_000, "Pulo");
        var message = new RoomChatMessage(Guid.NewGuid(), "Ana Lu", 77, new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero), sticker.Placeholder, Sticker: sticker);
        var secret = new RoomChatMessage(Guid.NewGuid(), "Ana Lu", 78, new DateTimeOffset(2026, 11, 28, 1, 1, 0, TimeSpan.Zero), "oi", Sticker: SampleSticker(withKey: true));
        using (var archive = new ChatArchive(_folder, time => time.ToOffset(TimeSpan.FromHours(-3)).DateTime))
        {
            archive.Add(message);
            archive.Add(secret);
            archive.AddSticker(sticker.Id, data);
            archive.AddSticker(sticker.Id, [1, 2, 3]); // o conteúdo não bate com o id: não grava
            Assert.True(archive.Flush(TimeSpan.FromSeconds(5)));
            Assert.Equal(data, archive.ReadSticker(sticker.Id));
            Assert.Null(archive.ReadSticker("../../etc"));
        }
        var day = File.ReadAllText(Path.Combine(_folder, ChatArchive.FolderName, "geral", "2026-11-27.txt"));
        Assert.Contains($"[figurinha Pulo: ../{ChatArchive.StickersFolder}/{sticker.Id}{ChatArchive.StickerExtension}]", day);
        Assert.DoesNotContain("atualize o ScreenFlow", day);
        using var again = new ChatArchive(_folder, time => time.DateTime);
        var loaded = again.LoadRecent();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(sticker.Id, loaded[0].Sticker?.Id);
        Assert.Equal(string.Empty, loaded[0].Caption);
        Assert.Null(loaded[1].Sticker);
    }

    // ───────────────────────── Biblioteca ─────────────────────────

    [Fact]
    public void PacksFavoritesAndRecentsWork()
    {
        var library = new StickerLibrary(Path.Combine(_folder, "lib"));
        var pack = library.CreatePack("  Memes da turma ", "Kayky", Guid.NewGuid());
        Assert.NotNull(pack);
        Assert.Equal("Memes da turma", pack.Name);
        var first = library.Add(StaticSticker(), "Joinha", ["ok", "Legal"], pack.Id, mine: true);
        var second = library.Add(AnimatedSticker(), "Pulo do gato", null, pack.Id, mine: true);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.True(second.Animated);
        Assert.True(second.HasAudio);
        Assert.Equal(new[] { "ok", "legal" }, first.Tags);
        Assert.Null(library.Add([1, 2, 3], "lixo", null, pack.Id));
        Assert.Equal(2, library.InPack(pack.Id).Count);
        // A mesma figurinha não entra duas vezes no pacote.
        Assert.NotNull(library.Add(StaticSticker(), "Joinha de novo", null, pack.Id));
        Assert.Equal(2, library.InPack(pack.Id).Count);

        Assert.True(library.SetFavorite(second.Id, true));
        Assert.False(library.SetFavorite(second.Id, true));
        Assert.True(library.IsFavorite(second.Id));
        library.MarkUsed(first.Id);
        library.MarkUsed(second.Id);
        Assert.Equal(new[] { second.Id, first.Id }, library.Recents.Select(s => s.Id));

        Assert.True(library.Move(pack.Id, second.Id, 0));
        Assert.Equal(second.Id, library.InPack(pack.Id)[0].Id);
        Assert.True(library.SetCover(pack.Id, first.Id));
        Assert.Equal(first.Id, library.FindPack(pack.Id)!.CoverId);
        Assert.True(library.RenamePack(pack.Id, "Clássicos"));
        Assert.False(library.RenamePack(pack.Id, "   "));
        Assert.True(library.Rename(first.Id, "Positivo", ["joia"]));

        // Abre de novo do disco igual.
        var again = new StickerLibrary(Path.Combine(_folder, "lib"));
        var loaded = Assert.Single(again.Packs);
        Assert.Equal("Clássicos", loaded.Name);
        Assert.Equal("Kayky", loaded.Creator);
        Assert.Equal(new[] { second.Id, first.Id }, loaded.Stickers);
        Assert.Equal("Positivo", again.Find(first.Id)!.Name);
        Assert.True(again.Find(first.Id)!.Mine);
        Assert.Equal(StaticSticker(), again.Read(first.Id));
        Assert.True(again.IsFavorite(second.Id));
    }

    [Fact]
    public void SearchIgnoresAccentsAndLooksAtNamesTagsAndPacks()
    {
        var library = new StickerLibrary(Path.Combine(_folder, "lib"));
        var pack = library.CreatePack("Reações", "Ana", Guid.Empty)!;
        library.Add(StaticSticker(), "Coração", ["amor"], pack.Id);
        library.Add(AnimatedSticker(), "Pulo", ["festa"], pack.Id);
        Assert.Equal("Coração", Assert.Single(library.Search("coracao")).Name);
        Assert.Equal("Coração", Assert.Single(library.Search("AMOR")).Name);
        Assert.Equal(2, library.Search("reacoes").Count);
        Assert.Equal("Pulo", Assert.Single(library.Search("festa reações")).Name);
        Assert.Empty(library.Search("   "));
        Assert.Empty(library.Search("gato"));
    }

    [Fact]
    public void StickersNobodyUsesAreDeletedWithTheirFiles()
    {
        var folder = Path.Combine(_folder, "lib");
        var library = new StickerLibrary(folder);
        var pack = library.CreatePack("Um", "Ana", Guid.Empty)!;
        var other = library.CreatePack("Dois", "Ana", Guid.Empty)!;
        var info = library.Add(StaticSticker(), "Sozinha", null, pack.Id)!;
        var file = Path.Combine(folder, "stickers", info.Id + StickerLibrary.FileExtension);
        Assert.True(File.Exists(file));
        Assert.True(library.AddToPack(other.Id, info.Id));
        Assert.True(library.DeletePack(pack.Id));
        Assert.True(File.Exists(file)); // ainda está no outro pacote
        Assert.True(library.SetFavorite(info.Id, true));
        Assert.True(library.RemoveFromPack(other.Id, info.Id));
        Assert.True(File.Exists(file)); // ainda é favorita
        Assert.True(library.SetFavorite(info.Id, false));
        Assert.False(File.Exists(file));
        Assert.Null(library.Find(info.Id));

        var again = library.Add(StaticSticker(), "De novo", null, other.Id)!;
        Assert.True(library.Delete(again.Id));
        Assert.False(File.Exists(file));
        Assert.Empty(library.InPack(other.Id));
    }

    [Fact]
    public void AChangedFileOnDiskIsNotTrusted()
    {
        var folder = Path.Combine(_folder, "lib");
        var library = new StickerLibrary(folder);
        var pack = library.CreatePack("Um", "Ana", Guid.Empty)!;
        var info = library.Add(StaticSticker(), "Joinha", null, pack.Id)!;
        File.WriteAllBytes(Path.Combine(folder, "stickers", info.Id + StickerLibrary.FileExtension), StaticSticker(filler: 90));
        Assert.Null(library.Read(info.Id));
    }

    [Fact]
    public void ABrokenListStartsOverAndKeepsACopy()
    {
        var folder = Path.Combine(_folder, "lib");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "biblioteca.json"), "{ não é json");
        var library = new StickerLibrary(folder);
        Assert.Empty(library.Packs);
        Assert.True(File.Exists(Path.Combine(folder, "biblioteca.json.bad")));
        Assert.NotNull(library.CreatePack("Novo", "Ana", Guid.Empty));
    }

    [Fact]
    public void RecentsAndPackSizeHaveLimits()
    {
        var library = new StickerLibrary(Path.Combine(_folder, "lib"));
        var pack = library.CreatePack("Grande", "Ana", Guid.Empty)!;
        var ids = new List<string>();
        for (var i = 0; i < StickerLimits.MaxRecents + 3; i++)
        {
            var info = library.Add(StaticSticker(filler: 40 + i), $"n{i}", null, pack.Id)!;
            ids.Add(info.Id);
            library.MarkUsed(info.Id);
        }
        Assert.Equal(StickerLimits.MaxRecents, library.Recents.Count);
        Assert.Equal(ids[^1], library.Recents[0].Id);
        for (var i = ids.Count; i < StickerLimits.MaxStickersPerPack; i++) Assert.NotNull(library.Add(StaticSticker(filler: 40 + i), null, null, pack.Id));
        Assert.Null(library.Add(StaticSticker(filler: 9999), "sobrando", null, pack.Id));
        Assert.Equal(StickerLimits.MaxStickersPerPack, library.InPack(pack.Id).Count);
    }

    // ───────────────────────── Arquivo de pacote ─────────────────────────

    [Fact]
    public void PackFilesExportAndImport()
    {
        var mine = new StickerLibrary(Path.Combine(_folder, "minha"));
        var creator = Guid.NewGuid();
        var pack = mine.CreatePack("Da turma", "Kayky", creator)!;
        var a = mine.Add(StaticSticker(), "Joinha", ["ok"], pack.Id, mine: true)!;
        var b = mine.Add(AnimatedSticker(), "Pulo", null, pack.Id, mine: true)!;
        mine.SetCover(pack.Id, b.Id);
        using var file = new MemoryStream();
        mine.ExportPack(pack.Id, file);

        var friend = new StickerLibrary(Path.Combine(_folder, "amiga"));
        file.Position = 0;
        var result = friend.ImportPack(file);
        Assert.False(result.Merged);
        Assert.Equal((2, 0, 0), (result.Added, result.AlreadyHad, result.Skipped));
        Assert.Equal(pack.Id, result.Pack.Id);
        Assert.Equal("Da turma", result.Pack.Name);
        Assert.Equal("Kayky", result.Pack.Creator);
        Assert.Equal(creator, result.Pack.CreatorId);
        Assert.True(result.Pack.Imported);
        Assert.Equal(b.Id, result.Pack.CoverId);
        Assert.Equal(new[] { a.Id, b.Id }, result.Pack.Stickers);
        Assert.Equal("Joinha", friend.Find(a.Id)!.Name);
        Assert.Equal(new[] { "ok" }, friend.Find(a.Id)!.Tags);
        Assert.False(friend.Find(a.Id)!.Mine);
        Assert.Equal(AnimatedSticker(), friend.Read(b.Id));

        // Importar de novo junta (nada repetido); uma figurinha nova no pacote entra.
        mine.Add(StaticSticker(filler: 77), "Nova", null, pack.Id, mine: true);
        using var newer = new MemoryStream();
        mine.ExportPack(pack.Id, newer);
        newer.Position = 0;
        var merged = friend.ImportPack(newer);
        Assert.True(merged.Merged);
        Assert.Equal((1, 2), (merged.Added, merged.AlreadyHad));
        Assert.Equal(3, friend.InPack(pack.Id).Count);
        Assert.Single(friend.Packs);
    }

    private static byte[] Zip(Action<ZipArchive> build)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true)) build(zip);
        return memory.ToArray();
    }

    private static void Put(ZipArchive zip, string name, byte[] data)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(data);
    }

    private static byte[] Manifest(Guid id, params string[] stickers)
        => Encoding.UTF8.GetBytes($$"""
            {"format":"screenflow-figurinhas","version":1,"id":"{{id}}","name":"Teste","creator":"X","stickers":[{{string.Join(",", stickers.Select(s => $"{{\"id\":\"{s}\",\"name\":\"n\"}}"))}}]}
            """);

    [Fact]
    public void PackFilesAreCheckedBeforeAnythingIsKept()
    {
        var library = new StickerLibrary(Path.Combine(_folder, "lib"));
        // Não é zip, ou é zip sem pack.json.
        Assert.Throws<InvalidDataException>(() => library.ImportPack(new MemoryStream([1, 2, 3, 4])));
        Assert.Throws<InvalidDataException>(() => library.ImportPack(new MemoryStream(Zip(z => Put(z, "outra.txt", [1])))));
        // Formato de outro programa.
        Assert.Throws<InvalidDataException>(() => library.ImportPack(new MemoryStream(Zip(z => Put(z, "pack.json", "{\"format\":\"x\",\"version\":1}"u8.ToArray())))));

        var good = StaticSticker();
        var goodId = RoomBlob.IdOf(good);
        var liar = AnimatedSticker();
        var liarId = RoomBlob.IdOf(StaticSticker(filler: 55)); // diz ser outra figurinha
        var junk = new byte[] { 9, 9, 9 };
        var junkId = RoomBlob.IdOf(junk);
        var id = Guid.NewGuid();
        var file = Zip(z =>
        {
            Put(z, "pack.json", Manifest(id, goodId, liarId, junkId, "../../windows/system32/x", goodId));
            Put(z, $"stickers/{goodId}.sfst", good);
            Put(z, $"stickers/{liarId}.sfst", liar);
            Put(z, $"stickers/{junkId}.sfst", junk);
            Put(z, "stickers/../../evil.sfst", good);
            Put(z, "../fora.sfst", good);
        });
        var result = library.ImportPack(new MemoryStream(file));
        Assert.Equal(1, result.Added);
        Assert.Equal(4, result.Skipped);
        Assert.Equal(new[] { goodId }, result.Pack.Stickers);
        // Nada foi parar fora da pasta das figurinhas.
        Assert.False(File.Exists(Path.Combine(_folder, "evil.sfst")));
        Assert.False(File.Exists(Path.Combine(_folder, "fora.sfst")));
        Assert.Equal(new[] { goodId + StickerLibrary.FileExtension }, Directory.GetFiles(Path.Combine(_folder, "lib", "stickers")).Select(Path.GetFileName));

        // Pacote sem nenhuma figurinha boa.
        Assert.Throws<InvalidDataException>(() => library.ImportPack(new MemoryStream(Zip(z =>
        {
            Put(z, "pack.json", Manifest(Guid.NewGuid(), junkId));
            Put(z, $"stickers/{junkId}.sfst", junk);
        }))));
    }

    [Fact]
    public void ABombInsideThePackStopsAtTheLimit()
    {
        var library = new StickerLibrary(Path.Combine(_folder, "lib"));
        var good = StaticSticker();
        var goodId = RoomBlob.IdOf(good);
        // 64 MB de zeros comprimem para quase nada: a leitura para no limite de uma figurinha.
        var bomb = new byte[64 * 1024 * 1024];
        var bombId = RoomBlob.IdOf(bomb);
        var file = Zip(z =>
        {
            Put(z, "pack.json", Manifest(Guid.NewGuid(), bombId, goodId));
            var entry = z.CreateEntry($"stickers/{bombId}.sfst", CompressionLevel.SmallestSize);
            using (var stream = entry.Open()) stream.Write(bomb);
            Put(z, $"stickers/{goodId}.sfst", good);
        });
        Assert.True(file.Length < 1024 * 1024);
        var result = library.ImportPack(new MemoryStream(file));
        Assert.Equal(new[] { goodId }, result.Pack.Stickers);
        Assert.Equal(1, result.Skipped);

        // Um zip com partes demais nem é aberto.
        var crowded = Zip(z =>
        {
            Put(z, "pack.json", Manifest(Guid.NewGuid(), goodId));
            for (var i = 0; i <= StickerPackFile.MaxEntries; i++) z.CreateEntry($"x/{i}");
        });
        Assert.Throws<InvalidDataException>(() => library.ImportPack(new MemoryStream(crowded)));
    }

    [Fact]
    public void StickerSettingsAreKeptInRange()
    {
        var settings = new AppSettings { StickerMaxKb = 99_999, StickerMaxSeconds = 0, StickerMaxAudioSeconds = 500 };
        settings.Normalize();
        Assert.Equal(StickerLimits.MaxKb, settings.StickerMaxKb);
        Assert.Equal(StickerLimits.MinSeconds, settings.StickerMaxSeconds);
        Assert.Equal(StickerLimits.MaxAudioSeconds, settings.StickerMaxAudioSeconds);
        Assert.True(new AppSettings().StickerAnimate);
        Assert.False(new AppSettings().StickerAutoPlaySound);
        Assert.True(StickerLimits.MaxKb * 1024 <= Sticker.MaxBytes);
    }
}
