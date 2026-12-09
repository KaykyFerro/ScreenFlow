using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.0) Chamadas de ponta a ponta: sinais cifrados por par entre dois (ou três) DirectChat, e o controlador de chamadas.</summary>
public sealed partial class DirectMessageTests
{
    private sealed class Phone
    {
        public Phone(Person person, TestNetwork network)
        {
            Person = person;
            Signaling = new DirectCallSignaling(person.Chat, peer => network.People.ContainsKey(peer) && !network.Offline.Contains(peer) ? new CallLocation(Space) : null);
            Controller = new CallController(person.Id, Signaling, () => Time);
            Controller.MediaJoinRequested += s => Joins.Add(s.Id);
            Controller.MediaLeaveRequested += s => Leaves.Add(s.Id);
            Controller.Finished += s => Done.Add(s);
            Controller.Incoming += s => Rings.Add(s);
        }

        public Guid? Space;
        /// <summary>O relógio deste telefone (os testes avançam).</summary>
        public DateTimeOffset Time = Now;
        public Person Person { get; }
        public DirectCallSignaling Signaling { get; }
        public CallController Controller { get; }
        public List<Guid> Joins { get; } = [];
        public List<Guid> Leaves { get; } = [];
        public List<CallSession> Done { get; } = [];
        public List<CallSession> Rings { get; } = [];
    }

    private static void BeFriends(Person a, Person b)
    {
        Assert.Null(Ask(a, b));
        b.Chat.AcceptFriend(a.Id, Now);
    }

    private (TestNetwork Network, Phone Ana, Phone Bia) Phones()
    {
        var (network, ana, bia) = Pair();
        BeFriends(ana, bia);
        return (network, new Phone(ana, network), new Phone(bia, network));
    }

    [Fact]
    public void CallRingsAcceptsConnectsAndEnds()
    {
        var (_, ana, bia) = Phones();
        Assert.Equal(CallStartResult.Started, ana.Controller.Dial(bia.Person.Id, Now));
        var call = ana.Controller.Current!;
        Assert.Equal(CallState.Ringing, call.State); // a Bia respondeu "tocando"
        Assert.Equal(CallState.Ringing, bia.Controller.Current!.State);
        Assert.Single(bia.Rings);
        Assert.Equal("Ana", bia.Rings[0].PeerName);
        Assert.Equal(call.Secret, bia.Controller.Current.Secret);
        Assert.Equal(call.Channel, bia.Controller.Current.Channel);

        Assert.True(bia.Controller.Accept(Now));
        Assert.False(bia.Controller.Accept(Now));
        Assert.Equal(CallState.Connecting, ana.Controller.Current!.State);
        Assert.Contains(call.Id, ana.Joins);
        Assert.Contains(call.Id, bia.Joins);

        ana.Controller.MediaJoined(Now);
        bia.Controller.MediaJoined(Now);
        ana.Controller.VoiceMembers(new HashSet<Guid> { bia.Person.Id }, Now.AddSeconds(1));
        bia.Controller.VoiceMembers(new HashSet<Guid> { ana.Person.Id }, Now.AddSeconds(1));
        Assert.Equal(CallState.Connected, ana.Controller.Current!.State);
        Assert.Equal(CallState.Connected, bia.Controller.Current!.State);

        ana.Time = bia.Time = Now.AddSeconds(31);
        Assert.True(ana.Controller.Hangup(Now.AddSeconds(31)));
        Assert.Null(ana.Controller.Current);
        Assert.Null(bia.Controller.Current);
        Assert.Equal(CallResult.Completed, ana.Done.Single().Result);
        Assert.Equal(CallResult.Completed, bia.Done.Single().Result);
        Assert.Equal(TimeSpan.FromSeconds(30), bia.Done[0].Machine.Duration(Now.AddHours(1)));
        Assert.Contains(call.Id, bia.Leaves);
    }

