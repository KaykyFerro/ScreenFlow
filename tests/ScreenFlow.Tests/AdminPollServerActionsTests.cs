using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.3) As enquetes que não são contra uma pessoa: fixar mensagem, limpar o chat, travar canal, renomear o servidor e dar cargo.</summary>
public sealed class AdminPollServerActionsTests : IDisposable
{
    private static readonly byte[] Tag = Enumerable.Range(1, RoomKeys.TagBytes).Select(i => (byte)i).ToArray();
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<Guid, SpaceSigner> _signers = [];
    private readonly Guid _owner = Guid.NewGuid();
    private readonly List<Guid> _members = [];
    private readonly SpaceGovernance _origin;

    public AdminPollServerActionsTests()
    {
        _origin = Create();
        Assert.NotNull(_origin.Claim(Signer(_owner), _owner, T0, out _));
        for (var i = 0; i < 6; i++)
        {
            var id = Guid.NewGuid();
            Assert.NotNull(_origin.SetMemberRoles(Signer(_owner), _owner, id, Signer(id).PublicKey, [], T0, out _));
            _members.Add(id);
        }
    }

    public void Dispose() { foreach (var s in _signers.Values) s.Dispose(); }

    private SpaceSigner Signer(Guid id) => _signers.TryGetValue(id, out var s) ? s : _signers[id] = SpaceSigner.Create();
    private static SpaceGovernance Create() => new(Tag) { PollProofValidator = KickPolls.CreateValidator(Tag) };

    private SpaceGovernance Other()
    {
        var other = Create();
        Assert.True(other.MergeCharters(_origin.Charters));
        other.Merge(_origin.Entries, T0.AddSeconds(30));
        return other;
    }

    private AdminPoll Passed(AdminActionSpec spec, string text = "")
    {
        var who = _members[0];
        var poll = new AdminPoll(Guid.NewGuid(), spec, who, T0.ToUnixTimeMilliseconds(), AdminPolls.EligibleVoterCount(_origin.State, spec), T0) { Owner = _owner, Text = text };
        foreach (var voter in new[] { who, _owner, _members[2] })
            poll.Add(voter, AdminPolls.SignVote(Signer(voter), Tag, poll, voter, true));
        Assert.True(poll.Passed);
        return poll;
    }

