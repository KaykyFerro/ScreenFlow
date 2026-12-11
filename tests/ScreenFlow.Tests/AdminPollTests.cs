using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.3) Enquetes de administração: peso do dono, prazo de 1 minuto, empate pelo lado do dono e validação das ações.</summary>
public sealed class AdminPollTests
{
    private static readonly Guid Owner = Guid.NewGuid(), Ana = Guid.NewGuid(), Bia = Guid.NewGuid(), Caio = Guid.NewGuid(), Dani = Guid.NewGuid();
    private static readonly Guid[] Members = [Owner, Ana, Bia, Caio, Dani];
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);
    private static readonly AdminActionSpec MuteCaio = new(AdminAction.MuteVoice, Caio, TimeSpan.FromMinutes(5));

    private static AdminPoll Open(AdminActionSpec? spec = null, Guid? initiator = null)
    {
        var book = new AdminPollBook();
        var poll = book.Start(Guid.NewGuid(), spec ?? MuteCaio, initiator ?? Ana, Owner, Members, T0, out var problem);
        Assert.Null(problem);
        return Assert.IsType<AdminPoll>(poll);
    }

    [Fact]
    public void TheInitiatorVotesYesAndTheWindowIsOneMinute()
    {
        var poll = Open();
        Assert.Equal(true, poll.VoteOf(Ana));
        Assert.Equal(TimeSpan.FromMinutes(1), AdminPolls.Window);
        Assert.Equal(AdminPollOutcome.Open, poll.Result(Owner, T0.AddSeconds(59)).Outcome);
        Assert.NotEqual(AdminPollOutcome.Open, poll.Result(Owner, T0.AddSeconds(60)).Outcome);
    }

    [Fact]
    public void TheOwnersVoteIsWorthTwoPoints()
    {
        var poll = Open();
        Assert.True(poll.Vote(Owner, false, Owner, T0.AddSeconds(5)));
        Assert.True(poll.Vote(Bia, true, Owner, T0.AddSeconds(6)));
        var result = poll.Result(Owner, T0.AddSeconds(61));
        // sim: Ana + Bia = 2 pontos; não: dono = 2 pontos. Empate, e o dono votou não.
        Assert.Equal((2, 2), (result.YesPoints, result.NoPoints));
        Assert.Equal(AdminPollOutcome.Rejected, result.Outcome);
    }

    [Fact]
    public void ATieGoesToTheSideTheOwnerIsOn()
    {
        var poll = Open();
        poll.Vote(Owner, true, Owner, T0.AddSeconds(5));       // sim: 1 + 2 = 3
        poll.Vote(Bia, false, Owner, T0.AddSeconds(6));
        poll.Vote(Dani, false, Owner, T0.AddSeconds(7));       // não: 2... mais um para empatar
        poll.Vote(Caio, true, Owner, T0.AddSeconds(8)); // o alvo não vota
        var result = poll.Result(Owner, T0.AddSeconds(61));
        Assert.Equal(3, result.YesPoints);
        Assert.Equal(2, result.NoPoints);
        Assert.Equal(AdminPollOutcome.Passed, result.Outcome);
    }

    [Fact]
    public void ExactTieFollowsTheOwnerAndWithoutTheOwnerVoteItIsRejected()
    {
        var poll = Open();                                      // Ana: sim
        poll.Vote(Bia, false, Owner, T0.AddSeconds(5));         // 1 x 1
        var noOwner = poll.Result(Owner, T0.AddSeconds(61));
        Assert.Equal((1, 1, AdminPollOutcome.Rejected), (noOwner.YesPoints, noOwner.NoPoints, noOwner.Outcome));
        Assert.Contains("dono", noOwner.Reason);

        var tied = Open(new AdminActionSpec(AdminAction.TransferOwner, Bia));
        tied.Vote(Dani, false, Owner, T0.AddSeconds(2));
        tied.Vote(Caio, false, Owner, T0.AddSeconds(3));        // sim 1 (Ana), não 2
        tied.Vote(Owner, true, Owner, T0.AddSeconds(4));        // sim 3, não 2
        Assert.Equal(AdminPollOutcome.Passed, tied.Result(Owner, T0.AddSeconds(61)).Outcome);
        var ownerNo = Open();
        ownerNo.Vote(Bia, true, Owner, T0.AddSeconds(2));       // sim 2 (Ana, Bia)
        ownerNo.Vote(Owner, false, Owner, T0.AddSeconds(3));    // não 2
        var r = ownerNo.Result(Owner, T0.AddSeconds(61));
        Assert.Equal((2, 2, AdminPollOutcome.Rejected), (r.YesPoints, r.NoPoints, r.Outcome));
        Assert.Contains("lado do dono", r.Reason);
    }

    [Fact]
    public void TooFewVotesIsNoQuorumAndAFullHouseClosesEarly()
    {
        var poll = Open();                                      // só Ana
        Assert.Equal(AdminPollOutcome.NoQuorum, poll.Result(Owner, T0.AddSeconds(61)).Outcome);
        // Todos os que podem votar (o alvo não) votaram: acaba antes do prazo.
        poll.Vote(Owner, true, Owner, T0.AddSeconds(1));
        poll.Vote(Bia, true, Owner, T0.AddSeconds(2));
        Assert.Equal(AdminPollOutcome.Open, poll.Result(Owner, T0.AddSeconds(3)).Outcome);
        poll.Vote(Dani, false, Owner, T0.AddSeconds(4));
        Assert.Equal(AdminPollOutcome.Passed, poll.Result(Owner, T0.AddSeconds(5)).Outcome);
        Assert.False(poll.Vote(Caio, false, Owner, T0.AddSeconds(6)), "o alvo não vota e a enquete já acabou");
    }

    [Fact]
    public void VotesAreOncePerPersonAndNotAfterTheDeadline()
    {
        var poll = Open();
        Assert.False(poll.Vote(Ana, false, Owner, T0.AddSeconds(2)));
        Assert.False(poll.Vote(Caio, true, Owner, T0.AddSeconds(2)));
        Assert.False(poll.Vote(Guid.NewGuid(), true, Owner, T0.AddSeconds(2)));
        Assert.False(poll.Vote(Bia, true, Owner, T0.AddSeconds(61)));
    }

    [Theory]
    [InlineData(AdminAction.MuteVoice, null, 5, null, "Escolha uma pessoa.")]
    [InlineData(AdminAction.LockChannel, null, 5, "x", "Esta ação não tem texto.")]
    [InlineData(AdminAction.RenameServer, null, null, "", "Falta o texto (até 64 caracteres).")]
    [InlineData(AdminAction.SlowMode, null, 0, null, "A duração tem de ficar entre 1 minuto e 24 horas.")]
    [InlineData(AdminAction.BanChat, "caio", 2000, null, "A duração tem de ficar entre 1 minuto e 24 horas.")]
    [InlineData(AdminAction.PinMessage, "caio", null, "id", "Esta ação não tem pessoa como alvo.")]
    public void MalformedRequestsAreRefused(AdminAction action, string? who, int? minutes, string? text, string expected)
    {
        var target = who == "caio" ? Caio : (Guid?)null;
        var spec = new AdminActionSpec(action, target, minutes is { } m ? TimeSpan.FromMinutes(m) : null, text);
        Assert.Equal(expected, AdminPolls.Validate(spec, Ana, Owner, Members));
    }

    [Fact]
    public void TheOwnerCannotBeTargetedByPunishmentsButCanBeGivenTheServerAway()
    {
        Assert.NotNull(AdminPolls.Validate(new AdminActionSpec(AdminAction.Kick, Owner, TimeSpan.FromHours(1)), Ana, Owner, Members));
        Assert.NotNull(AdminPolls.Validate(new AdminActionSpec(AdminAction.TransferOwner, Owner), Ana, Owner, Members));
        Assert.Null(AdminPolls.Validate(new AdminActionSpec(AdminAction.TransferOwner, Bia), Ana, Owner, Members));
        Assert.NotNull(AdminPolls.Validate(new AdminActionSpec(AdminAction.MuteVoice, Ana, TimeSpan.FromMinutes(5)), Ana, Owner, Members));
        Assert.NotNull(AdminPolls.Validate(new AdminActionSpec(AdminAction.MuteVoice, Guid.NewGuid(), TimeSpan.FromMinutes(5)), Ana, Owner, Members));
    }

    [Fact]
    public void TheBookEnforcesCooldownDuplicatesAndTheOpenLimit()
    {
        var book = new AdminPollBook();
        Assert.NotNull(book.Start(Guid.NewGuid(), MuteCaio, Ana, Owner, Members, T0, out _));
        Assert.Null(book.Start(Guid.NewGuid(), new AdminActionSpec(AdminAction.BanChat, Caio, TimeSpan.FromMinutes(5)), Ana, Owner, Members, T0.AddSeconds(5), out var cooldown));
        Assert.Contains("Espere", cooldown);
        Assert.Null(book.Start(Guid.NewGuid(), MuteCaio, Bia, Owner, Members, T0.AddSeconds(5), out var same));
        Assert.Contains("igual", same);
        var kinds = new[] { AdminAction.BanChat, AdminAction.MuteChat, AdminAction.VoiceTimeout };
        var starters = new[] { Bia, Caio, Dani };
        for (var i = 0; i < kinds.Length; i++)
            Assert.NotNull(book.Start(Guid.NewGuid(), new AdminActionSpec(kinds[i], Ana == starters[i] ? Bia : Ana, TimeSpan.FromMinutes(5)), starters[i], Owner, Members, T0.AddSeconds(10 + i), out _));
        Assert.Null(book.Start(Guid.NewGuid(), new AdminActionSpec(AdminAction.SlowMode, null, TimeSpan.FromMinutes(5)), Owner, Owner, Members, T0.AddSeconds(20), out var tooMany));
        Assert.Contains("demais", tooMany);
        // Passado o prazo, abre outra.
        Assert.NotNull(book.Start(Guid.NewGuid(), new AdminActionSpec(AdminAction.SlowMode, null, TimeSpan.FromMinutes(5)), Owner, Owner, Members, T0.AddSeconds(70), out _));
    }
}
