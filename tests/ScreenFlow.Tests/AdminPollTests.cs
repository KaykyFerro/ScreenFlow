using System.Text;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.3) Enquetes de administração: pontos 2/1, maioria dos pontos de quem pode votar, empate pelo dono, prova conferível por qualquer PC.</summary>
public sealed class AdminPollTests : IDisposable
{
    private static readonly byte[] Tag = Enumerable.Range(1, RoomKeys.TagBytes).Select(i => (byte)i).ToArray();
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<Guid, SpaceSigner> _signers = [];
    private readonly Guid _owner = Guid.NewGuid();
    private readonly List<Guid> _members = [];
    private readonly SpaceGovernance _governance;

    public AdminPollTests()
    {
        var ownerSigner = Signer(_owner);
        _governance = new SpaceGovernance(Tag);
        Assert.NotNull(_governance.Claim(ownerSigner, _owner, T0, out var problem));
        Assert.Null(problem);
        for (var i = 0; i < 6; i++) AddMember();
    }

    public void Dispose() { foreach (var signer in _signers.Values) signer.Dispose(); }

    private SpaceSigner Signer(Guid id) => _signers.TryGetValue(id, out var s) ? s : _signers[id] = SpaceSigner.Create();

    private Guid AddMember()
    {
        var id = Guid.NewGuid();
        Assert.NotNull(_governance.SetMemberRoles(Signer(_owner), _owner, id, Signer(id).PublicKey, [], T0, out var problem));
        Assert.Null(problem);
        _members.Add(id);
        return id;
    }

    private SpaceGovernanceState State => _governance.State;

    private AdminPoll Open(AdminAction action, Guid? target = null, int seconds = 300, Guid? initiator = null, int? eligible = null, SpaceGovernanceState? state = null)
    {
        var who = initiator ?? _members[0];
        var spec = new AdminActionSpec(action, target ?? _members[1], AdminPolls.NeedsDuration(action) ? seconds : 0);
        var snapshot = state ?? State;
        var count = eligible ?? AdminPolls.EligibleVoterCount(snapshot, spec);
        var id = Guid.NewGuid();
        var started = T0.ToUnixTimeMilliseconds();
        var vote = new AdminVote(true, Signer(who).Sign(AdminPolls.VoteData(Tag, id, spec, started, who, true)));
        var poll = new AdminPoll(id, spec, who, started, count, T0) { Owner = _owner };
        poll.Add(who, vote);
        return poll;
    }

    private void Cast(AdminPoll poll, Guid voter, bool yes)
        => Assert.True(poll.Add(voter, AdminPolls.SignVote(Signer(voter), Tag, poll, voter, yes)));

    [Fact]
    public void TheOwnersVoteIsWorthTwoAndTheTotalCountsEveryoneWhoCouldVote()
    {
        var poll = Open(AdminAction.MuteVoice);                   // alvo _members[1] não vota: 6 membros - 1 + dono = 6
        Assert.Equal(6, poll.Eligible);
        Assert.Equal(7, poll.TotalPoints);                        // 6 pessoas + 1 ponto extra do dono
        Assert.Equal(1, poll.YesPoints);
        Cast(poll, _owner, true);
        Assert.Equal(3, poll.YesPoints);
        Assert.False(poll.Passed);                                // 3 de 7: precisa de mais de 3,5
        Cast(poll, _members[2], true);
        Assert.True(poll.Passed);                                 // 4 de 7
    }

    [Fact]
    public void ANoVoteNeverBlocksAProvableMajority()
    {
        var poll = Open(AdminAction.BanChat);
        Cast(poll, _members[2], true);
        Cast(poll, _members[3], false);
        Cast(poll, _members[4], true);
        Cast(poll, _members[5], true);                            // sim: 4 pontos de 7 (os "não" nem entram)
        Assert.True(poll.Passed);
        Assert.NotNull(AdminPolls.BuildProof(poll));
    }

