using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) Emojis do servidor: quem pode mandar, nomes, limites, o mesmo resultado em todo PC e reações com eles.</summary>
public class ServerEmojiTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)(i + 3)).ToArray();
    private static readonly byte[] Tag = RoomKeys.Tag(Secret);

    private sealed class Person : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public SpaceSigner Signer { get; } = SpaceSigner.Create();
        public void Dispose() => Signer.Dispose();
    }

    private static RoomBlobRef Icon(char c = 'a', int size = 4096) => new(new string(c, 32), size);

    private static SpaceGovernance Owned(Person owner, out SpaceCharter charter)
    {
        var governance = new SpaceGovernance(Tag);
        charter = governance.Claim(owner.Signer, owner.Id, Now, out var problem)!;
        Assert.Null(problem);
        return governance;
    }

    [Fact]
    public void OwnerAddsAndDeletesEmojis()
    {
        using var owner = new Person();
        var governance = Owned(owner, out _);
        Assert.NotNull(governance.SetEmoji(owner.Signer, owner.Id, null, "Gato_Feliz", Icon(), Now.AddSeconds(1), out var problem));
        Assert.Null(problem);
        var emoji = governance.State.EmojiNamed("gato_feliz");
        Assert.NotNull(emoji);
        Assert.Equal(1, emoji!.Slot);
        Assert.Equal(SpaceEmojis.ReactionBase, emoji.ReactionIndex);
        Assert.True(ChatReactionSet.IsValid(emoji.ReactionIndex));

        Assert.NotNull(governance.DeleteEmoji(owner.Signer, owner.Id, 1, Now.AddSeconds(2), out problem));
        Assert.Empty(governance.State.Emojis);
    }

    [Fact]
    public void OnlyWhoHasThePermissionManagesEmojis()
    {
        using var owner = new Person();
        using var member = new Person();
        using var helper = new Person();
        var governance = Owned(owner, out _);
        Assert.Null(governance.SetEmoji(member.Signer, member.Id, null, "oi", Icon(), Now.AddSeconds(1), out var problem));
        Assert.NotNull(problem);

        var role = governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("Artista", 0, SpacePermission.ManageEmojis, 10), Now.AddSeconds(2), out problem)!;
        Assert.NotNull(role);
        Assert.NotNull(governance.SetMemberRoles(owner.Signer, owner.Id, helper.Id, helper.Signer.PublicKey, [role.Key], Now.AddSeconds(3), out problem));
        Assert.NotNull(governance.SetEmoji(helper.Signer, helper.Id, null, "festa", Icon('b'), Now.AddSeconds(4), out problem));
        Assert.NotNull(governance.State.EmojiNamed("festa"));
        // Sem o cargo o emoji que a pessoa assinou não vale em outro PC.
        var copy = new SpaceGovernance(Tag);
        Assert.True(copy.MergeCharters([governance.Charter!]));
        copy.Merge(governance.Entries, Now.AddMinutes(1));
        Assert.NotNull(copy.State.EmojiNamed("festa"));
    }

    [Fact]
    public void AnEmojiSignedByNobodyWithPowerIsIgnored()
    {
        using var owner = new Person();
        using var intruder = new Person();
        var governance = Owned(owner, out _);
        var forged = GovernanceEntry.Create(Tag, intruder.Signer, GovernanceKind.Emoji, SpaceEmojis.KeyOf(1), Now.ToUnixTimeMilliseconds() + 5, intruder.Id,
            GovernancePayload.Emoji(new EmojiDefinition("golpe", Icon(), false)));
        governance.Merge([forged], Now.AddMinutes(1));
        Assert.Empty(governance.State.Emojis);
    }

    [Fact]
    public void NamesAreUniqueCleanedAndLimited()
    {
        using var owner = new Person();
        var governance = Owned(owner, out _);
        Assert.Equal("mu_emoji1", SpaceEmojis.CleanName("  Méu_Emoji!1 "));
        Assert.NotNull(governance.SetEmoji(owner.Signer, owner.Id, null, "um", Icon(), Now.AddSeconds(1), out var problem));
        Assert.Null(governance.SetEmoji(owner.Signer, owner.Id, null, "um", Icon('c'), Now.AddSeconds(2), out problem));
        Assert.Equal("Já existe um emoji com esse nome.", problem);
        Assert.Null(governance.SetEmoji(owner.Signer, owner.Id, null, "x", Icon(), Now.AddSeconds(3), out problem));
        Assert.Null(governance.SetEmoji(owner.Signer, owner.Id, null, "grande", Icon(size: SpaceEmojis.MaxBytes + 1), Now.AddSeconds(3), out problem));
        for (var i = 2; i <= SpaceEmojis.MaxPerServer; i++)
            Assert.NotNull(governance.SetEmoji(owner.Signer, owner.Id, null, $"e{i:00}", Icon("0123456789abcdef"[i % 16]), Now.AddSeconds(10 + i), out problem));
        Assert.Null(governance.SetEmoji(owner.Signer, owner.Id, null, "extra", Icon('f'), Now.AddMinutes(5), out problem));
        Assert.Equal(SpaceEmojis.MaxPerServer, governance.State.Emojis.Count);
    }

    [Theory]
    [InlineData("emoji1", true)]
    [InlineData("emoji50", true)]
    [InlineData("emoji51", false)]
    [InlineData("emoji0", false)]
    [InlineData("emoji01", false)]
    [InlineData("emoji", false)]
    [InlineData("emojix", false)]
    public void SlotKeysAreStrict(string key, bool ok) => Assert.Equal(ok, SpaceEmojis.TrySlot(key, out _));

    [Fact]
    public void PayloadRejectsMalformedBytes()
    {
        var good = GovernancePayload.Emoji(new EmojiDefinition("ok", Icon(), false));
        Assert.NotNull(GovernancePayload.ReadEmoji(good));
        Assert.Null(GovernancePayload.ReadEmoji(good[..^1]));
        var upper = (byte[])good.Clone();
        upper[1] = (byte)'O';
        Assert.Null(GovernancePayload.ReadEmoji(upper));
        Assert.Null(GovernancePayload.ReadEmoji([]));
        Assert.Throws<ArgumentException>(() => GovernancePayload.Emoji(new EmojiDefinition("ok", null, false)));
    }

    [Fact]
    public void TextSplitsOnlyKnownEmojis()
    {
        var known = new SpaceEmoji(1, "gato", Icon());
        var parts = SpaceEmojis.Split("oi :gato: e :cachorro: tchau", name => name == "gato" ? known : null);
        Assert.Equal(["oi ", ":gato:", " e :cachorro: tchau"], parts.Select(p => p.Text));
        Assert.Equal(known, parts[1].Emoji);
        Assert.Empty(SpaceEmojis.Split(null, _ => known));
    }

    [Fact]
    public void ReactionsAcceptServerEmojisWithinLimits()
    {
        var book = new ReactionBook();
        var author = Guid.NewGuid();
        var reactor = Guid.NewGuid();
        Assert.True(book.Set(author, 1, SpaceEmojis.ReactionBase + 3, reactor, true));
        Assert.False(book.Set(author, 1, SpaceEmojis.ReactionBase + SpaceEmojis.MaxPerServer, reactor, true));
        Assert.False(book.Set(author, 1, 30, reactor, true));
        Assert.Contains(book.For(author, 1, reactor), c => c.Emoji == SpaceEmojis.ReactionBase + 3 && c.Mine);
        for (var i = 0; i < ChatReactionSet.Emojis.Count; i++) book.Set(author, 1, i, reactor, true);
        for (var i = 0; i < 30; i++) book.Set(author, 1, SpaceEmojis.ReactionBase + i, reactor, true);
        Assert.True(book.For(author, 1, reactor).Count <= ReactionBook.MaxEmojisPerMessage);
        Assert.True(book.Set(author, 1, SpaceEmojis.ReactionBase + 3, reactor, false));
    }
}
