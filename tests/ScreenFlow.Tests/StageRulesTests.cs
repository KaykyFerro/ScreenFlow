using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) O Palco: num servidor com dono, só quem modera fala; na sala da rede, todo mundo.</summary>
public sealed class StageRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Tag = RoomKeys.Tag(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    [Theory]
    [InlineData("Palco", true)]
    [InlineData(" palco ", true)]
    [InlineData("PALCO", true)]
    [InlineData("Palco 2", false)]
    [InlineData("Geral", false)]
    [InlineData(null, false)]
    public void OnlyTheChannelNamedPalcoIsAStage(string? name, bool stage) => Assert.Equal(stage, StageRules.IsStage(name));

    [Fact]
    public void WithoutOwnerOrRolesEveryoneSpeaks()
    {
        Assert.True(StageRules.CanSpeak(null, Guid.NewGuid()));
        Assert.True(StageRules.CanSpeak(SpaceGovernanceState.Unowned, Guid.NewGuid()));
    }

    [Fact]
    public void InAServerOnlyTheOwnerAndModeratorsSpeak()
    {
        using var ownerKey = SpaceSigner.Create();
        var owner = Guid.NewGuid();
        var moderator = Guid.NewGuid();
        var channels = Guid.NewGuid();
        var listener = Guid.NewGuid();
        var governance = new SpaceGovernance(Tag);
        Assert.NotNull(governance.Claim(ownerKey, owner, Now, out var problem));
        var kick = governance.SaveRole(ownerKey, owner, null, new RoleDefinition("Moderador", 0, SpacePermission.Kick, 5), Now.AddSeconds(1), out problem);
        Assert.True(kick is not null, problem);
        var manage = governance.SaveRole(ownerKey, owner, null, new RoleDefinition("Canais", 0, SpacePermission.ManageChannels, 4), Now.AddSeconds(2), out problem);
        Assert.True(manage is not null, problem);
        var chat = governance.SaveRole(ownerKey, owner, null, new RoleDefinition("Conversa", 0, SpacePermission.ManageMessages, 3), Now.AddSeconds(3), out problem);
        Assert.True(chat is not null, problem);
        Assert.NotNull(governance.SetMemberRoles(ownerKey, owner, moderator, SpaceSigner.Create().PublicKey, [kick!.Key], Now.AddSeconds(4), out problem));
        Assert.NotNull(governance.SetMemberRoles(ownerKey, owner, channels, SpaceSigner.Create().PublicKey, [manage!.Key], Now.AddSeconds(5), out problem));
        Assert.NotNull(governance.SetMemberRoles(ownerKey, owner, listener, SpaceSigner.Create().PublicKey, [chat!.Key], Now.AddSeconds(6), out problem));
        var state = governance.State;

        Assert.True(StageRules.CanSpeak(state, owner));
        Assert.True(StageRules.CanSpeak(state, moderator));
        Assert.False(StageRules.CanSpeak(state, channels)); // criar canais o "@todos" já pode: não é moderar
        Assert.False(StageRules.CanSpeak(state, listener)); // cargo sem moderar não fala
        Assert.False(StageRules.CanSpeak(state, Guid.NewGuid())); // quem não tem cargo só ouve
    }
}