    [Fact]
    public void AnExactTieIsWonByTheOwnersYesAndOnlyByIt()
    {
        // Total par: 7 pessoas que votam (6 membros + dono, alvo fora = 6... ajusta com mais um membro).
        AddMember();
        var poll = Open(AdminAction.MuteChat);                    // 7 membros - alvo + dono = 7 pessoas, total 8
        Assert.Equal(8, poll.TotalPoints);
        Cast(poll, _members[2], true);
        Cast(poll, _members[3], true);                            // 3 de 8
        Assert.False(poll.Passed);
        Cast(poll, _owner, true);                                 // 5 de 8: já é maioria
        Assert.True(poll.Passed);

        var tie = Open(AdminAction.MuteChat);
        Cast(tie, _members[2], true);
        Cast(tie, _members[3], true);
        Cast(tie, _members[4], true);                             // 4 de 8: empate, o dono não votou
        Assert.False(tie.Passed);
        Cast(tie, _owner, false);
        Assert.False(tie.Passed);
        Assert.Equal(AdminPollOutcome.Open, tie.OutcomeAt(T0.AddSeconds(5)));      // ainda dá para vir mais "sim"
        Assert.Equal(AdminPollOutcome.Expired, tie.OutcomeAt(T0.AddSeconds(61)));  // e no fim do prazo não mudou nada

        var ownerTie = Open(AdminAction.MuteChat);               // sim: iniciador (1) + dono (2) + 1 = 4 de 8
        Cast(ownerTie, _owner, true);
        Cast(ownerTie, _members[2], true);
        Assert.True(ownerTie.Passed);
    }

    [Fact]
    public void NoOneDecidesAlone()
    {
        var small = new SpaceGovernance(Tag);
        small.Claim(Signer(_owner), _owner, T0, out _);
        var a = Guid.NewGuid();
        small.SetMemberRoles(Signer(_owner), _owner, a, Signer(a).PublicKey, [], T0, out _);
        var target = Guid.NewGuid();
        small.SetMemberRoles(Signer(_owner), _owner, target, Signer(target).PublicKey, [], T0, out _);
        // Só o membro e o dono podem votar (o alvo fica de fora): 2 pessoas, 3 pontos.
        Assert.Equal(2, AdminPolls.EligibleVoterCount(small.State, new AdminActionSpec(AdminAction.MuteVoice, target, 300)));
        var poll = Open(AdminAction.MuteVoice, target, initiator: a, state: small.State);
        Assert.False(poll.Passed, "um voto só (1 de 3 pontos, 1 votante) não passa");
        Cast(poll, _owner, true);
        Assert.True(poll.Passed);
    }

    [Fact]
    public void RejectedWhenEvenAllMissingYesVotesWouldNotBeEnough()
    {
        var poll = Open(AdminAction.MuteVoice);
        Cast(poll, _owner, false);                                // dono disse não: 2 pontos fora
        Cast(poll, _members[2], false);
        Cast(poll, _members[3], false);                           // 4 pontos não de 7: não dá mais
        Assert.Equal(AdminPollOutcome.Rejected, poll.OutcomeAt(T0.AddSeconds(10)));
        Assert.Equal(AdminPollOutcome.Open, Open(AdminAction.MuteVoice).OutcomeAt(T0.AddSeconds(10)));
        Assert.Equal(AdminPollOutcome.Expired, Open(AdminAction.MuteVoice).OutcomeAt(T0.AddSeconds(61)));
    }

    [Fact]
    public void AValidProofIsAcceptedByAnyPcAndIgnoresMissingNoVotes()
    {
        var poll = Open(AdminAction.VoiceTimeout);
        Cast(poll, _owner, true);
        Cast(poll, _members[2], true);
        Cast(poll, _members[3], false);                           // o "não" fica fora da prova
        var proof = AdminPolls.BuildProof(poll)!;
        Assert.NotNull(proof);
        var signer = Signer(poll.Initiator);
        var version = T0.ToUnixTimeMilliseconds() + 20_000;
        Assert.True(AdminPolls.VerifyProof(Tag, proof, poll.Initiator, version, State, key => key.AsSpan().SequenceEqual(signer.PublicKey), out var spec));
        Assert.Equal(poll.Spec, spec);
    }

