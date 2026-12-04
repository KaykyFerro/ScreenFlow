using System.Security.Cryptography;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) Servidores públicos na rede: anúncio assinado, pedido de entrada, convite cifrado, lista e limites de abuso.</summary>
public class PublicServerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    private sealed class Owner : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public SpaceSigner Signer { get; } = SpaceSigner.Create();
        public byte[] Secret { get; } = RandomNumberGenerator.GetBytes(32);
        public byte[] Tag => RoomKeys.Tag(Secret);
        public string Code => new SpaceInvite(Secret, "Os Brabos", new SpaceOwnerHint(Id, SpaceSigner.ShortHash(Signer.PublicKey))).ToCode();
        public void Dispose() => Signer.Dispose();
    }

    private static PublicServerAd ReadAd(Owner owner, string name = "Os Brabos", int members = 3, DateTimeOffset? at = null)
    {
        var packet = PublicServerPackets.Ad(owner.Id, owner.Signer, owner.Tag, name, members, at ?? Now);
        Assert.True(PublicServerPackets.TryReadAd(packet, Now, out var ad));
        return ad;
    }

    [Fact]
    public void AdRoundTripsAndNeverCarriesTheServerKey()
    {
        using var owner = new Owner();
        var packet = PublicServerPackets.Ad(owner.Id, owner.Signer, owner.Tag, "Os Brabos", 7, Now);
        var ad = ReadAd(owner, members: 7);
        Assert.Equal(owner.Id, ad.Owner);
        Assert.Equal("Os Brabos", ad.Name);
        Assert.Equal(7, ad.Members);
        Assert.Equal(owner.Tag, ad.Tag);
        Assert.True(packet.Length < RoomPacket.MaximumSize);
        // A chave do servidor não pode aparecer em nenhum lugar do pacote.
        Assert.DoesNotContain(owner.Secret.Take(8).ToArray().ToHex(), packet.ToHex(), StringComparison.Ordinal);
    }

    [Fact]
    public void AdWithBadSignatureTimeOrNameIsRejected()
    {
        using var owner = new Owner();
        var good = PublicServerPackets.Ad(owner.Id, owner.Signer, owner.Tag, "Os Brabos", 3, Now);
        Assert.True(PublicServerPackets.TryReadAd(good, Now, out _));

        var changedName = (byte[])good.Clone();
        changedName[changedName.Length - SpaceSigner.SignatureBytes - 1] ^= 0x01;           // mexeu no nome
        Assert.False(PublicServerPackets.TryReadAd(changedName, Now, out _));
        var changedMembers = (byte[])good.Clone();
        changedMembers[RoomPacket.HeaderSize + 1 + RoomKeys.TagBytes + 1] ^= 0x01;
        Assert.False(PublicServerPackets.TryReadAd(changedMembers, Now, out _));
        var otherOwner = (byte[])good.Clone();
        otherOwner[5] ^= 0x01;                                          // o id do dono é parte do que foi assinado
        Assert.False(PublicServerPackets.TryReadAd(otherOwner, Now, out _));
        Assert.False(PublicServerPackets.TryReadAd(good[..^1], Now, out _));
        Assert.False(PublicServerPackets.TryReadAd(good, Now.AddMinutes(10), out _));   // anúncio velho (repetição)
        Assert.False(PublicServerPackets.TryReadAd(good, Now.AddMinutes(-10), out _));  // hora do futuro
        Assert.False(PublicServerPackets.TryReadAd([], Now, out _));
    }

    [Fact]
    public void JoinRequestRoundTripsAndRejectsGarbage()
    {
        using var owner = new Owner();
        var requester = Guid.NewGuid();
        using var ephemeral = PublicServerPackets.NewEphemeral(out var key);
        var packet = PublicServerPackets.Join(requester, owner.Tag, key, Now);
        Assert.True(PublicServerPackets.TryReadJoin(packet, Now, out var who, out var tag, out var read));
        Assert.Equal(requester, who);
        Assert.Equal(owner.Tag, tag);
        Assert.Equal(key, read);
        Assert.False(PublicServerPackets.TryReadJoin(packet, Now.AddMinutes(5), out _, out _, out _));
        var notOnCurve = (byte[])packet.Clone();
        notOnCurve[^3] ^= 0xFF;
        Assert.False(PublicServerPackets.TryReadJoin(notOnCurve, Now, out _, out _, out _));
        Assert.False(PublicServerPackets.TryReadJoin(packet[..^1], Now, out _, out _, out _));
    }

    [Fact]
    public void OnlyTheRequesterOpensTheInvite()
    {
        using var owner = new Owner();
        var ad = ReadAd(owner);
        var requester = Guid.NewGuid();
        using var mine = PublicServerPackets.NewEphemeral(out var myKey);
        var reply = PublicServerPackets.Invite(owner.Id, owner.Signer, requester, owner.Tag, myKey, owner.Code, Now);

        Assert.True(PublicServerPackets.TryOpenInvite(reply, Now, ad, requester, mine, myKey, out var invite, out var code));
        Assert.Equal(owner.Secret, invite.Secret);
        Assert.Equal(owner.Code, code);
        // O convite não aparece em claro na rede.
        Assert.DoesNotContain("SF3-", System.Text.Encoding.UTF8.GetString(reply), StringComparison.Ordinal);

        // Outra pessoa na rede (com outra chave descartável, ou a mesma resposta para outro id) não abre.
        using var eavesdropper = PublicServerPackets.NewEphemeral(out var otherKey);
        Assert.False(PublicServerPackets.TryOpenInvite(reply, Now, ad, requester, eavesdropper, myKey, out _, out _));
        Assert.False(PublicServerPackets.TryOpenInvite(reply, Now, ad, Guid.NewGuid(), mine, myKey, out _, out _));
        Assert.False(PublicServerPackets.TryOpenInvite(reply, Now, ad, requester, mine, otherKey, out _, out _));
        // Resposta velha.
        Assert.False(PublicServerPackets.TryOpenInvite(reply, Now.AddMinutes(10), ad, requester, mine, myKey, out _, out _));
        // Mexida no meio do caminho.
        var tampered = (byte[])reply.Clone();
        tampered[RoomPacket.HeaderSize + 140] ^= 0x01;
        Assert.False(PublicServerPackets.TryOpenInvite(tampered, Now, ad, requester, mine, myKey, out _, out _));
    }

    [Fact]
    public void AFakeOwnerCannotHandOverAnotherServer()
    {
        using var real = new Owner();
        using var fake = new Owner();
        var ad = ReadAd(real);
        var requester = Guid.NewGuid();
        using var mine = PublicServerPackets.NewEphemeral(out var myKey);

        // O falso assina com a chave dele: não bate com a do anúncio.
        var forged = PublicServerPackets.Invite(real.Id, fake.Signer, requester, real.Tag, myKey, fake.Code, Now);
        Assert.False(PublicServerPackets.TryOpenInvite(forged, Now, ad, requester, mine, myKey, out _, out _));
        // O dono de verdade responde com um convite de outro servidor: o convite não é do que o anúncio diz.
        var swapped = PublicServerPackets.Invite(real.Id, real.Signer, requester, real.Tag, myKey, fake.Code, Now);
        Assert.False(PublicServerPackets.TryOpenInvite(swapped, Now, ad, requester, mine, myKey, out _, out _));
        // Convite do mesmo servidor mas dizendo que o dono é outro.
        var otherOwnerCode = new SpaceInvite(real.Secret, "X", new SpaceOwnerHint(fake.Id, SpaceSigner.ShortHash(fake.Signer.PublicKey))).ToCode();
        var wrongHint = PublicServerPackets.Invite(real.Id, real.Signer, requester, real.Tag, myKey, otherOwnerCode, Now);
        Assert.False(PublicServerPackets.TryOpenInvite(wrongHint, Now, ad, requester, mine, myKey, out _, out _));
    }

    [Fact]
    public void BookKeepsFewIgnoresReplaysAndExpires()
    {
        var book = new PublicServerBook();
        using var a = new Owner();
        var first = ReadAd(a, "Um", 2, Now);
        Assert.True(book.Accept(first, "10.0.0.5", Now));
        Assert.False(book.Accept(first, "10.0.0.5", Now.AddSeconds(2)));            // igual: nada mudou
        Assert.False(book.Accept(ReadAd(a, "Velho", 9, Now.AddSeconds(-30)), "10.0.0.5", Now.AddSeconds(3)));
        var newer = ReadAd(a, "Um", 5, Now.AddSeconds(5));
        Assert.True(book.Accept(newer, "10.0.0.5", Now.AddSeconds(5)));
        // O mesmo anúncio reenviado por outra origem não muda para onde vão os pedidos de entrada.
        Assert.False(book.Accept(newer, "10.0.0.66", Now.AddSeconds(5)));
        Assert.Equal("10.0.0.5", book.Find(newer.Key, Now.AddSeconds(5))!.Value.Source);
        Assert.Equal(5, book.Current(Now.AddSeconds(6)).Single().Ad.Members);
        Assert.Empty(book.Current(Now.AddSeconds(60)));

        // Uma origem só enche poucas entradas; no total, até o limite.
        var many = new List<Owner>();
        for (var i = 0; i < PublicServerBook.MaxServers + 10; i++) many.Add(new Owner());
        var accepted = 0;
        for (var i = 0; i < many.Count; i++)
            if (book.Accept(ReadAd(many[i]), i < 20 ? "10.0.0.9" : $"10.0.1.{i}", Now.AddSeconds(100))) accepted++;
        Assert.True(accepted <= PublicServerBook.MaxServers);
        Assert.True(book.Current(Now.AddSeconds(101)).Count(e => e.Source == "10.0.0.9") <= PublicServerBook.MaxPerSource);
        foreach (var owner in many) owner.Dispose();
    }

    [Fact]
    public void LimiterCapsPerSourceAndTotalInsideTheWindow()
    {
        var limiter = new PublicServerLimiter(perSource: 2, total: 3, window: TimeSpan.FromSeconds(10));
        Assert.True(limiter.Allow("a", Now));
        Assert.True(limiter.Allow("a", Now));
        Assert.False(limiter.Allow("a", Now));
        Assert.True(limiter.Allow("b", Now));
        Assert.False(limiter.Allow("c", Now));                       // 3 no total
        Assert.True(limiter.Allow("c", Now.AddSeconds(11)));         // a janela passou
    }
}

internal static class HexExtensions
{
    public static string ToHex(this byte[] bytes) => Convert.ToHexString(bytes);
}