    [Fact]
    public void SignalsAreEphemeralAndNeverTouchTheConversation()
    {
        var (network, ana, bia) = Phones();
        var messages = new List<DirectRecord>();
        bia.Person.Chat.MessageChanged += (_, r) => messages.Add(r);
        var recordsBefore = bia.Person.Store.Load(ana.Person.Id).Count;
        ana.Controller.Dial(bia.Person.Id, Now);
        bia.Controller.Decline(Now);
        Assert.Empty(messages);
        Assert.Equal(0, bia.Person.Store.Find(ana.Person.Id)!.Unread);
        Assert.Equal(recordsBefore, bia.Person.Store.Load(ana.Person.Id).Count);
        Assert.Equal(0, ana.Person.Chat.PendingCount);
        Assert.Equal(0, bia.Person.Chat.PendingCount);
        Assert.Equal(CallResult.Declined, ana.Done.Single().Result);
        Assert.Equal(CallResult.Declined, bia.Done.Single().Result);
        Assert.Null(bia.Person.Store.Find(ana.Person.Id)!.LastPreview);
        Assert.NotEmpty(network.Wire);
    }

    [Fact]
    public void SignalToAnOfflineContactIsNotQueuedForLater()
    {
        var (network, ana, bia) = Phones();
        network.Offline.Add(bia.Person.Id);
        Assert.Equal(CallStartResult.NotReachable, ana.Controller.Dial(bia.Person.Id, Now));
        Assert.Null(ana.Controller.Current);
        Assert.Equal(0, ana.Person.Chat.PendingCount);
        network.Offline.Remove(bia.Person.Id);
        ana.Person.Chat.PeerAppeared(bia.Person.Id, Now);
        ana.Person.Chat.Tick(Now.AddSeconds(30));
        Assert.Empty(bia.Rings);
    }

    [Fact]
    public void SecondInviteDuringACallGetsBusyAutomatically()
    {
        var (network, ana, bia) = Phones();
        var caio = new Person(network, "Caio", Path.Combine(_folder, "caio"));
        network.People[caio.Id] = caio;
        BeFriends(caio, bia.Person);
        var caioPhone = new Phone(caio, network);
        ana.Controller.Dial(bia.Person.Id, Now);
        bia.Controller.Accept(Now);

        Assert.Equal(CallStartResult.Started, caioPhone.Controller.Dial(bia.Person.Id, Now));
        Assert.Empty(bia.Rings.Skip(1));
        Assert.Equal(ana.Controller.Current!.Id, bia.Controller.Current!.Id);
        Assert.Null(caioPhone.Controller.Current);
        Assert.Equal(CallResult.Busy, caioPhone.Done.Single().Result);
        Assert.Equal(CallStartResult.AlreadyInCall, bia.Controller.Dial(caio.Id, Now));
    }

    [Fact]
    public void NotAcceptingCallsAnswersBusyWithoutRinging()
    {
        var (_, ana, bia) = Phones();
        bia.Controller.AcceptIncoming = false;
        ana.Controller.Dial(bia.Person.Id, Now);
        Assert.Empty(bia.Rings);
        Assert.Null(bia.Controller.Current);
        Assert.Equal(CallResult.Busy, ana.Done.Single().Result);
    }

    [Fact]
    public void ServerLocationIdIsTheSameForTheSameKeyTagAndCarriedToTheCallee()
    {
        Assert.Equal(CallLocation.SpaceId("ab12cd34"), CallLocation.SpaceId("ab12cd34"));
        Assert.NotEqual(CallLocation.SpaceId("ab12cd34"), CallLocation.SpaceId("ab12cd35"));
        var (_, ana, bia) = Phones();
        ana.Space = bia.Space = CallLocation.SpaceId("tag-do-servidor");
        ana.Controller.Dial(bia.Person.Id, Now);
        Assert.Equal(ana.Space, bia.Rings.Single().Space);
        Assert.Equal(ana.Space, bia.Controller.Current!.Space);
    }

    [Fact]
    public void CallerCancelingMakesAMissedCall()
    {
        var (_, ana, bia) = Phones();
        ana.Controller.Dial(bia.Person.Id, Now);
        Assert.True(ana.Controller.Hangup(Now.AddSeconds(3)));
        Assert.Equal(CallResult.Canceled, ana.Done.Single().Result);
        Assert.Equal(CallResult.Missed, bia.Done.Single().Result);
        Assert.Null(bia.Controller.Current);
    }