    [Fact]
    public void ForgedOrAlteredProofsAreRefused()
    {
        var poll = Open(AdminAction.MuteVoice);
        Cast(poll, _owner, true);
        Cast(poll, _members[2], true);
        var proof = AdminPolls.BuildProof(poll)!;
        var signer = Signer(poll.Initiator);
        bool Check(byte[] p, long? at = null, Guid? author = null, SpaceGovernanceState? state = null)
            => AdminPolls.VerifyProof(Tag, p, author ?? poll.Initiator, at ?? T0.ToUnixTimeMilliseconds() + 5000, state ?? State, k => k.AsSpan().SequenceEqual(signer.PublicKey), out _);
        Assert.True(Check(proof));

        // Troca do alvo: as assinaturas dos votos eram de outro pedido.
        var other = (byte[])proof.Clone();
        _members[3].TryWriteBytes(other.AsSpan(28 + 1, 16), bigEndian: true, out _);
        Assert.False(Check(other));
        // Duração mudada.
        var longer = (byte[])proof.Clone();
        longer[28 + 1 + 16 + 3] ^= 0x7F;
        Assert.False(Check(longer));
        // Assinatura adulterada.
        var bad = (byte[])proof.Clone();
        bad[^1] ^= 1;
        Assert.False(Check(bad));
        // Voto repetido (mesmo votante duas vezes) não soma pontos.
        var voteBytes = 16 + SpaceSigner.SignatureBytes;
        var dup = proof[..^voteBytes].Concat(proof.AsSpan(proof.Length - 2 * voteBytes, voteBytes).ToArray()).ToArray();
        Assert.False(Check(dup));
        // Prova velha demais, ou assinada antes de abrir.
        Assert.False(Check(proof, T0.ToUnixTimeMilliseconds() + (long)AdminPolls.SignWindow.TotalMilliseconds + 1));
        Assert.False(Check(proof, T0.ToUnixTimeMilliseconds() - 1));
        // Outro autor (não foi quem abriu).
        Assert.False(Check(proof, author: _members[2]));
        // Votos a menos do que bastam.
        var thin = Open(AdminAction.MuteVoice);
        Cast(thin, _owner, true);                                 // 3 de 7: não passa
        Assert.Null(AdminPolls.BuildProof(thin));
        // Etiqueta de outro servidor.
        Assert.False(AdminPolls.VerifyProof(Enumerable.Repeat((byte)9, RoomKeys.TagBytes).ToArray(), proof, poll.Initiator, T0.ToUnixTimeMilliseconds() + 5000, State, _ => true, out _));
    }

    [Fact]
    public void AProofFailsWhenTheElectorateDoesNotMatch()
    {
        var poll = Open(AdminAction.MuteVoice, eligible: 3);      // diz 3 eleitores, mas o servidor tem 6
        Cast(poll, _owner, true);
        var proof = AdminPolls.BuildProof(poll)!;
        Assert.NotNull(proof);
        var signer = Signer(poll.Initiator);
        Assert.False(AdminPolls.VerifyProof(Tag, proof, poll.Initiator, T0.ToUnixTimeMilliseconds() + 1000, State, k => k.AsSpan().SequenceEqual(signer.PublicKey), out _));
    }

