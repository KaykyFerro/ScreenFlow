using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) Reações com emoji, menções com @ e o pacote de reação.</summary>
public sealed class ChatExtrasTests
{
    private static readonly Guid Ana = Guid.Parse("0d6f3a52-8b1e-4c9a-a7f2-5e3b9c1d2f42");
    private static readonly Guid Beto = Guid.Parse("7b1c0f4a-2d3e-4f50-9a61-b72c83d94e05");

    [Fact]
    public void ReactionPacketSurvivesTheWire()
    {
        var notice = new ReactionNotice(Ana, 42, 5, true, 1_700_000_000_123, Signature());
        var packet = RoomPacket.ChatControl(Beto, notice);
        Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(packet), out var read));
        var back = Assert.IsType<ReactionNotice>(read);
        Assert.Equal(notice, back);
        var removal = Assert.IsType<ReactionNotice>(Read(RoomPacket.ChatControl(Beto, notice with { Add = false })));
        Assert.False(removal.Add);
    }

    private static byte[] Signature()
    {
        var signature = new byte[SpaceSigner.SignatureBytes];
        for (var i = 0; i < signature.Length; i++) signature[i] = (byte)(i * 7 + 1);
        return signature;
    }

    [Fact]
    public void ReactionSignatureBindsReactorMessageEmojiAndTime()
    {
        using var signer = SpaceSigner.Create();
        var statement = ChatControlSigning.ReactionStatement(Beto, Ana, 42, 3, true, 1000);
        var signature = signer.Sign(statement);
        Assert.True(SpaceSigner.Verify(signer.PublicKey, statement, signature));
        // Outra pessoa, outra mensagem, outro emoji, tirar em vez de colocar ou outra hora: a assinatura não serve.
        Assert.False(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.ReactionStatement(Ana, Ana, 42, 3, true, 1000), signature));
        Assert.False(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.ReactionStatement(Beto, Ana, 43, 3, true, 1000), signature));
        Assert.False(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.ReactionStatement(Beto, Ana, 42, 4, true, 1000), signature));
        Assert.False(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.ReactionStatement(Beto, Ana, 42, 3, false, 1000), signature));
        Assert.False(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.ReactionStatement(Beto, Ana, 42, 3, true, 1001), signature));
        // Também não vale como exclusão.
        Assert.False(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.DeleteStatement(Beto, Ana, 42), signature));
    }

    [Fact]
    public void ReactionBookIgnoresReplayedOldPackets()
    {
        var book = new ReactionBook();
        Assert.True(book.Set(Ana, 1, 0, Beto, add: true, stamp: 100));
        Assert.True(book.Set(Ana, 1, 0, Beto, add: false, stamp: 200));
        // Alguém repete o pacote de "colocar" antigo: não volta.
        Assert.False(book.Set(Ana, 1, 0, Beto, add: true, stamp: 100));
        Assert.False(book.Set(Ana, 1, 0, Beto, add: true, stamp: 200));
        Assert.Empty(book.For(Ana, 1, Beto));
        Assert.True(book.Set(Ana, 1, 0, Beto, add: true, stamp: 300));
        Assert.Equal(300, book.LastStamp(Ana, 1, 0, Beto));
        // A hora de um emoji não trava os outros.
        Assert.True(book.Set(Ana, 1, 2, Beto, add: true, stamp: 150));
    }

    [Fact]
    public void ReactionBookForgetDoesNotEvictARecreatedMessageEarly()
    {
        var book = new ReactionBook();
        Assert.True(book.Set(Ana, 1, 0, Beto, add: true));
        Assert.True(book.Set(Ana, 2, 0, Beto, add: true));
        book.Forget(Ana, 1);
        Assert.True(book.Set(Ana, 1, 0, Beto, add: true)); // a mesma mensagem volta a ter reação (fica no fim da fila)
        for (ulong id = 3; id <= ReactionBook.MaxMessages + 1; id++) book.Set(Ana, id, 0, Beto, add: true);
        // Encheu: sai a mais antiga de verdade (a 2); a cópia velha da chave 1 na fila não tira a entrada nova.
        Assert.Empty(book.For(Ana, 2, Beto));
        Assert.Single(book.For(Ana, 1, Beto));
        Assert.Single(book.For(Ana, ReactionBook.MaxMessages + 1, Beto));
    }

    private static ChatControlMessage Read(byte[] packet)
    {
        Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(packet), out var read));
        return read;
    }

    [Fact]
    public void ReactionPacketRejectsEmojisOutsideTheFixedList()
    {
        Assert.Throws<ArgumentException>(() => RoomPacket.ChatControl(Beto, new ReactionNotice(Ana, 1, (byte)ChatReactionSet.Emojis.Count, true, 1, Signature())));
        Assert.Throws<ArgumentException>(() => RoomPacket.ChatControl(Beto, new ReactionNotice(Ana, 1, 0, true, 1, new byte[10]))); // sem assinatura
        var good = RoomPacket.Body(RoomPacket.ChatControl(Beto, new ReactionNotice(Ana, 1, 0, true, 1, Signature()))).ToArray();
        var emojiAt = good.Length - SpaceSigner.SignatureBytes - 8 - 2;
        good[emojiAt] = 200; // emoji fora da lista
        Assert.False(RoomPacket.TryReadChatControl(good, out _));
        good[emojiAt] = 0;
        good[emojiAt + 1] = 2; // marca de "colocar/tirar" inválida
        Assert.False(RoomPacket.TryReadChatControl(good, out _));
        good[emojiAt + 1] = 1;
        Assert.True(RoomPacket.TryReadChatControl(good, out _));
        Assert.False(RoomPacket.TryReadChatControl(good[..^1], out _)); // curto demais
    }

    [Fact]
    public void ReactionBookCountsPerEmojiAndToggles()
    {
        var book = new ReactionBook();
        Assert.True(book.Set(Ana, 1, 0, Ana, add: true));
        Assert.True(book.Set(Ana, 1, 0, Beto, add: true));
        Assert.False(book.Set(Ana, 1, 0, Beto, add: true)); // repetida não muda nada
        Assert.True(book.Set(Ana, 1, 3, Beto, add: true));
        var list = book.For(Ana, 1, Beto);
        Assert.Equal([(0, 2, true), (3, 1, true)], list);
        Assert.True(book.Set(Ana, 1, 0, Beto, add: false));
        Assert.Equal([(0, 1, false), (3, 1, true)], book.For(Ana, 1, Beto));
        Assert.False(book.Set(Ana, 99, 0, Beto, add: false)); // tirar de quem não tem
        book.Forget(Ana, 1);
        Assert.Empty(book.For(Ana, 1, Ana));
    }

    [Fact]
    public void ReactionBookIgnoresInvalidAndLimitsAbuse()
    {
        var book = new ReactionBook();
        Assert.False(book.Set(Ana, 1, -1, Ana, add: true));
        Assert.False(book.Set(Ana, 1, 200, Ana, add: true));
        Assert.False(book.Set(Ana, 1, 0, Guid.Empty, add: true));
        for (var i = 0; i < ReactionBook.MaxReactorsPerEmoji; i++) Assert.True(book.Set(Ana, 2, 0, Guid.NewGuid(), add: true));
        Assert.False(book.Set(Ana, 2, 0, Guid.NewGuid(), add: true));
        // Muitas mensagens: as mais antigas saem, a memória não cresce sem fim.
        for (ulong id = 100; id < 100 + ReactionBook.MaxMessages + 50; id++) book.Set(Ana, id, 1, Beto, add: true);
        Assert.Empty(book.For(Ana, 2, Beto));
        Assert.Single(book.For(Ana, 100 + ReactionBook.MaxMessages + 49, Beto));
    }

    [Theory]
    [InlineData("Oi @Ana, bora?", "Ana", true)]
    [InlineData("oi @ana", "Ana", true)]
    [InlineData("@Ana", "Ana", true)]
    [InlineData("Oi @Anabela", "Ana", false)]
    [InlineData("email ana@Ana.com", "Ana", false)]
    [InlineData("Atenção @todos", "Ana", true)]
    [InlineData("sem menção", "Ana", false)]
    [InlineData("@Ana Lu vem", "Ana Lu", true)]
    [InlineData("oi @", "Ana", false)]
    public void MentionsMatchWholeNames(string text, string name, bool expected)
        => Assert.Equal(expected, ChatMentions.Mentions(text, name));

    [Theory]
    [InlineData("oi @An", 6, 3, "An")]
    [InlineData("@", 1, 0, "")]
    [InlineData("oi @Ana e", 9, -1, "")]
    [InlineData("a@b", 3, -1, "")]
    public void PartialFindsTheMentionBeingTyped(string text, int caret, int at, string typed)
    {
        Assert.Equal(at, ChatMentions.Partial(text, caret, out var found));
        Assert.Equal(typed, found);
    }
}