    [Fact]
    public void UnansweredCallTimesOutAndNotifiesTheCaller()
    {
        var (_, ana, bia) = Phones();
        ana.Controller.Dial(bia.Person.Id, Now);
        ana.Controller.Tick(Now.AddSeconds(29));
        Assert.NotNull(ana.Controller.Current);
        ana.Controller.Tick(Now.AddSeconds(30));
        bia.Controller.Tick(Now.AddSeconds(30));
        Assert.Equal(CallResult.NoAnswer, ana.Done.Single().Result);
        Assert.Equal(CallResult.Missed, bia.Done.Single().Result);
    }

    [Fact]
    public void LostPresenceReconnectsThenFailsAndTellsTheOther()
    {
        var (_, ana, bia) = Phones();
        ana.Controller.Dial(bia.Person.Id, Now);
        bia.Controller.Accept(Now);
        ana.Controller.MediaJoined(Now);
        ana.Controller.VoiceMembers(new HashSet<Guid> { bia.Person.Id }, Now);
        Assert.Equal(CallState.Connected, ana.Controller.Current!.State);
        ana.Controller.VoiceMembers(new HashSet<Guid>(), Now.AddSeconds(10));
        Assert.Equal(CallState.Reconnecting, ana.Controller.Current!.State);
        ana.Controller.Tick(Now.AddSeconds(24));
        Assert.NotNull(ana.Controller.Current);
        ana.Controller.Tick(Now.AddSeconds(25));
        Assert.Null(ana.Controller.Current);
        Assert.Equal(CallResult.Failed, ana.Done.Single().Result);
    }

    [Fact]
    public void StrangersAndBlockedContactsCannotRingYou()
    {
        var (network, ana, bia) = Phones();
        var caio = new Person(network, "Caio", Path.Combine(_folder, "caio"));
        network.People[caio.Id] = caio;
        var caioPhone = new Phone(caio, network);
        // O Caio não é contato da Bia: nem ele consegue ligar (não tem contato) nem a Bia recebe.
        Assert.Equal(CallStartResult.NotReachable, caioPhone.Controller.Dial(bia.Person.Id, Now));
        bia.Person.Chat.BlockFriend(ana.Person.Id, Now);
        Assert.Equal(CallStartResult.NotReachable, ana.Controller.Dial(bia.Person.Id, Now));
        Assert.Equal(CallStartResult.NotReachable, bia.Controller.Dial(ana.Person.Id, Now));
        Assert.Empty(bia.Rings);
    }

    [Fact]
    public void SomeoneWithAConversationCanCallEvenWithoutBeingAFriend()
    {
        var (_, ana, bia) = Pair();
        ana.Chat.Open(bia.Id, "Bia", bia.AnnouncedKey);
        ana.Chat.Send(bia.Id, new DirectPayload("oi"), Now);
        var anaPhone = new Phone(ana, ana.Network);
        var biaPhone = new Phone(bia, ana.Network);
        Assert.Equal(CallStartResult.Started, anaPhone.Controller.Dial(bia.Id, Now));
        Assert.Single(biaPhone.Rings);
    }

    [Fact]
    public void ForwardedOrReplayedInviteIsDropped()
    {
        var (network, ana, bia) = Phones();
        var before = network.Wire.Count;
        ana.Controller.Dial(bia.Person.Id, Now);
        var invite = network.Wire[before];
        bia.Controller.Decline(Now);
        // O mesmo pacote de novo (um atacante repetindo): a Bia não toca de novo.
        var sender = network.People[ana.Person.Id];
        Assert.True(RoomPacket.TryReadHeader(invite.Packet, out var type, out _));
        var result = bia.Person.Chat.Receive(type, ana.Person.Id, sender.Name, sender.AnnouncedKey, RoomPacket.Body(invite.Packet), Now, _ => true);
        Assert.Equal(DirectReceive.Ignored, result);
        Assert.Single(bia.Rings);
        Assert.Null(bia.Controller.Current);
    }

    [Fact]
    public void ExpiredSignalIsDropped()
    {
        var (network, ana, bia) = Phones();
        ana.Controller.Dial(bia.Person.Id, Now);
        bia.Controller.Decline(Now);
        var late = new CallSignal(CallAction.Invite, CallSignal.NewCallId(), 1, Now.AddSeconds(-120), null, CallSignal.NewSecret(), Guid.Empty, bia.Person.Id,
            CallSignal.KeyHash(bia.Person.AnnouncedKey));
        Assert.True(ana.Person.Chat.SendCall(bia.Person.Id, late, Now));
        Assert.Single(bia.Rings);
    }