    [Fact]
    public void RulesAboutWhoCanBeTheTarget()
    {
        var me = _members[0];
        Assert.Null(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.MuteVoice, _members[1], 300)));
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.MuteVoice, _owner, 300)));          // dono
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.Kick, me, 300)));                    // a si mesmo
        Assert.Null(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.MuteVoice, Guid.NewGuid(), 300)));      // quem ainda não tem chave pode ser alvo (só não vota)
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.TransferOwner, Guid.NewGuid(), 0))); // mas só recebe o servidor quem tem chave
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.MuteVoice, _members[1], 10)));       // curto
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.Kick, _members[1], 90000)));         // longo
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.TransferOwner, _owner, 0)));        // já é dono
        Assert.NotNull(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.TransferOwner, _members[1], 300))); // sem duração
        Assert.Null(AdminPolls.CanStart(State, me, new AdminActionSpec(AdminAction.TransferOwner, _members[1], 0)));
        Assert.NotNull(AdminPolls.CanStart(State, Guid.NewGuid(), new AdminActionSpec(AdminAction.MuteVoice, _members[1], 300))); // desconhecido
    }

    [Fact]
    public void ABookKeepsOnlyValidSignedPollsWithCooldownAndLimits()
    {
        var book = new AdminPollBook();
        var me = _members[0];
        var spec = new AdminActionSpec(AdminAction.MuteVoice, _members[1], 300);
        var eligible = AdminPolls.EligibleVoterCount(State, spec);
        var started = T0.ToUnixTimeMilliseconds();
        AdminVote Sign(Guid id, AdminActionSpec s, Guid who, bool yes = true) => new(yes, Signer(who).Sign(AdminPolls.VoteData(Tag, id, s, started, who, yes)));

        var id = Guid.NewGuid();
        Assert.Null(book.Start(State, Tag, me, id, spec, started, eligible, new AdminVote(true, new byte[64]), T0, out var forged));
        Assert.Equal("O voto de quem abriu não confere.", forged);
        var poll = book.Start(State, Tag, me, id, spec, started, eligible, Sign(id, spec, me), T0, out var problem);
        Assert.NotNull(poll);
        Assert.Null(problem);

        var banId = Guid.NewGuid();
        var ban = spec with { Action = AdminAction.BanChat };
        Assert.Null(book.Start(State, Tag, me, banId, ban, started, eligible, Sign(banId, ban, me), T0.AddSeconds(5), out var cooldown));
        Assert.StartsWith("Espere", cooldown);
        var twin = Guid.NewGuid();
        Assert.Null(book.Start(State, Tag, _members[2], twin, spec, started, eligible, Sign(twin, spec, _members[2]), T0.AddSeconds(5), out var same));
        Assert.Contains("igual", same);

        // Votos: assinatura trocada, repetido e quem não pode votar (o alvo).
        Assert.False(book.Vote(State, Tag, id, _members[3], started, new AdminVote(true, new byte[64]), T0.AddSeconds(2)));
        Assert.False(book.Vote(State, Tag, id, _members[1], started, Sign(id, spec, _members[1]), T0.AddSeconds(2)));
        Assert.True(book.Vote(State, Tag, id, _members[3], started, Sign(id, spec, _members[3]), T0.AddSeconds(2)));
        Assert.False(book.Vote(State, Tag, id, _members[3], started, Sign(id, spec, _members[3]), T0.AddSeconds(3)));
        Assert.False(book.Vote(State, Tag, id, _members[4], started, Sign(id, spec, _members[4]), T0.AddSeconds(61)));
        Assert.Equal(2, poll!.Voters);
    }
}

/// <summary>(1.8.3) A ação aprovada vira registro assinado do servidor e vale em qualquer PC.</summary>
public sealed class AdminPollGovernanceTests : IDisposable
{
    private static readonly byte[] Tag = Enumerable.Range(1, RoomKeys.TagBytes).Select(i => (byte)i).ToArray();
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<Guid, SpaceSigner> _signers = [];
    private readonly Guid _owner = Guid.NewGuid();
    private readonly List<Guid> _members = [];
    private readonly SpaceGovernance _origin;

    public AdminPollGovernanceTests()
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

    /// <summary>Um PC de outra pessoa que só recebe o que o servidor mandou (certidão e registros).</summary>
    private SpaceGovernance Other()
    {
        var other = Create();
        Assert.True(other.MergeCharters(_origin.Charters));
        other.Merge(_origin.Entries, T0.AddSeconds(30));
        return other;
    }

