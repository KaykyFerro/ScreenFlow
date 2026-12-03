using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.6.0) O chat além das mensagens: responder, o aviso de "digitando", excluir e cancelar o envio, links que só abrem no
/// navegador (http/https), o convite que vira botão e a enquete para expulsar.
/// </summary>
public sealed class ChatFeaturesTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Tag = RoomKeys.Tag(Secret);
    private static readonly Guid Ana = Guid.Parse("0d6f3a52-8b1e-4c9a-a7f2-5e3b9c1d2f42");
    private static readonly Guid Beto = Guid.Parse("7b1c0f4a-2d3e-4f50-9a61-b72c83d94e05");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"screenflow-chat16-{Guid.NewGuid():N}");

    public ChatFeaturesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class Person : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public SpaceSigner Signer { get; } = SpaceSigner.Create();
        public void Dispose() => Signer.Dispose();
    }

    // ───────────────────────── Responder ─────────────────────────

    [Fact]
    public void ReplyTravelsWithTheMessageAndSurvivesTheWire()
    {
        var original = new RoomChatMessage(Ana, "Ana Lu", 42, Now, "Quem vai jogar hoje à noite?");
        var reply = ChatReplies.For(original);
        var message = new RoomChatMessage(Beto, "Beto", 99, Now, "Eu vou!", Reply: reply);

        var packet = RoomPacket.Chat(Beto, message);
        Assert.True(RoomPacket.TryReadHeader(packet, out _, out _));
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(packet), out var read));
        Assert.Equal("Eu vou!", read.Text);
        Assert.NotNull(read.Reply);
        Assert.Equal(Ana, read.Reply!.AuthorId);
        Assert.Equal(42UL, read.Reply.MessageId);
        Assert.Equal("Ana Lu", read.Reply.AuthorName);
        Assert.Equal("Quem vai jogar hoje à noite?", read.Reply.Snippet);
    }

    [Fact]
    public void ReplyCoexistsWithAFileAndKeepsThePacketInsideTheLimit()
    {
        var long80 = new string('x', 500);
        var original = new RoomChatMessage(Ana, new string('A', 60), 7, Now, long80);
        var reply = ChatReplies.For(original);
        Assert.True(reply.Snippet.Length <= ChatReply.MaxSnippetLength);
        var message = new RoomChatMessage(Beto, "Beto", 8, Now, new string('y', 500), Reply: reply);
        var packet = RoomPacket.Chat(Beto, message);
        Assert.True(packet.Length <= RoomPacket.MaximumSize);
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(packet), out var read));
        Assert.NotNull(read.Reply);
    }

    [Fact]
    public void ReplyToAnAttachmentUsesWhatItIs()
    {
        var voice = new ChatVoice(new string('a', 64), 1000, 3000, new byte[32]);
        var note = new RoomChatMessage(Ana, "Ana", 1, Now, voice.Placeholder, Voice: voice);
        Assert.Equal("🎤 Mensagem de voz", ChatReplies.For(note).Snippet);
        var picture = new RoomChatMessage(Ana, "Ana", 2, Now, RoomPacket.ImagePlaceholder, Image: new ChatImage(new string('b', 64), 10, 10, 10));
        Assert.Equal("📷 Imagem", ChatReplies.For(picture).Snippet);
    }

    [Fact]
    public void InvalidRepliesAreNotSentAndGarbageIsRejected()
    {
        var empty = new ChatReply(Guid.Empty, 0, string.Empty, "oi");
        var packet = RoomPacket.Chat(Beto, new RoomChatMessage(Beto, "Beto", 3, Now, "oi", Reply: empty));
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(packet), out var read));
        Assert.Null(read.Reply);
        Assert.False(ChatReplies.TryDecode(new byte[10], out _));
        Assert.False(ChatReplies.TryDecode(new byte[40], out _)); // autor vazio
        var random = new Random(7);
        for (var i = 0; i < 500; i++)
        {
            var bytes = new byte[random.Next(0, 90)];
            random.NextBytes(bytes);
            ChatReplies.TryDecode(bytes, out _); // nunca pode lançar exceção
        }
    }

    [Fact]
    public void OldMessagesWithoutRepliesStillRead()
    {
        var packet = RoomPacket.Chat(Beto, new RoomChatMessage(Beto, "Beto", 3, Now, "oi"));
        Assert.True(RoomPacket.TryReadChat(RoomPacket.Body(packet), out var read));
        Assert.Null(read.Reply);
    }

    // ───────────────────────── Pacote de controle ─────────────────────────

    [Fact]
    public void ControlPacketsRoundTrip()
    {
        var poll = Guid.NewGuid();
        using var signer = SpaceSigner.Create();
        var vote = new PollVoteNotice(poll, Beto, 123456789, true, signer.PublicKey, new byte[SpaceSigner.SignatureBytes]);
        var delete = new DeleteNotice(Ana, 77, signer.Sign(ChatControlSigning.DeleteStatement(Ana, Ana, 77)));
        var start = new PollStartNotice(poll, Beto, 123456789, 5, signer.Sign(KickPolls.StartData(Tag, poll, Beto, 123456789, 5, Ana)));
        Assert.True(SpaceSigner.Verify(signer.PublicKey, ChatControlSigning.DeleteStatement(Ana, Ana, 77), delete.Signature));
        Assert.True(SpaceSigner.Verify(signer.PublicKey, KickPolls.StartData(Tag, poll, Beto, 123456789, 5, Ana), start.Signature));
        ChatControlMessage[] messages =
        [
            new TypingNotice(ChatActivity.Typing, null),
            new TypingNotice(ChatActivity.Recording, "prints-e-clipes"),
            new TypingNotice(ChatActivity.None, null),
            delete,
            start,
            vote,
        ];
        foreach (var message in messages)
        {
            var packet = RoomPacket.ChatControl(Ana, message);
            Assert.True(RoomPacket.TryReadHeader(packet, out var type, out var sender));
            Assert.Equal(RoomPacketType.ChatControl, type);
            Assert.Equal(Ana, sender);
            Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(packet), out var read));
            Assert.Equal(message.GetType(), read.GetType());
            switch (message)
            {
                case DeleteNotice expectedDelete:
                    var actualDelete = Assert.IsType<DeleteNotice>(read);
                    Assert.Equal(expectedDelete.Author, actualDelete.Author);
                    Assert.Equal(expectedDelete.MessageId, actualDelete.MessageId);
                    Assert.Equal(expectedDelete.Signature, actualDelete.Signature);
                    break;
                case PollStartNotice expectedStart:
                    var actualStart = Assert.IsType<PollStartNotice>(read);
                    Assert.Equal(expectedStart.PollId, actualStart.PollId);
                    Assert.Equal(expectedStart.Target, actualStart.Target);
                    Assert.Equal(expectedStart.Started, actualStart.Started);
                    Assert.Equal(expectedStart.Eligible, actualStart.Eligible);
                    Assert.Equal(expectedStart.Signature, actualStart.Signature);
                    break;
                case TypingNotice:
                    Assert.Equal(message, read);
                    break;
            }
        }
    }

    [Fact]
    public void MalformedControlPacketsAreRejectedWithoutThrowing()
    {
        var random = new Random(11);
        for (var i = 0; i < 2000; i++)
        {
            var bytes = new byte[random.Next(0, 160)];
            random.NextBytes(bytes);
            if (bytes.Length > 0) bytes[0] = (byte)random.Next(0, 6);
            RoomPacket.TryReadChatControl(bytes, out _);
        }
        Assert.False(RoomPacket.TryReadChatControl([], out _));
        Assert.False(RoomPacket.TryReadChatControl([2, 1, 2, 3], out _));  // exclusão curta
        Assert.False(RoomPacket.TryReadChatControl([1, 9, 0], out _));     // atividade que não existe
        Assert.False(RoomPacket.TryReadChatControl([99, 0, 0], out _));    // tipo que não existe
        var vote = RoomPacket.ChatControl(Ana, new PollVoteNotice(Guid.NewGuid(), Beto, 1, true, SpaceSigner.Create().PublicKey, new byte[64]));
        var body = RoomPacket.Body(vote).ToArray();
        body[16 + 16 + 8 + 1] = 0x05; // chave que não é um ponto P-256 não comprimido
        Assert.False(RoomPacket.TryReadChatControl(body, out _));
    }

    // ───────────────────────── Digitando ─────────────────────────

    [Fact]
    public void TypingTextNamesWhoIsTypingOrRecording()
    {
        var tracker = new TypingTracker();
        Assert.Equal(string.Empty, TypingTracker.Describe(tracker.Active(null, Now)));
        tracker.Update(Ana, "Ana", ChatActivity.Typing, null, Now);
        Assert.Equal("Ana está digitando…", TypingTracker.Describe(tracker.Active(null, Now)));
        tracker.Update(Beto, "Beto", ChatActivity.Typing, null, Now);
        Assert.Equal("Ana e Beto estão digitando…", TypingTracker.Describe(tracker.Active(null, Now)));
        tracker.Update(Beto, "Beto", ChatActivity.Recording, null, Now);
        Assert.Equal("Ana está digitando… · Beto está gravando áudio…", TypingTracker.Describe(tracker.Active(null, Now)));
        for (var i = 0; i < 5; i++) tracker.Update(Guid.NewGuid(), $"Pessoa {i}", ChatActivity.Typing, null, Now);
        Assert.Equal("Várias pessoas estão digitando… · Beto está gravando áudio…", TypingTracker.Describe(tracker.Active(null, Now)));
    }

    [Fact]
    public void TypingIsPerChannelExpiresAndNeverShowsYou()
    {
        var tracker = new TypingTracker();
        tracker.Update(Ana, "Ana", ChatActivity.Typing, "prints-e-clipes", Now);
        Assert.Empty(tracker.Active(null, Now));
        Assert.Single(tracker.Active("Prints-E-Clipes", Now));
        Assert.Empty(tracker.Active("prints-e-clipes", Now, except: Ana));
        // Sem novo aviso, some sozinho.
        Assert.Empty(tracker.Active("prints-e-clipes", Now + TypingTracker.Life + TimeSpan.FromMilliseconds(1)));
        Assert.True(tracker.Expire(Now + TypingTracker.Life + TimeSpan.FromSeconds(1)));
        // Mandou a mensagem: some na hora.
        tracker.Update(Beto, "Beto", ChatActivity.Typing, null, Now);
        Assert.True(tracker.Clear(Beto));
        Assert.Empty(tracker.Active(null, Now));
        // Parou.
        tracker.Update(Beto, "Beto", ChatActivity.Typing, null, Now);
        tracker.Update(Beto, "Beto", ChatActivity.None, null, Now);
        Assert.Empty(tracker.Active(null, Now));
    }

    [Fact]
    public void TypingTrackerIsBoundedAgainstFlooding()
    {
        var tracker = new TypingTracker();
        for (var i = 0; i < TypingTracker.MaxEntries + 100; i++) tracker.Update(Guid.NewGuid(), "x", ChatActivity.Typing, null, Now);
        Assert.True(tracker.Active(null, Now).Count <= TypingTracker.MaxEntries);
    }

    [Fact]
    public void TypingSenderOnlySendsOnChangeAndEveryFewSeconds()
    {
        var sender = new TypingSender();
        Assert.False(sender.ShouldSend(ChatActivity.None, null, Now));
        Assert.True(sender.ShouldSend(ChatActivity.Typing, null, Now));
        Assert.False(sender.ShouldSend(ChatActivity.Typing, null, Now.AddSeconds(1)));
        Assert.True(sender.ShouldSend(ChatActivity.Typing, null, Now.AddSeconds(4)));
        Assert.True(sender.ShouldSend(ChatActivity.Recording, null, Now.AddSeconds(4)));
        Assert.True(sender.ShouldSend(ChatActivity.Typing, "outro-canal", Now.AddSeconds(4.1)));
        Assert.Equal("outro-canal", sender.LastChannel); // o aviso de "parou" vai no canal em que estava
        Assert.True(sender.ShouldSend(ChatActivity.None, null, Now.AddSeconds(5)));
        Assert.False(sender.ShouldSend(ChatActivity.None, null, Now.AddSeconds(6)));
    }

    // ───────────────────────── Links ─────────────────────────

    [Fact]
    public void OnlyHttpAndHttpsBecomeLinks()
    {
        var parts = ChatLinks.Split("veja https://example.com/a?b=1, depois www.exemplo.com.br/x e pronto.");
        Assert.Equal(["veja ", "https://example.com/a?b=1", ", depois ", "www.exemplo.com.br/x", " e pronto."], parts.Select(p => p.Text));
        Assert.Equal([false, true, false, true, false], parts.Select(p => p.IsLink));
        Assert.Equal("https://www.exemplo.com.br/x", parts[3].Url!.AbsoluteUri);
        Assert.Equal("https://example.com/a?b=1", parts[1].Url!.AbsoluteUri);
    }

    [Fact]
    public void InternationalizedLinksExposeTheirRealDomain()
    {
        Assert.True(ChatLinks.TryParse("https://xn--bcher-kva.example/pagina", out var uri));
        Assert.Equal("xn--bcher-kva.example", uri.IdnHost);
        Assert.Equal("bücher.example", new System.Globalization.IdnMapping().GetUnicode(uri.IdnHost));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ms-settings:network")]
    [InlineData("ftp://example.com/x")]
    [InlineData("\\\\servidor\\pasta")]
    [InlineData("https://usuario:senha@example.com/")]
    [InlineData("https://google.com@evil.com/")]
    [InlineData("http://semponto")]
    [InlineData("ssh://example.com")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    public void DangerousOrAmbiguousSchemesNeverBecomeLinks(string text)
    {
        Assert.False(ChatLinks.TryParse(text, out _));
        Assert.DoesNotContain(ChatLinks.Split(text), part => part.IsLink);
        Assert.DoesNotContain(ChatLinks.Split("olha " + text + " aqui"), part => part.IsLink);
    }

    [Fact]
    public void TrailingPunctuationAndParenthesesStayOutOfTheLink()
    {
        Assert.Equal("https://a.com/x", ChatLinks.Split("(veja https://a.com/x).").First(p => p.IsLink).Text);
        Assert.Equal("https://pt.wikipedia.org/wiki/Foo_(bar)", ChatLinks.Split("https://pt.wikipedia.org/wiki/Foo_(bar)").Single().Text);
        Assert.Equal("https://a.com", ChatLinks.Split("\"https://a.com\"!").First(p => p.IsLink).Text);
        Assert.Equal("http://localhost:8080/painel", ChatLinks.Split("abre http://localhost:8080/painel").Last().Text);
        // Um endereço escondido dentro de uma palavra não é link.
        Assert.DoesNotContain(ChatLinks.Split("xhttps://a.com"), part => part.IsLink);
        // Texto de link para javascript dentro de formato de markdown continua sem link clicável de javascript.
        Assert.DoesNotContain(ChatLinks.Split("[clique](javascript:alert(1))"), part => part.IsLink);
    }

    [Fact]
    public void HugeInputsAreHandledQuickly()
    {
        var text = string.Concat(Enumerable.Repeat("https://a.com/", 500)) + new string('x', 100_000);
        var parts = ChatLinks.Split(text);
        Assert.NotEmpty(parts);
        Assert.All(parts.Where(p => p.IsLink), p => Assert.True(p.Url!.AbsoluteUri.Length <= ChatLinks.MaxUrlLength));
    }

    // ───────────────────────── Convite ─────────────────────────

    [Fact]
    public void InviteCodesInMessagesAreFoundAndFakesAreNot()
    {
        var invite = SpaceInvite.Create("Galera do jogo");
        var code = invite.ToCode();
        Assert.True(ChatInvites.TryFind($"entra aí: {code}", out var found, out var parsed));
        Assert.Equal(code, found);
        Assert.Equal("Galera do jogo", parsed.Name);
        Assert.True(ChatInvites.TryFind(code, out _, out _));
        Assert.True(ChatInvites.TryFind($"({code})", out _, out _));

        var owned = new SpaceInvite(invite.Secret, "Com dono", new SpaceOwnerHint(Ana, new byte[8])).ToCode();
        Assert.StartsWith(SpaceInvite.OwnedPrefix, owned);
        Assert.True(ChatInvites.TryFind($"convite {owned}", out _, out var withOwner));
        Assert.Equal(Ana, withOwner.Owner!.Owner);

        Assert.False(ChatInvites.TryFind("SF3-abc", out _, out _));
        Assert.False(ChatInvites.TryFind("SF2-isso não é um convite", out _, out _));
        Assert.False(ChatInvites.TryFind("oi gente", out _, out _));
        Assert.False(ChatInvites.TryFind(null, out _, out _));
        Assert.False(ChatInvites.TryFind(new string('A', 5000), out _, out _));
    }

    // ───────────────────────── Excluir e cancelar o envio ─────────────────────────

    [Fact]
    public void DeletedMessagesLeaveTheHistoryAndDoNotComeBack()
    {
        var history = new ChatHistory();
        var message = new RoomChatMessage(Ana, "Ana", 5, Now, "oops");
        Assert.True(history.Add(message) >= 0);
        Assert.Same(message, history.Remove(Ana, 5));
        Assert.Equal(0, history.Count);
        Assert.True(history.IsDeleted(Ana, 5));
        // Quem repassa o histórico não ressuscita a mensagem.
        Assert.Equal(-1, history.Add(message with { History = true }));
        // Excluir uma que ainda não chegou também vale (o aviso chegou antes da mensagem).
        Assert.Null(history.Remove(Beto, 6));
        Assert.Equal(-1, history.Add(new RoomChatMessage(Beto, "Beto", 6, Now, "tarde")));
        // As outras continuam.
        Assert.True(history.Add(new RoomChatMessage(Ana, "Ana", 7, Now, "outra")) >= 0);
        Assert.Equal(1, history.Count);
    }

    [Fact]
    public void CancellingStopsTheRetries()
    {
        var outbox = new ChatOutbox();
        var message = new RoomChatMessage(Ana, "Ana", 5, Now, "oi");
        outbox.Add(message, [1, 2, 3], [Beto], Now);
        Assert.True(outbox.IsPending(Ana, 5));
        Assert.True(outbox.Cancel(Ana, 5));
        Assert.False(outbox.IsPending(Ana, 5));
        Assert.Empty(outbox.Due(Now.AddSeconds(5)));
        Assert.False(outbox.Cancel(Ana, 5));
    }

    [Fact]
    public void ArchiveForgetsDeletedMessagesButKeepsTheRest()
    {
        using (var archive = new ChatArchive(_root))
        {
            archive.Add(new RoomChatMessage(Ana, "Ana", 1, Now, "fica"));
            archive.Add(new RoomChatMessage(Ana, "Ana", 2, Now.AddMinutes(1), "some"));
            archive.Delete(Ana, 2, Now.AddMinutes(1));
            Assert.True(archive.Flush(TimeSpan.FromSeconds(5)));
        }
        using var again = new ChatArchive(_root);
        var loaded = again.LoadRecent();
        Assert.Equal(["fica"], loaded.Select(m => m.Text));
        // Uma mensagem com o mesmo id não volta para o arquivo.
        again.Add(new RoomChatMessage(Ana, "Ana", 2, Now.AddMinutes(1), "some"));
        Assert.True(again.Flush(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ArchiveKeepsTheReply()
    {
        var reply = new ChatReply(Beto, 9, "Beto", "pergunta");
        using (var archive = new ChatArchive(_root))
        {
            archive.Add(new RoomChatMessage(Ana, "Ana", 1, Now, "resposta", Reply: reply));
            Assert.True(archive.Flush(TimeSpan.FromSeconds(5)));
        }
        using var again = new ChatArchive(_root);
        Assert.Equal(reply, again.LoadRecent().Single().Reply);
    }

    // ───────────────────────── Enquete de expulsão ─────────────────────────

    private static SpaceGovernance Owned(Person owner)
    {
        var governance = new SpaceGovernance(Tag);
        Assert.NotNull(governance.Claim(owner.Signer, owner.Id, Now, out var problem));
        Assert.Null(problem);
        governance.PollProofValidator = KickPolls.CreateValidator(Tag);
        return governance;
    }

    private static void BindMembers(SpaceGovernance governance, Person owner, params Person[] people)
    {
        var time = Now.AddMilliseconds(1);
        foreach (var person in people.DistinctBy(p => p.Id))
        {
            if (governance.State.KeyOf(person.Id) is not null) continue;
            var entry = governance.SetMemberRoles(owner.Signer, owner.Id, person.Id, person.Signer.PublicKey, [], time, out var problem);
            Assert.NotNull(entry);
            Assert.Null(problem);
            Assert.True(governance.State.KeyOf(person.Id) is { } registered && registered.AsSpan().SequenceEqual(person.Signer.PublicKey));
            time = time.AddMilliseconds(1);
        }
    }

    private static KickPoll PassedPoll(SpaceGovernance governance, Person owner, Person initiator, Person target, IReadOnlyList<Person> voters, int eligible, long? started = null)
    {
        BindMembers(governance, owner, [initiator, target, .. voters]);
        var poll = new KickPoll(Guid.NewGuid(), target.Id, initiator.Id, started ?? Now.ToUnixTimeMilliseconds(), eligible, Now);
        foreach (var voter in voters.Prepend(initiator).DistinctBy(v => v.Id))
            Assert.True(poll.Add(voter.Id, KickPolls.SignVote(voter.Signer, governance.Tag.ToArray(), poll, voter.Id, true)));
        return poll;
    }

    [Fact]
    public void PollStartMustBeSignedByARegisteredInitiatorAndCannotChangeTheTargetOrQuorum()
    {
        using var owner = new Person();
        using var initiator = new Person();
        using var target = new Person();
        using var voter = new Person();
        using var outsider = new Person();
        var governance = Owned(owner);
        BindMembers(governance, owner, initiator, target, voter);
        var eligible = KickPolls.EligibleVoterCount(governance.State, target.Id);
        Assert.Equal(3, eligible);
        var id = Guid.NewGuid();
        var started = Now.ToUnixTimeMilliseconds();
        var signature = initiator.Signer.Sign(KickPolls.StartData(Tag, id, target.Id, started, eligible, initiator.Id));
        var valid = new PollStartNotice(id, target.Id, started, eligible, signature);

        Assert.True(KickPolls.VerifyStart(Tag, governance.State, initiator.Id, valid));
        Assert.False(KickPolls.VerifyStart(Tag, governance.State, initiator.Id, valid with { Target = owner.Id }));
        Assert.False(KickPolls.VerifyStart(Tag, governance.State, initiator.Id, valid with { Eligible = eligible - 1 }));
        Assert.False(KickPolls.VerifyStart(Tag, governance.State, outsider.Id, valid));
        Assert.False(KickPolls.VerifyStart(Tag, governance.State, initiator.Id, valid with { Signature = new byte[SpaceSigner.SignatureBytes] }));
    }

    [Fact]
    public void AMajorityPollKicksAndEveryPcAgrees()
    {
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person();
        using var target = new Person();
        var governance = Owned(owner);
        // 4 podem votar (sem o alvo): precisa de 3.
        Assert.Equal(3, KickPolls.Required(4));
        var poll = PassedPoll(governance, owner, a, target, [b, c], eligible: 4);
        Assert.True(poll.Passed);
        var entry = KickPolls.BuildEntry(Tag, a.Signer, poll, Now)!;
        Assert.NotNull(entry);

        // Outro PC, que nunca viu a enquete, recebe as chaves registradas e confere a prova.
        var other = Owned(owner);
        Assert.Equal(governance.Entries.Count, other.Merge(governance.Entries, Now));
        Assert.Equal(1, other.Merge([entry], Now));
        Assert.True(other.State.IsExcluded(target.Id, Now.AddMinutes(1)));
        Assert.False(other.State.IsExcluded(target.Id, Now.AddHours(2)));
        Assert.False(other.State.IsExcluded(a.Id, Now));

        Assert.Equal(1, governance.Merge([entry], Now));
        Assert.True(governance.State.IsExcluded(target.Id, Now.AddMinutes(1)));
    }

    [Fact]
    public void ARejectingOrShortPollDoesNothing()
    {
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person(); // cadastrado, mas offline e sem voto
        using var target = new Person();
        var governance = Owned(owner);
        BindMembers(governance, owner, c);
        var poll = PassedPoll(governance, owner, a, target, [b], eligible: 4); // 2 de 3 necessários
        Assert.False(poll.Passed);
        Assert.Null(KickPolls.BuildEntry(Tag, a.Signer, poll, Now));
        Assert.Equal(2, KickPolls.Required(0));
        Assert.Equal(6, KickPolls.Required(KickPolls.MaxEligibleVoters));
        Assert.Equal(int.MaxValue, KickPolls.Required(KickPolls.MaxEligibleVoters + 1));
        Assert.Equal(int.MaxValue, KickPolls.Required(200));
    }

    [Fact]
    public void ForgedPollProofsAreRejected()
    {
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person();
        using var target = new Person();
        var governance = Owned(owner);
        var poll = PassedPoll(governance, owner, a, target, [b, c], eligible: 4);
        var good = KickPolls.BuildEntry(Tag, a.Signer, poll, Now)!;
        var sanction = GovernancePayload.ReadSanction(good.Payload)!;

        GovernanceEntry Rebuild(Func<byte[], byte[]> change, SpaceSigner? signer = null, Guid? author = null, long? version = null, long? until = null,
            string? key = null)
        {
            var proof = change((byte[])sanction.Proof.Clone());
            var payload = GovernancePayload.Sanction(new SpaceSanction(until ?? sanction.Until, sanction.Reason, proof));
            return GovernanceEntry.Create(Tag, signer ?? a.Signer, GovernanceKind.Sanction, key ?? target.Id.ToString("N"), version ?? good.Version, author ?? a.Id, payload);
        }

        bool Accepted(GovernanceEntry entry)
        {
            var verifier = Owned(owner);
            BindMembers(verifier, owner, a, b, c, target);
            return verifier.Merge([entry], Now) == 1;
        }

        Assert.True(Accepted(Rebuild(p => p)));
        // Um byte da prova mexido: alguma assinatura deixa de bater.
        Assert.False(Accepted(Rebuild(p => { p[60] ^= 1; return p; })));
        Assert.False(Accepted(Rebuild(p => { p[^1] ^= 1; return p; })));
        // "Mais votos" que o necessário dito na prova: o número de pessoas que podem votar não pode ser diminuído sem quebrar nada,
        // mas cortar o voto de alguém (3 → 2 votos, com o contador igual) quebra o tamanho.
        Assert.False(Accepted(Rebuild(p => p[..^144])));
        // Contagem de votos adulterada para esconder um voto repetido: o mesmo voto duas vezes.
        Assert.False(Accepted(Rebuild(p =>
        {
            var copy = new byte[p.Length];
            p.CopyTo(copy, 0);
            // voto 2 = voto 1 (mesmo votante)
            Array.Copy(p, 28, copy, 28 + 144, 144);
            return copy;
        })));
        // Quem assina o registro não é quem abriu (o registro é de outra pessoa que nem votou).
        using var intruder = new Person();
        Assert.False(Accepted(Rebuild(p => p, signer: intruder.Signer, author: intruder.Id)));
        // Assinado com a chave errada por quem abriu.
        Assert.False(Accepted(Rebuild(p => p, signer: b.Signer)));
        // O voto de uma enquete vale só para aquele alvo: a mesma prova contra outra pessoa não passa.
        using var other = new Person();
        Assert.False(Accepted(Rebuild(p => p, key: other.Id.ToString("N"))));
        // Expulsão por mais de uma hora, para sempre ou "desfazer" por prova não valem.
        Assert.False(Accepted(Rebuild(p => p, until: good.Version + (long)TimeSpan.FromHours(5).TotalMilliseconds)));
        Assert.False(Accepted(Rebuild(p => p, until: SpaceSanction.Permanent)));
        Assert.False(Accepted(Rebuild(p => p, until: 0)));
        // Registro mais velho que a enquete, ou assinado muito tempo depois dela.
        Assert.False(Accepted(Rebuild(p => p, version: poll.Started - 1000, until: poll.Started - 1000 + 60_000)));
        var late = poll.Started + (long)TimeSpan.FromMinutes(11).TotalMilliseconds;
        Assert.False(Owned(owner).Merge([Rebuild(p => p, version: late, until: late + 60_000)], Now.AddMinutes(11)) == 1);
        // Prova vazia ou lixo.
        Assert.False(Accepted(Rebuild(p => [])));
        Assert.False(Accepted(Rebuild(p => new byte[p.Length])));
    }

    [Fact]
    public void ThePollCannotKickTheOwnerOrCountTheTarget()
    {
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person();
        var governance = Owned(owner);
        BindMembers(governance, owner, a, b, c);
        Assert.False(KickPolls.CanVote(governance.State, Guid.NewGuid(), owner.Id)); // ID sem chave registrada não pode votar
        Assert.False(KickPolls.CanStart(governance.State, a.Id, owner.Id));
        Assert.False(KickPolls.CanStart(governance.State, a.Id, a.Id));
        Assert.True(KickPolls.CanStart(governance.State, a.Id, b.Id));
        Assert.False(KickPolls.CanVote(governance.State, b.Id, b.Id));
        // Mesmo com votos válidos, o dono nunca sai.
        var poll = PassedPoll(governance, owner, a, owner, [b, c], eligible: 3);
        var entry = KickPolls.BuildEntry(Tag, a.Signer, poll, Now)!;
        var verifier = Owned(owner);
        Assert.Equal(governance.Entries.Count, verifier.Merge(governance.Entries, Now));
        Assert.Equal(0, verifier.Merge([entry], Now));
        // O alvo votando no próprio caso (a favor) não conta.
        using var target = new Person();
        var cheating = new KickPoll(Guid.NewGuid(), target.Id, a.Id, Now.ToUnixTimeMilliseconds(), 4, Now);
        foreach (var voter in new[] { a, target, b })
            cheating.Add(voter.Id, KickPolls.SignVote(voter.Signer, Tag, cheating, voter.Id, true));
        var forged = KickPolls.BuildEntry(Tag, a.Signer, cheating, Now)!;
        Assert.Equal(0, Owned(owner).Merge([forged], Now));
    }

    [Fact]
    public void PollsNeedThePermissionToStartAndToVote()
    {
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person();
        using var target = new Person();
        var governance = Owned(owner);
        BindMembers(governance, owner, a, b, c, target);
        // O dono tira as enquetes do "@todos" e dá o poder só a um cargo.
        var everyone = SpaceRole.Everyone(SpacePermissions.EveryoneDefault & ~SpacePermission.StartKickPoll & ~SpacePermission.VoteKick);
        var saved = governance.SaveRole(owner.Signer, owner.Id, SpaceRole.EveryoneId, new RoleDefinition(everyone.Name, everyone.Color, everyone.Permissions, everyone.Position), Now.AddSeconds(1), out var problem);
        Assert.True(saved is not null, problem);
        Assert.False(KickPolls.CanStart(governance.State, a.Id, target.Id));
        Assert.False(KickPolls.CanVote(governance.State, b.Id, target.Id));
        // Votos sem a permissão invalidam a prova.
        var poll = PassedPoll(governance, owner, a, target, [b, c], eligible: 4);
        var entry = KickPolls.BuildEntry(Tag, a.Signer, poll, Now)!;
        Assert.Equal(0, governance.Merge([entry], Now));
    }

    [Fact]
    public void APollCannotKickSomeoneRankedAboveWhoOpensIt()
    {
        // Segurança: ids cadastrados bastariam para tirar um moderador por enquete; a enquete segue a hierarquia dos cargos.
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person();
        using var moderator = new Person();
        var governance = Owned(owner);
        BindMembers(governance, owner, a, b, c);
        var role = governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("Mod", 0, SpacePermission.Kick, 10), Now.AddSeconds(1), out var problem);
        Assert.True(role is not null, problem);
        Assert.NotNull(governance.SetMemberRoles(owner.Signer, owner.Id, moderator.Id, moderator.Signer.PublicKey, [role!.Key], Now.AddSeconds(2), out problem));
        Assert.False(KickPolls.CanStart(governance.State, a.Id, moderator.Id));
        Assert.True(KickPolls.CanStart(governance.State, a.Id, b.Id));
        Assert.True(KickPolls.CanStart(governance.State, moderator.Id, a.Id));

        var eligible = KickPolls.EligibleVoterCount(governance.State, moderator.Id);
        var poll = new KickPoll(Guid.NewGuid(), moderator.Id, a.Id, Now.ToUnixTimeMilliseconds(), eligible, Now);
        foreach (var voter in new[] { a, b, c, owner })
            Assert.True(poll.Add(voter.Id, KickPolls.SignVote(voter.Signer, Tag, poll, voter.Id, true)));
        if (KickPolls.BuildEntry(Tag, a.Signer, poll, Now.AddSeconds(3)) is { } entry) governance.Merge([entry], Now.AddSeconds(3));
        Assert.False(governance.State.IsExcluded(moderator.Id, Now.AddMinutes(1)));
    }

    [Fact]
    public void ThePollBookChecksSignaturesDuplicatesAndLimits()
    {
        using var owner = new Person();
        using var a = new Person();
        using var b = new Person();
        using var c = new Person();
        using var target = new Person();
        var governance = Owned(owner);
        BindMembers(governance, owner, a, b, c, target);
        var state = governance.State;
        var book = new KickPollBook();
        var changes = 0;
        book.Changed += _ => changes++;
        var id = Guid.NewGuid();
        var started = Now.ToUnixTimeMilliseconds();

        Assert.Null(book.Start(state, a.Id, id, owner.Id, started, 4, Now));      // dono
        Assert.Null(book.Start(state, a.Id, id, target.Id, started, 2, Now));     // poucos votantes
        Assert.Null(book.Start(state, a.Id, id, target.Id, started - 10 * 60_000, 4, Now)); // relógio muito diferente
        var poll = book.Start(state, a.Id, id, target.Id, started, 4, Now)!;
        Assert.NotNull(poll);
        Assert.Null(book.Start(state, b.Id, Guid.NewGuid(), target.Id, started, 4, Now)); // já tem uma contra a pessoa
        Assert.Null(book.Start(state, a.Id, Guid.NewGuid(), b.Id, started, 4, Now.AddSeconds(5))); // a mesma pessoa abrindo outra logo

        var vote = KickPolls.SignVote(a.Signer, Tag, poll, a.Id, true);
        Assert.True(book.Vote(state, Tag, id, a.Id, started, true, vote.Key, vote.Signature, Now));
        Assert.False(book.Vote(state, Tag, id, a.Id, started, true, vote.Key, vote.Signature, Now)); // voto repetido
        // Assinatura de outra enquete, de outro voto ou de outra pessoa.
        var bVote = KickPolls.SignVote(b.Signer, Tag, poll, b.Id, true);
        Assert.False(book.Vote(state, Tag, id, c.Id, started, true, bVote.Key, bVote.Signature, Now));      // voto da outra pessoa, em nome de c
        Assert.False(book.Vote(state, Tag, id, b.Id, started, false, bVote.Key, bVote.Signature, Now));     // o voto era "sim"
        Assert.False(book.Vote(state, Tag, id, b.Id, started + 1, true, bVote.Key, bVote.Signature, Now));  // outra enquete
        Assert.False(book.Vote(state, Tag, id, target.Id, started, true, vote.Key, vote.Signature, Now));   // o alvo não vota
        Assert.False(book.Vote(state, Tag, Guid.NewGuid(), b.Id, started, true, bVote.Key, bVote.Signature, Now)); // enquete que não existe
        Assert.False(book.Vote(state, Tag, id, b.Id, started, true, bVote.Key, bVote.Signature, Now + KickPolls.Window + TimeSpan.FromSeconds(1))); // acabou
        Assert.True(book.Vote(state, Tag, id, b.Id, started, true, bVote.Key, bVote.Signature, Now));
        var cVote = KickPolls.SignVote(c.Signer, Tag, poll, c.Id, true);
        Assert.True(book.Vote(state, Tag, id, c.Id, started, true, cVote.Key, cVote.Signature, Now));
        Assert.True(poll.Passed);
        Assert.NotNull(KickPolls.BuildEntry(Tag, a.Signer, poll, Now));
        book.Resolve(poll);
        Assert.False(poll.IsOpen(Now));
        Assert.True(changes >= 4);
    }

    [Fact]
    public void PollProofFitsInsideTheGovernanceLimit()
    {
        using var owner = new Person();
        using var target = new Person();
        var voters = Enumerable.Range(0, 10).Select(_ => new Person()).ToList();
        try
        {
            var governance = Owned(owner);
            var poll = PassedPoll(governance, owner, voters[0], target, voters, eligible: 11);
            var proof = KickPolls.BuildProof(poll)!;
            Assert.True(proof.Length <= SpaceSanction.MaxProofBytes);
            var entry = KickPolls.BuildEntry(Tag, voters[0].Signer, poll, Now)!;
            Assert.True(entry.Payload.Length <= GovernanceEntry.MaxPayloadBytes);
            var verifier = Owned(owner);
            Assert.Equal(governance.Entries.Count, verifier.Merge(governance.Entries, Now));
            Assert.Equal(1, verifier.Merge([entry], Now));
        }
        finally { foreach (var voter in voters) voter.Dispose(); }
    }
}