    // ───────────────────────── Sala privada ─────────────────────────

    private (TestNetwork Network, Phone Host, Phone Bia, Phone Caio) Room()
    {
        var (network, ana, bia) = Phones();
        var caio = new Person(network, "Caio", Path.Combine(_folder, "caio"));
        network.People[caio.Id] = caio;
        BeFriends(ana.Person, caio);
        return (network, ana, bia, new Phone(caio, network));
    }

    [Fact]
    public void PrivateRoomInvitesJoinsAndHostEndsForEveryone()
    {
        var (_, host, bia, caio) = Room();
        Assert.Equal(CallStartResult.Started, host.Controller.StartRoom("Jogatina", null, Now));
        var room = host.Controller.Current!;
        Assert.Equal(CallState.Connecting, room.State);
        host.Controller.MediaJoined(Now);
        Assert.Equal(CallState.Connected, room.State);
        Assert.Equal(CallStartResult.Started, host.Controller.Invite(bia.Person.Id, Now));
        Assert.Equal(CallStartResult.AlreadyInvited, host.Controller.Invite(bia.Person.Id, Now));
        Assert.Equal(CallStartResult.Started, host.Controller.Invite(caio.Person.Id, Now));
        Assert.Equal("Jogatina", bia.Rings.Single().Title);
        Assert.Equal(CallKind.Room, bia.Rings[0].Kind);
        Assert.Equal(room.Secret, bia.Controller.Current!.Secret);
        Assert.All(room.Participants, p => Assert.Equal(CallParticipantState.Ringing, p.State));

        Assert.True(bia.Controller.Accept(Now.AddSeconds(2)));
        Assert.Equal(CallParticipantState.Joined, room.Participants.Single(p => p.Id == bia.Person.Id).State);
        Assert.True(caio.Controller.Decline(Now.AddSeconds(3)));
        Assert.Equal(CallParticipantState.Declined, room.Participants.Single(p => p.Id == caio.Person.Id).State);

        Assert.True(host.Controller.Hangup(Now.AddSeconds(10)));
        Assert.Null(bia.Controller.Current);
        Assert.Equal(CallResult.Completed, bia.Done.Single().Result);
        Assert.Equal(CallResult.Declined, caio.Done.Single().Result);
    }

    [Fact]
    public void StrangerWithTheInviteIdCannotJoinAndInviteIsSingleUse()
    {
        var (network, host, bia, caio) = Room();
        host.Controller.StartRoom("Sala", null, Now);
        host.Controller.Invite(bia.Person.Id, Now);
        var room = host.Controller.Current!;
        var invite = room.Participants.Single();
        // O Caio é amigo do criador, mas não foi convidado: um "aceitar" dele com o id do convite da Bia não entra.
        var forged = new CallSignal(CallAction.Accept, room.Id, 1, Now, InviteId: invite.InviteId);
        Assert.True(caio.Person.Chat.SendCall(host.Person.Id, forged, Now));
        Assert.Single(room.Participants);
        Assert.DoesNotContain(room.Participants, p => p.Id == caio.Person.Id);
        Assert.Equal(CallParticipantState.Ringing, invite.State);
        // Depois de aceito, repetir o aceite não faz nada, e uma recusa tardia não desfaz.
        bia.Controller.Accept(Now);
        Assert.Equal(CallParticipantState.Joined, invite.State);
        Assert.True(bia.Person.Chat.SendCall(host.Person.Id, new CallSignal(CallAction.Decline, room.Id, 50, Now, InviteId: invite.InviteId), Now));
        Assert.Equal(CallParticipantState.Joined, invite.State);
        _ = network;
    }

