using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) Pedir para falar no Palco: mão levantada, palavra dada e os pacotes assinados.</summary>
public sealed class StageHandsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Ana = Guid.Parse("0d6f3a52-8b1e-4c9a-a7f2-5e3b9c1d2f42");
    private static readonly Guid Beto = Guid.Parse("7b1c0f4a-2d3e-4f50-9a61-b72c83d94e05");

    private static byte[] Signature() => Enumerable.Range(0, SpaceSigner.SignatureBytes).Select(i => (byte)(i * 7 + 1)).ToArray();

    [Fact]
    public void HandGoesUpAndDown()
    {
        var book = new StageBook();
        Assert.True(book.SetHand(Ana, "c1", true, 10, Now));
        Assert.True(book.HasHand(Ana, "c1", Now));
        Assert.False(book.HasHand(Ana, "outro", Now));
        Assert.Equal([Ana], book.Hands("c1", Now));
        Assert.True(book.SetHand(Ana, "c1", false, 11, Now));
        Assert.False(book.HasHand(Ana, "c1", Now));
    }

    [Fact]
    public void OldOrRepeatedNoticeIsIgnored()
    {
        var book = new StageBook();
        Assert.True(book.SetHand(Ana, "c1", true, 10, Now));
        Assert.True(book.SetHand(Ana, "c1", false, 11, Now));
        Assert.False(book.SetHand(Ana, "c1", true, 10, Now)); // pacote antigo repetido
        Assert.False(book.SetHand(Ana, "c1", true, 11, Now));
        Assert.False(book.HasHand(Ana, "c1", Now));
        Assert.True(book.SetGrant(Beto, "c1", true, 5, Now));
        Assert.True(book.SetGrant(Beto, "c1", false, 6, Now));
        Assert.False(book.SetGrant(Beto, "c1", true, 5, Now)); // não reabre a palavra com um aviso velho
        Assert.False(book.IsGranted(Beto, "c1", Now));
    }

    [Fact]
    public void GrantLowersTheHandAndOnlyHoldsInThatChannel()
    {
        var book = new StageBook();
        book.SetHand(Ana, "c1", true, 1, Now);
        Assert.True(book.SetGrant(Ana, "c1", true, 2, Now));
        Assert.False(book.HasHand(Ana, "c1", Now));
        Assert.True(book.IsGranted(Ana, "c1", Now));
        Assert.False(book.IsGranted(Ana, "c2", Now));
        Assert.False(book.IsGranted(Beto, "c1", Now));
    }

    [Fact]
    public void GrantExpiresUnlessRepeated()
    {
        var book = new StageBook();
        book.SetGrant(Ana, "c1", true, 1, Now);
        var late = Now + StageBook.Life + TimeSpan.FromSeconds(1);
        Assert.False(book.IsGranted(Ana, "c1", late));
        Assert.True(book.Expire(late));
        book.SetGrant(Ana, "c1", true, 2, Now);
        book.SetGrant(Ana, "c1", true, 3, Now + TimeSpan.FromSeconds(60)); // repetido por quem deu
        Assert.True(book.IsGranted(Ana, "c1", Now + TimeSpan.FromSeconds(120)));
    }

    [Fact]
    public void MemoryDoesNotGrowWithoutLimit()
    {
        var book = new StageBook();
        for (var i = 0; i < StageBook.MaxEntries + 50; i++) book.SetHand(Guid.NewGuid(), "c1", true, 1, Now);
        Assert.True(book.Hands("c1", Now).Count <= StageBook.MaxEntries);
    }

    [Fact]
    public void OldStampsAreForgottenSoNewPeopleCanStillRaiseTheirHand()
    {
        var book = new StageBook();
        var oldTime = Now.AddMinutes(-10).ToUnixTimeMilliseconds();
        for (var i = 0; i < StageBook.MaxEntries; i++)
        {
            var member = Guid.NewGuid();
            book.SetHand(member, "c1", true, oldTime, Now.AddMinutes(-10));
            book.SetHand(member, "c1", false, oldTime + 1, Now.AddMinutes(-10));
        }
        Assert.False(book.SetHand(Ana, "c1", true, Now.ToUnixTimeMilliseconds(), Now)); // teto cheio

        book.ForgetStampsBefore(Now.AddMinutes(-3).ToUnixTimeMilliseconds());
        Assert.True(book.SetHand(Ana, "c1", true, Now.ToUnixTimeMilliseconds(), Now));
        // A hora de quem continua com a mão levantada não é esquecida: a repetição velha segue recusada.
        book.ForgetStampsBefore(Now.AddMinutes(5).ToUnixTimeMilliseconds());
        Assert.False(book.SetHand(Ana, "c1", false, Now.ToUnixTimeMilliseconds(), Now));
        Assert.True(book.HasHand(Ana, "c1", Now));
    }

    [Fact]
    public void PacketsSurviveTheWire()
    {
        var hand = new StageHandNotice("Palco", true, 1_700_000_000_123, Signature());
        Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(RoomPacket.ChatControl(Beto, hand)), out var readHand));
        var backHand = Assert.IsType<StageHandNotice>(readHand);
        Assert.Equal(hand.Channel, backHand.Channel);
        Assert.True(backHand.Raised);
        Assert.Equal(hand.Time, backHand.Time);
        Assert.Equal(hand.Signature, backHand.Signature);

        var grant = new StageGrantNotice(Ana, "Palco", false, 1_700_000_000_456, Signature());
        Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(RoomPacket.ChatControl(Beto, grant)), out var readGrant));
        var backGrant = Assert.IsType<StageGrantNotice>(readGrant);
        Assert.Equal(Ana, backGrant.Speaker);
        Assert.False(backGrant.Allowed);
        Assert.Equal(grant.Channel, backGrant.Channel);
        Assert.Equal(grant.Time, backGrant.Time);
    }

    [Fact]
    public void BadPacketsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => RoomPacket.ChatControl(Beto, new StageHandNotice("", true, 1, Signature())));
        Assert.Throws<ArgumentException>(() => RoomPacket.ChatControl(Beto, new StageHandNotice("Palco", true, 1, new byte[3])));
        Assert.Throws<ArgumentException>(() => RoomPacket.ChatControl(Beto, new StageGrantNotice(Guid.Empty, "Palco", true, 1, Signature())));
        var good = RoomPacket.Body(RoomPacket.ChatControl(Beto, new StageHandNotice("Palco", true, 1, Signature()))).ToArray();
        Assert.False(RoomPacket.TryReadChatControl(good[..^1], out _));            // canal cortado
        Assert.False(RoomPacket.TryReadChatControl([.. good, 0], out _));          // sobra byte
        var flag = (byte[])good.Clone();
        flag[1] = 2;                                                              // marca inválida
        Assert.False(RoomPacket.TryReadChatControl(flag, out _));
    }

    [Fact]
    public void StatementsBindEveryField()
    {
        var a = ChatControlSigning.StageGrantStatement(Beto, Ana, "c1", true, 5);
        Assert.NotEqual(a, ChatControlSigning.StageGrantStatement(Beto, Ana, "c1", false, 5));
        Assert.NotEqual(a, ChatControlSigning.StageGrantStatement(Beto, Ana, "c2", true, 5));
        Assert.NotEqual(a, ChatControlSigning.StageGrantStatement(Beto, Ana, "c1", true, 6));
        Assert.NotEqual(a, ChatControlSigning.StageGrantStatement(Ana, Ana, "c1", true, 5));
        Assert.NotEqual(ChatControlSigning.StageHandStatement(Ana, "c1", true, 5), a);
    }
}