    private GovernanceEntry Apply(AdminPoll poll, int seconds = 20)
    {
        var entry = _origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(seconds), out var problem);
        Assert.Null(problem);
        Assert.NotNull(entry);
        return entry!;
    }

    [Fact]
    public void TheSpecCarriesItsArgumentOnTheWire()
    {
        var spec = AdminPolls.Make(AdminAction.LockChannel, Guid.NewGuid(), 600, "Música");
        var bytes = spec.ToBytes();
        Assert.Equal(AdminActionSpec.WireBytes, bytes.Length);
        Assert.Equal(spec, AdminActionSpec.Read(bytes));
        Assert.Equal(Guid.Empty, spec.Target);                                   // ação do servidor: sem pessoa
        Assert.Equal(AdminPolls.ArgOf(AdminAction.LockChannel, "musica"), spec.Arg); // "Música" e "musica" são o mesmo canal
    }

    [Fact]
    public void TheStartPacketCarriesTheText()
    {
        var spec = AdminPolls.Make(AdminAction.RenameServer, Guid.Empty, 0, "Casa da Ana");
        var notice = new AdminPollStartNotice(Guid.NewGuid(), spec, 123, 5, new byte[SpaceSigner.SignatureBytes], new byte[SpaceSigner.SignatureBytes], "Casa da Ana");
        var packet = RoomPacket.ChatControl(Guid.NewGuid(), notice);
        Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(packet), out var read));
        var back = Assert.IsType<AdminPollStartNotice>(read);
        Assert.Equal("Casa da Ana", back.Text);
        Assert.Equal(spec, back.Spec);
    }

    [Fact]
    public void ShapeChecksMatchTheKindOfAction()
    {
        Assert.Null(AdminPolls.CheckShape(AdminPolls.Make(AdminAction.ClearChat, Guid.Empty, 0, "geral")));
        Assert.NotNull(AdminPolls.CheckShape(new AdminActionSpec(AdminAction.ClearChat, _members[1], 0, AdminPolls.ArgOf(AdminAction.ClearChat, "geral")))); // sem pessoa
        Assert.NotNull(AdminPolls.CheckShape(new AdminActionSpec(AdminAction.ClearChat, Guid.Empty, 0)));          // sem canal
        Assert.NotNull(AdminPolls.CheckShape(new AdminActionSpec(AdminAction.LockChannel, Guid.Empty, 5, AdminPolls.ArgOf(AdminAction.LockChannel, "geral")))); // curto demais
        Assert.NotNull(AdminPolls.CheckShape(new AdminActionSpec(AdminAction.MuteVoice, _members[1], 300, Guid.NewGuid())));                          // argumento sobrando
        Assert.Null(AdminPolls.CheckShape(AdminPolls.Make(AdminAction.PinMessage, _members[1], 300, messageId: 42)));
        Assert.NotNull(AdminPolls.CheckShape(new AdminActionSpec(AdminAction.PinMessage, _members[1], 300)));                                           // sem mensagem
        Assert.Equal(42UL, AdminPolls.MessageIdOf(AdminPolls.MessageArg(42)));
    }

    [Fact]
    public void PinningAMessageAppliesOnEveryPcUntilItExpires()
    {
        var spec = AdminPolls.Make(AdminAction.PinMessage, _members[1], 600, messageId: 7);
        Assert.Null(AdminPolls.CanStart(_origin.State, _members[0], spec));
        Apply(Passed(spec));
        var other = Other();
        var when = T0.AddSeconds(30);
        Assert.True(other.State.IsMessagePinned(_members[1], 7, when));
        Assert.False(other.State.IsMessagePinned(_members[1], 8, when), "só aquela mensagem");
        Assert.False(other.State.IsMessagePinned(_members[2], 7, when), "de outra pessoa não");
        Assert.Single(other.State.PinnedMessages(when));
        Assert.False(other.State.IsMessagePinned(_members[1], 7, T0.AddSeconds(20 + 601)), "acaba no prazo");
        // Duas mensagens da mesma pessoa convivem.
        Apply(Passed(AdminPolls.Make(AdminAction.PinMessage, _members[1], 600, messageId: 9)), 25);
        Assert.Equal(2, Other().State.PinnedMessages(when).Count);
    }

    [Fact]
    public void LockingAChannelStopsAtTheDeadlineAndOnlyForThatChannel()
    {
        var spec = AdminPolls.Make(AdminAction.LockChannel, Guid.Empty, 600, "Música");
        Apply(Passed(spec, "Música"));
        var other = Other();
        var when = T0.AddSeconds(30);
        Assert.True(other.State.IsChannelLocked("musica", when));
        Assert.True(other.State.IsChannelLocked("MÚSICA", when));
        Assert.False(other.State.IsChannelLocked("geral", when));
        Assert.False(other.State.IsChannelLocked(null, when));
        Assert.False(other.State.IsChannelLocked("musica", T0.AddSeconds(20 + 601)));
    }

    [Fact]
    public void ClearingAChannelRemembersWhenItHappened()
    {
        var entry = Apply(Passed(AdminPolls.Make(AdminAction.ClearChat, Guid.Empty, 0, "geral"), "geral"));
        var other = Other();
        Assert.Equal(entry.Version, other.State.ChannelClearedAt(null));         // o chat sem nome é o "geral"
        Assert.Equal(entry.Version, other.State.ChannelClearedAt("Geral"));
        Assert.Null(other.State.ChannelClearedAt("musica"));
        // Continua valendo muito depois (não é um castigo por tempo).
        Assert.Equal(entry.Version, other.State.ChannelClearedAt("geral"));
    }

    [Fact]
    public void RenamingTheServerWinsOverAnOlderNameAndLosesToANewerOne()
    {
        var owner = Signer(_owner);
        Assert.NotNull(_origin.SetProfile(owner, _owner, new SpaceProfile("Antigo", null, 0), T0.AddSeconds(5), out _));
        Apply(Passed(AdminPolls.Make(AdminAction.RenameServer, Guid.Empty, 0, "Casa da Ana"), "Casa da Ana"), 20);
        Assert.Equal("Casa da Ana", Other().State.Profile?.Name);
        // O dono muda depois: vale o mais novo.
        Assert.NotNull(_origin.SetProfile(owner, _owner, new SpaceProfile("Do dono", null, 0), T0.AddSeconds(60), out _));
        Assert.Equal("Do dono", Other().State.Profile?.Name);
    }

    [Fact]
    public void RenamingWorksEvenBeforeAnyoneNamedTheServer()
    {
        Assert.Null(_origin.State.Profile);
        Apply(Passed(AdminPolls.Make(AdminAction.RenameServer, Guid.Empty, 0, "Casa"), "Casa"));
        Assert.Equal("Casa", Other().State.Profile?.Name);
    }

    [Fact]
    public void ARenameWithAnotherNameThanTheOneVotedIsRefused()
    {
        var poll = Passed(AdminPolls.Make(AdminAction.RenameServer, Guid.Empty, 0, "Casa"), "Casa");
        poll.Text = "Outro nome";                        // alguém troca o texto depois da votação
        Assert.Null(_origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(20), out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void GivingARoleAddsItToThePersonOnEveryPc()
    {
        var owner = Signer(_owner);
        var role = _origin.SaveRole(owner, _owner, null, new RoleDefinition("DJ", 0xFF8800, SpacePermission.SendMessages, 5), T0.AddSeconds(2), out _);
        Assert.NotNull(role);
        var roleId = _origin.State.Roles.Values.Single(r => r.Name == "DJ").Id;
        var spec = AdminPolls.Make(AdminAction.GiveRole, _members[1], 0, roleId);
        Assert.Null(AdminPolls.CanStart(_origin.State, _members[0], spec));
        Assert.Null(AdminPolls.CheckText(_origin.State, spec, roleId));
        Apply(Passed(spec, roleId));
        var other = Other();
        Assert.Contains(other.State.RolesOf(_members[1]), r => r.Id == roleId);
        Assert.DoesNotContain(other.State.RolesOf(_members[2]), r => r.Id == roleId);
        // O dono tira o cargo depois: vale o registro mais novo.
        Assert.NotNull(_origin.SetMemberRoles(owner, _owner, _members[1], Signer(_members[1]).PublicKey, [], T0.AddSeconds(90), out _));
        Assert.DoesNotContain(Other().State.RolesOf(_members[1]), r => r.Id == roleId);
    }

    [Fact]
    public void AdminRolesCanNotBeGivenByPoll()
    {
        var owner = Signer(_owner);
        Assert.NotNull(_origin.SaveRole(owner, _owner, null, new RoleDefinition("Mod", 0, SpacePermission.Kick | SpacePermission.SendMessages, 6), T0.AddSeconds(2), out _));
        var roleId = _origin.State.Roles.Values.Single(r => r.Name == "Mod").Id;
        var spec = AdminPolls.Make(AdminAction.GiveRole, _members[1], 0, roleId);
        Assert.NotNull(AdminPolls.CheckText(_origin.State, spec, roleId));
        Assert.NotNull(AdminPolls.CheckText(_origin.State, AdminPolls.Make(AdminAction.GiveRole, _members[1], 0, "todos"), "todos")); // o @todos não se dá
        Assert.NotNull(AdminPolls.CheckText(_origin.State, AdminPolls.Make(AdminAction.GiveRole, _members[1], 0, "aaaaaaaaaaaa"), "aaaaaaaaaaaa")); // não existe
        var poll = Passed(spec, roleId);
        Assert.Null(_origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(20), out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void TheOwnerCanNotBeGivenARole()
    {
        var spec = AdminPolls.Make(AdminAction.GiveRole, _owner, 0, "abcdefabcdef");
        Assert.NotNull(AdminPolls.CanStart(_origin.State, _members[0], spec));
    }

    [Fact]
    public void ServerWideActionsAreOfferedInTheirOwnList()
    {
        Assert.All(AdminPolls.ServerWide, a => Assert.False(AdminPolls.HasPersonTarget(a)));
        Assert.DoesNotContain(AdminAction.ClearChat, AdminPolls.All);
        Assert.Contains(AdminAction.GiveRole, AdminPolls.All);
        Assert.Equal(AdminPolls.All.Count, AdminPolls.All.Distinct().Count());
    }
}