    [Fact]
    public void OnlyTheHostInvitesAndGuestsCannotEndTheRoom()
    {
        var (_, host, bia, caio) = Room();
        host.Controller.StartRoom("Sala", null, Now);
        host.Controller.Invite(bia.Person.Id, Now);
        bia.Controller.Accept(Now);
        Assert.Equal(CallStartResult.NotTheHost, bia.Controller.Invite(caio.Person.Id, Now));
        // Um End vindo de um convidado não derruba a sala do criador.
        Assert.True(bia.Person.Chat.SendCall(host.Person.Id, new CallSignal(CallAction.End, host.Controller.Current!.Id, 9, Now), Now));
        Assert.NotNull(host.Controller.Current);
        // Sair (Leave) tira só ele.
        Assert.True(bia.Controller.Hangup(Now.AddSeconds(5)));
        Assert.Equal(CallParticipantState.Left, host.Controller.Current!.Participants.Single().State);
    }

    [Fact]
    public void RemovingSomeoneRotatesTheSecretAndOnlyTheRemainingGetTheNewOne()
    {
        var (_, host, bia, caio) = Room();
        host.Controller.StartRoom("Sala", null, Now);
        host.Controller.Invite(bia.Person.Id, Now);
        host.Controller.Invite(caio.Person.Id, Now);
        bia.Controller.Accept(Now);
        caio.Controller.Accept(Now);
        var room = host.Controller.Current!;
        var oldSecret = room.Secret;
        var biaSession = bia.Controller.Current!;
        var changed = new List<Guid>();
        bia.Controller.SecretChanged += s => changed.Add(s.Id);
        caio.Controller.SecretChanged += s => changed.Add(s.Id);

        Assert.True(host.Controller.Remove(caio.Person.Id, Now.AddSeconds(5)));
        Assert.NotEqual(oldSecret, room.Secret);
        Assert.Equal(room.Secret, biaSession.Secret);
        Assert.Single(changed);
        Assert.Null(caio.Controller.Current);
        Assert.True(caio.Done.Single().Removed);
        Assert.Equal(CallParticipantState.Removed, room.Participants.Single(p => p.Id == caio.Person.Id).State);
        // Quem foi removido não consegue mais convidar nem aceitar de novo com o convite antigo.
        Assert.False(host.Controller.Remove(caio.Person.Id, Now.AddSeconds(6)));
        Assert.True(caio.Person.Chat.SendCall(host.Person.Id, new CallSignal(CallAction.Accept, room.Id, 70, Now.AddSeconds(7), InviteId: room.Participants.Single(p => p.Id == caio.Person.Id).InviteId), Now.AddSeconds(7)));
        Assert.Equal(CallParticipantState.Removed, room.Participants.Single(p => p.Id == caio.Person.Id).State);

        // Com o novo segredo, só quem ficou decifra; quem saiu (segredo antigo) não.
        var host2 = new CallMediaCipher(room.Secret, room.Id, host.Person.Id);
        var frame = host2.Seal(1, new byte[40], default);
        Assert.True(new CallMediaCipher(biaSession.Secret, room.Id, bia.Person.Id).TryOpen(host.Person.Id, 1, frame, out _, out _));
        Assert.False(new CallMediaCipher(oldSecret, room.Id, caio.Person.Id).TryOpen(host.Person.Id, 1, frame, out _, out _));
    }

    [Fact]
    public void PendingInvitesExpireAndTheInviteeIsCanceled()
    {
        var (_, host, bia, _) = Room();
        host.Controller.StartRoom("Sala", null, Now);
        host.Controller.MediaJoined(Now);
        host.Controller.Invite(bia.Person.Id, Now);
        host.Controller.Tick(Now.AddSeconds(31));
        Assert.Equal(CallParticipantState.NoAnswer, host.Controller.Current!.Participants.Single().State);
        Assert.Null(bia.Controller.Current);
        Assert.Equal(CallResult.Missed, bia.Done.Single().Result);
    }

    [Fact]
    public void RoomHasAParticipantLimit()
    {
        var (network, host, _, _) = Room();
        host.Controller.StartRoom("Sala", null, Now);
        var result = CallStartResult.Started;
        for (var i = 0; i < CallController.MaxRoomPeople + 1 && result == CallStartResult.Started; i++)
        {
            var person = new Person(network, "P" + i, Path.Combine(_folder, "p" + i));
            network.People[person.Id] = person;
            BeFriends(host.Person, person);
            result = host.Controller.Invite(person.Id, Now);
        }
        Assert.Equal(CallStartResult.TooManyParticipants, result);
    }
}