    private AdminPoll Passed(AdminAction action, int seconds = 600)
    {
        var who = _members[0];
        var spec = new AdminActionSpec(action, _members[1], AdminPolls.NeedsDuration(action) ? seconds : 0);
        var id = Guid.NewGuid();
        var started = T0.ToUnixTimeMilliseconds();
        var poll = new AdminPoll(id, spec, who, started, AdminPolls.EligibleVoterCount(_origin.State, spec), T0) { Owner = _owner };
        foreach (var voter in new[] { who, _owner, _members[2] })
            poll.Add(voter, AdminPolls.SignVote(Signer(voter), Tag, poll, voter, true));
        Assert.True(poll.Passed);
        return poll;
    }

    [Theory]
    [InlineData(AdminAction.MuteVoice)]
    [InlineData(AdminAction.MuteChat)]
    [InlineData(AdminAction.BanChat)]
    [InlineData(AdminAction.VoiceTimeout)]
    [InlineData(AdminAction.Deafen)]
    [InlineData(AdminAction.SlowChat)]
    public void ADecreeFromAPassedPollAppliesOnEveryPc(AdminAction action)
    {
        var poll = Passed(action);
        var entry = _origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(20), out var problem);
        Assert.NotNull(entry);
        Assert.Null(problem);
        var other = Other();
        var when = T0.AddSeconds(30);
        Assert.True(other.State.IsUnder(_members[1], action, when));
        Assert.True(_origin.State.IsUnder(_members[1], action, when));
        Assert.False(other.State.IsUnder(_members[1], action, T0.AddSeconds(20 + 601)), "acaba no prazo");
        Assert.False(other.State.IsUnder(_members[2], action, when), "só vale para o alvo");
        Assert.False(other.State.IsUnder(_owner, action, when));
        Assert.Equal(action is AdminAction.MuteVoice or AdminAction.VoiceTimeout, other.State.IsVoiceMuted(_members[1], when));
        Assert.Equal(action is AdminAction.MuteChat or AdminAction.BanChat, other.State.IsChatMuted(_members[1], when));
        Assert.Equal(action == AdminAction.BanChat, other.State.IsChatBanned(_members[1], when));
        Assert.Equal(action == AdminAction.VoiceTimeout, other.State.IsVoiceBanned(_members[1], when));
        Assert.Equal(action == AdminAction.Deafen, other.State.IsDeafened(_members[1], when));
        Assert.Equal(action == AdminAction.SlowChat, other.State.IsChatSlowed(_members[1], when));
        // Modo lento e ensurdecer não tiram o chat nem o microfone.
        if (action is AdminAction.Deafen or AdminAction.SlowChat)
        {
            Assert.False(other.State.IsChatMuted(_members[1], when));
            Assert.False(other.State.IsVoiceMuted(_members[1], when));
        }
    }

    [Fact]
    public void EveryActionHasAScreenNameAndIsOfferedOnce()
    {
        foreach (var action in Enum.GetValues<AdminAction>())
        {
            Assert.DoesNotContain(action.ToString(), AdminPolls.Title(action));
            var offered = AdminPolls.All.Concat(AdminPolls.ServerWide).Concat(AdminPolls.PerMessage).ToList();
            Assert.Contains(action, offered);
            Assert.Single(offered, action);
        }
    }

    [Fact]
    public void ADecreeSurvivesSavingAndReloading()
    {
        var poll = Passed(AdminAction.MuteVoice);
        Assert.NotNull(_origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(20), out _));
        var reloaded = new SpaceGovernance(Tag, _origin.Export()) { PollProofValidator = KickPolls.CreateValidator(Tag) };
        Assert.True(reloaded.State.IsVoiceMuted(_members[1], T0.AddSeconds(30)));
    }

    [Fact]
    public void AKickFromAPollBecomesAnExpulsionWithProofThatOthersAccept()
    {
        var poll = Passed(AdminAction.Kick, 900);
        var entry = _origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(20), out var problem);
        Assert.NotNull(entry);
        Assert.Null(problem);
        var other = Other();
        Assert.True(other.State.IsExcluded(_members[1], T0.AddSeconds(60)));
        Assert.False(other.State.IsExcluded(_members[1], T0.AddSeconds(20 + 901)));
        Assert.False(other.State.IsExcluded(_members[2], T0.AddSeconds(60)));
    }

    [Fact]
    public void ForgedDecreesAreIgnored()
    {
        var poll = Passed(AdminAction.MuteVoice);
        var good = _origin.ApplyPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(20), out _)!;
        var stranger = Create();
        Assert.True(stranger.MergeCharters(_origin.Charters));
        stranger.Merge(_origin.Entries.Where(e => e.Kind != GovernanceKind.Decree), T0.AddSeconds(30));
        var proof = GovernancePayload.ReadDecree(good.Payload)!.Proof;

        // O mesmo castigo contra outra pessoa com a prova da primeira.
        var other = _members[3];
        var wrongTarget = GovernanceEntry.Create(Tag, Signer(poll.Initiator), GovernanceKind.Decree, DecreeKey.Of(other, AdminAction.MuteVoice), good.Version + 1, poll.Initiator,
            GovernancePayload.Decree(new SpaceDecree(AdminAction.MuteVoice, good.Version + 1 + 600_000, proof)));
        Assert.Equal(0, stranger.Merge([wrongTarget], T0.AddSeconds(40)));
        // Duração maior do que os votos autorizaram.
        var longer = GovernanceEntry.Create(Tag, Signer(poll.Initiator), GovernanceKind.Decree, good.Key, good.Version + 1, poll.Initiator,
            GovernancePayload.Decree(new SpaceDecree(AdminAction.MuteVoice, good.Version + 1 + 7_200_000, proof)));
        Assert.Equal(0, stranger.Merge([longer], T0.AddSeconds(40)));
        // Ação trocada.
        var swapped = GovernanceEntry.Create(Tag, Signer(poll.Initiator), GovernanceKind.Decree, DecreeKey.Of(_members[1], AdminAction.BanChat), good.Version + 1, poll.Initiator,
            GovernancePayload.Decree(new SpaceDecree(AdminAction.BanChat, good.Version + 1 + 600_000, proof)));
        Assert.Equal(0, stranger.Merge([swapped], T0.AddSeconds(40)));
        // Sem prova: nem o dono assina castigo por fora da enquete.
        var noProof = GovernanceEntry.Create(Tag, Signer(_owner), GovernanceKind.Decree, good.Key, good.Version + 1, _owner,
            GovernancePayload.Decree(new SpaceDecree(AdminAction.MuteVoice, good.Version + 1 + 600_000, [])));
        Assert.Equal(0, stranger.Merge([noProof], T0.AddSeconds(40)));
        Assert.False(stranger.State.IsVoiceMuted(_members[1], T0.AddSeconds(50)));
        // E o verdadeiro entra.
        Assert.Equal(1, stranger.Merge([good], T0.AddSeconds(50)));
        Assert.True(stranger.State.IsVoiceMuted(_members[1], T0.AddSeconds(60)));
    }

    [Fact]
    public void OnlyTheInitiatorSignsAndOnlyAPassedPollIsApplied()
    {
        var poll = Passed(AdminAction.MuteVoice);
        Assert.Null(_origin.ApplyPoll(Signer(_members[2]), _members[2], poll, T0.AddSeconds(20), out var notYours));
        Assert.NotNull(notYours);
        var thin = new AdminPoll(Guid.NewGuid(), new AdminActionSpec(AdminAction.MuteVoice, _members[1], 300), _members[0], T0.ToUnixTimeMilliseconds(), 6, T0) { Owner = _owner };
        thin.Add(_members[0], AdminPolls.SignVote(Signer(_members[0]), Tag, thin, _members[0], true));
        Assert.Null(_origin.ApplyPoll(Signer(_members[0]), _members[0], thin, T0.AddSeconds(20), out var notPassed));
        Assert.NotNull(notPassed);
    }

    // ───────────────────────── Troca de dono por enquete ─────────────────────────

    private AdminPoll PassedTransfer()
    {
        var who = _members[0];
        var spec = new AdminActionSpec(AdminAction.TransferOwner, _members[1], 0);
        var poll = new AdminPoll(Guid.NewGuid(), spec, who, T0.ToUnixTimeMilliseconds(), AdminPolls.EligibleVoterCount(_origin.State, spec), T0) { Owner = _owner };
        // O dono vota contra (2 pontos) e os seis membros a favor (6 pontos de 8): a maioria vence o dono.
        poll.Add(_owner, AdminPolls.SignVote(Signer(_owner), Tag, poll, _owner, false));
        foreach (var voter in _members) poll.Add(voter, AdminPolls.SignVote(Signer(voter), Tag, poll, voter, true));
        Assert.True(poll.Passed);
        return poll;
    }

    [Fact]
    public void AMajorityCanPassTheServerToSomeoneEvenIfTheOwnerVotedNo()
    {
        var poll = PassedTransfer();
        var charter = _origin.TransferByPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(30), out var problem);
        Assert.NotNull(charter);
        Assert.Null(problem);
        Assert.Equal(_members[1], _origin.State.Owner);
        Assert.Equal(1, charter!.Epoch);
        Assert.NotEmpty(charter.Proof);

        // Outro PC recebe só a corrente de sempre (geração 0) e depois o pacote da troca.
        var other = Create();
        Assert.True(other.MergeCharters(_origin.Charters.Take(1).ToList()));
        other.Merge(_origin.Entries, T0.AddSeconds(40));
        Assert.Equal(_owner, other.State.Owner);
        var packets = RoomPacket.GovernanceCharterSteps(_owner, _origin.Charters);
        Assert.Single(packets);
        Assert.True(RoomPacket.TryReadGovernance(packets[0].AsSpan(RoomPacket.HeaderSize), out var read, out _));
        Assert.True(other.MergeCharterStep(read[0]));
        Assert.Equal(_members[1], other.State.Owner);

        // Guardar e abrir de novo mantém.
        var reloaded = new SpaceGovernance(Tag, _origin.Export()) { PollProofValidator = KickPolls.CreateValidator(Tag) };
        Assert.Equal(_members[1], reloaded.State.Owner);
        Assert.Equal(2, reloaded.Charters.Count);
    }

    [Fact]
    public void ForgedPollTransfersAreRefused()
    {
        var poll = PassedTransfer();
        var real = SpaceCharter.TransferByProof(Tag, _origin.Charter!, Signer(poll.Initiator), _members[1], Signer(_members[1]).PublicKey, AdminPolls.BuildProof(poll)!, T0.AddSeconds(30), poll.Started);
        var other = Create();
        other.MergeCharters(_origin.Charters.Take(1).ToList());
        other.Merge(_origin.Entries, T0.AddSeconds(40));

        // Outro dono com a prova da enquete de outra pessoa.
        var wrongOwner = SpaceCharter.TransferByProof(Tag, _origin.Charter!, Signer(poll.Initiator), _members[2], Signer(_members[2]).PublicKey, real.Proof, T0.AddSeconds(30), poll.Started);
        Assert.False(other.MergeCharterStep(wrongOwner));
        // Prova adulterada.
        var bad = (byte[])real.Proof.Clone();
        bad[^3] ^= 1;
        Assert.False(other.MergeCharterStep(new SpaceCharter(real.Owner, real.OwnerKey, real.Created, real.Epoch, real.Signature, bad)));
        // Assinatura de quem não abriu a enquete.
        var impostor = SpaceCharter.TransferByProof(Tag, _origin.Charter!, Signer(_members[3]), _members[1], Signer(_members[1]).PublicKey, real.Proof, T0.AddSeconds(30), poll.Started);
        Assert.False(other.MergeCharterStep(impostor));
        // Chave de dono que não é a registrada para essa pessoa.
        var wrongKey = SpaceCharter.TransferByProof(Tag, _origin.Charter!, Signer(poll.Initiator), _members[1], Signer(_members[4]).PublicKey, real.Proof, T0.AddSeconds(30), poll.Started);
        Assert.False(other.MergeCharterStep(wrongKey));
        // Sem prova e sem assinatura do dono.
        var fake = new SpaceCharter(_members[1], Signer(_members[1]).PublicKey, real.Created, 1, new byte[64]);
        Assert.False(other.MergeCharterStep(fake));
        Assert.Equal(_owner, other.State.Owner);
        // A verdadeira entra.
        Assert.True(other.MergeCharterStep(real));
        Assert.Equal(_members[1], other.State.Owner);
    }

    [Fact]
    public void ANormalTransferStillWorksBeforeAndAfterAPollTransfer()
    {
        var other = Create();
        Assert.NotNull(_origin.Transfer(Signer(_owner), _owner, _members[5], Signer(_members[5]).PublicKey, T0.AddSeconds(10), out var problem));
        Assert.Null(problem);
        Assert.Equal(_members[5], _origin.State.Owner);
        Assert.True(other.MergeCharters(_origin.Charters));
        Assert.Equal(_members[5], other.State.Owner);
        // O novo dono registra de novo as chaves (o que o dono anterior assinou deixa de valer, como sempre).
        foreach (var id in _members.Where(m => m != _members[5]).Append(_owner))
            Assert.NotNull(_origin.SetMemberRoles(Signer(_members[5]), _members[5], id, Signer(id).PublicKey, [], T0.AddSeconds(20), out _));

        // Depois de uma troca por enquete, o novo dono ainda pode passar o servidor adiante com a própria assinatura.
        var poll = PassedTransferFor(_origin, _members[5]);
        Assert.NotNull(_origin.TransferByPoll(Signer(poll.Initiator), poll.Initiator, poll, T0.AddSeconds(60), out var pollProblem));
        Assert.Null(pollProblem);
        var newOwner = _origin.State.Owner!.Value;
        Assert.NotNull(_origin.Transfer(Signer(newOwner), newOwner, _members[3], Signer(_members[3]).PublicKey, T0.AddSeconds(90), out var again));
        Assert.Null(again);
        Assert.Equal(_members[3], _origin.State.Owner);
        Assert.Equal(4, _origin.Charters.Count);

        var reloaded = new SpaceGovernance(Tag, _origin.Export());
        Assert.Equal(_members[3], reloaded.State.Owner);
    }

    /// <summary>Uma enquete de troca de dono num servidor cujo dono (agora) é <paramref name="currentOwner"/>.</summary>
    private AdminPoll PassedTransferFor(SpaceGovernance governance, Guid currentOwner)
    {
        var state = governance.State;
        var voters = _members.Concat([_owner]).Where(m => m != currentOwner && state.KeyOf(m) is not null).ToList();
        var target = voters.First(v => v != _members[3] && v != _members[0]);
        var spec = new AdminActionSpec(AdminAction.TransferOwner, target, 0);
        var poll = new AdminPoll(Guid.NewGuid(), spec, voters[0], T0.AddSeconds(50).ToUnixTimeMilliseconds(), AdminPolls.EligibleVoterCount(state, spec), T0.AddSeconds(50)) { Owner = currentOwner };
        poll.Add(voters[0], AdminPolls.SignVote(Signer(voters[0]), Tag, poll, voters[0], true));
        foreach (var voter in voters.Skip(1).Append(currentOwner).Where(v => state.KeyOf(v) is not null))
            poll.Add(voter, AdminPolls.SignVote(Signer(voter), Tag, poll, voter, true));
        Assert.True(poll.Passed);
        return poll;
    }
}
