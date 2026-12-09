using System.Security.Cryptography;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.0) Sinais de chamada: codec, validade, repetição; a cifra do áudio; a máquina de estados.</summary>
public sealed class CallTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 20, 0, 0, TimeSpan.Zero);

    private static CallSignal Invite(Guid? space = null, uint sequence = 1, DateTimeOffset? issued = null) => new(CallAction.Invite, CallSignal.NewCallId(), sequence,
        issued ?? T0, space, CallSignal.NewSecret(), Guid.Empty, Guid.NewGuid(), CallSignal.KeyHash("chave"));

    [Fact]
    public void SignalRoundTripsWithEveryField()
    {
        var space = Guid.NewGuid();
        var signal = new CallSignal(CallAction.InviteRoom, CallSignal.NewCallId(), 7, T0, space, CallSignal.NewSecret(), Guid.NewGuid(), Guid.NewGuid(),
            CallSignal.KeyHash("k"), "Jogatina");
        var bytes = signal.Encode();
        Assert.True(CallSignal.TryDecode(bytes, out var back));
        Assert.Equal(signal.Action, back.Action);
        Assert.Equal(signal.CallId, back.CallId);
        Assert.Equal(7u, back.Sequence);
        Assert.Equal(T0, back.Issued);
        Assert.Equal(space, back.Space);
        Assert.Equal(signal.Secret, back.Secret);
        Assert.Equal(signal.InviteId, back.InviteId);
        Assert.Equal(signal.Audience, back.Audience);
        Assert.Equal(signal.AudienceKey, back.AudienceKey);
        Assert.Equal("Jogatina", back.Title);
    }

    [Fact]
    public void NetworkRoomLocationIsNullAndPlainSignalsAreSmall()
    {
        var invite = Invite();
        Assert.True(CallSignal.TryDecode(invite.Encode(), out var back));
        Assert.Null(back.Space);
        var end = new CallSignal(CallAction.End, invite.CallId, 2, T0);
        Assert.True(CallSignal.TryDecode(end.Encode(), out var endBack));
        Assert.Equal(CallAction.End, endBack.Action);
        Assert.Null(endBack.Secret);
        Assert.True(end.Encode().Length < 40);
    }

    [Fact]
    public void TruncatedUnknownVersionAndExtraBytesAreRejected()
    {
        var bytes = Invite(Guid.NewGuid()).Encode();
        for (var cut = 0; cut < bytes.Length; cut++) Assert.False(CallSignal.TryDecode(bytes.AsSpan(0, cut), out _), $"corte em {cut}");
        var other = (byte[])bytes.Clone();
        other[0] = 2;
        Assert.False(CallSignal.TryDecode(other, out _));
        Assert.False(CallSignal.TryDecode([.. bytes, 0], out _));
        var unknownAction = (byte[])bytes.Clone();
        unknownAction[1] = 99;
        Assert.False(CallSignal.TryDecode(unknownAction, out _));
        var unknownFlag = (byte[])bytes.Clone();
        unknownFlag[30] |= 0x80;
        Assert.False(CallSignal.TryDecode(unknownFlag, out _));
    }

    [Fact]
    public void InviteWithoutSecretOrAudienceIsMalformed()
    {
        var id = CallSignal.NewCallId();
        Assert.False(new CallSignal(CallAction.Invite, id, 1, T0, Audience: Guid.NewGuid(), AudienceKey: CallSignal.KeyHash("k")).IsWellFormed);
        Assert.False(new CallSignal(CallAction.Invite, id, 1, T0, Secret: CallSignal.NewSecret()).IsWellFormed);
        Assert.False(new CallSignal(CallAction.End, id, 1, T0, Secret: CallSignal.NewSecret()).IsWellFormed);
        Assert.False(new CallSignal(CallAction.Invite, id, 1, T0, Secret: new byte[16], Audience: Guid.NewGuid(), AudienceKey: CallSignal.KeyHash("k")).IsWellFormed);
        Assert.Throws<InvalidOperationException>(() => new CallSignal(CallAction.Invite, id, 1, T0).Encode());
    }

    [Fact]
    public void InviteIsOnlyForTheAddressedPersonAndKey()
    {
        var me = Guid.NewGuid();
        var signal = new CallSignal(CallAction.Invite, CallSignal.NewCallId(), 1, T0, null, CallSignal.NewSecret(), Guid.Empty, me, CallSignal.KeyHash("minha-chave"));
        Assert.True(signal.IsFor(me, "minha-chave"));
        Assert.False(signal.IsFor(me, "outra-chave"));
        Assert.False(signal.IsFor(Guid.NewGuid(), "minha-chave"));
    }

    [Fact]
    public void ChannelNameIsDerivedFromTheIdAndFitsTheLimit()
    {
        var id = CallSignal.NewCallId();
        var channel = CallChannels.For(id);
        Assert.StartsWith("call-", channel);
        Assert.Equal(13, channel.Length);
        Assert.True(channel.Length <= RoomChannels.MaxNameLength);
        Assert.True(CallChannels.IsCall(channel));
        Assert.True(CallChannels.IsCall(channel.ToUpperInvariant()));
        Assert.False(CallChannels.IsCall("call-zzzzzzzz"));
        Assert.False(CallChannels.IsCall("Geral"));
        Assert.False(CallChannels.IsCall("call-1234"));
        Assert.False(CallChannels.IsCall(null));
        // O nome passa pela limpeza de canais de voz sem mudar (é o que a presença anuncia e o que a voz compara).
        Assert.Equal(channel, RoomChannels.CleanName(RoomChannelKind.Voice, channel));
        Assert.True(RoomChannels.SameName(channel, channel.ToUpperInvariant()));
        Assert.False(RoomChannels.IsDefaultVoice(channel));
        Assert.Equal(channel, CallChannels.For(id));
        Assert.NotEqual(channel, CallChannels.For(CallSignal.NewCallId()));
    }

    [Fact]
    public void ReplayAndExpiredSignalsAreRejected()
    {
        var guard = new CallReplayGuard();
        var peer = Guid.NewGuid();
        var first = Invite(sequence: 5);
        Assert.Equal(CallSignalVerdict.Accepted, guard.Check(peer, first, T0.AddSeconds(1)));
        Assert.Equal(CallSignalVerdict.Replay, guard.Check(peer, first, T0.AddSeconds(2)));
        // Fora de ordem dentro da janela entra uma vez; muito antigo não.
        Assert.Equal(CallSignalVerdict.Accepted, guard.Check(peer, first with { Sequence = 3 }, T0.AddSeconds(2)));
        Assert.Equal(CallSignalVerdict.Replay, guard.Check(peer, first with { Sequence = 3 }, T0.AddSeconds(2)));
        Assert.Equal(CallSignalVerdict.Accepted, guard.Check(peer, first with { Sequence = 100 }, T0.AddSeconds(3)));
        Assert.Equal(CallSignalVerdict.Replay, guard.Check(peer, first with { Sequence = 4 }, T0.AddSeconds(3)));
        // O mesmo número de outra pessoa ou de outra chamada é independente.
        Assert.Equal(CallSignalVerdict.Accepted, guard.Check(Guid.NewGuid(), first, T0.AddSeconds(3)));
        Assert.Equal(CallSignalVerdict.Expired, guard.Check(peer, Invite(), T0 + CallSignal.Validity + TimeSpan.FromSeconds(1)));
        Assert.Equal(CallSignalVerdict.Expired, guard.Check(peer, Invite(issued: T0.AddMinutes(5)), T0));
    }

    [Fact]
    public void FloodingWithNewCallIdsNeitherGrowsForeverNorBlocksOthers()
    {
        var guard = new CallReplayGuard();
        var flooder = Guid.NewGuid();
        for (var i = 0; i < 2000; i++) Assert.Equal(CallSignalVerdict.Accepted, guard.Check(flooder, Invite(), T0));
        // Outra pessoa continua conseguindo ligar.
        Assert.Equal(CallSignalVerdict.Accepted, guard.Check(Guid.NewGuid(), Invite(), T0));
    }

    // ───────────────────────── Cifra do áudio ─────────────────────────

    private static (CallMediaCipher A, CallMediaCipher B, Guid IdA, Guid IdB, Guid Call, byte[] Secret) Ciphers()
    {
        var call = CallSignal.NewCallId();
        var secret = CallSignal.NewSecret();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        return (new CallMediaCipher(secret, call, a), new CallMediaCipher(secret, call, b), a, b, call, secret);
    }

    [Fact]
    public void MediaFrameSealsAndOpens()
    {
        var (a, b, idA, _, _, _) = Ciphers();
        var current = RandomNumberGenerator.GetBytes(80);
        var previous = RandomNumberGenerator.GetBytes(60);
        var sealedFrame = a.Seal(10, current, previous);
        Assert.NotEqual(current, sealedFrame.Take(80));
        Assert.True(sealedFrame.Length <= RoomPacket.MaxVoiceFrameBytes);
        Assert.True(b.TryOpen(idA, 10, sealedFrame, out var c, out var p));
        Assert.Equal(current, c);
        Assert.Equal(previous, p);
    }

    [Fact]
    public void FrameWithoutPreviousAndOversizedPreviousAreHandled()
    {
        var (a, b, idA, _, _, _) = Ciphers();
        Assert.True(b.TryOpen(idA, 1, a.Seal(1, new byte[50], default), out var c, out var p));
        Assert.Equal(50, c.Length);
        Assert.Empty(p);
        // Com o reforço passaria de 400 bytes: vai só o atual.
        Assert.True(b.TryOpen(idA, 2, a.Seal(2, new byte[300], new byte[300]), out c, out p));
        Assert.Equal(300, c.Length);
        Assert.Empty(p);
    }

    [Fact]
    public void WrongSecretWrongCallOrTamperedFramesDoNotOpen()
    {
        var (a, b, idA, _, call, _) = Ciphers();
        var sealedFrame = a.Seal(1, RandomNumberGenerator.GetBytes(60), default);
        var stranger = new CallMediaCipher(CallSignal.NewSecret(), call, Guid.NewGuid());
        Assert.False(stranger.TryOpen(idA, 1, sealedFrame, out _, out _));
        var otherCall = new CallMediaCipher(Ciphers().Secret, CallSignal.NewCallId(), Guid.NewGuid());
        Assert.False(otherCall.TryOpen(idA, 1, sealedFrame, out _, out _));
        var tampered = (byte[])sealedFrame.Clone();
        tampered[8] ^= 1;
        Assert.False(b.TryOpen(idA, 1, tampered, out _, out _));
        // O número do quadro e o remetente fazem parte da conferência.
        Assert.False(b.TryOpen(idA, 2, sealedFrame, out _, out _));
        Assert.False(b.TryOpen(Guid.NewGuid(), 1, sealedFrame, out _, out _));
        Assert.False(b.TryOpen(idA, 1, sealedFrame.AsSpan(0, 10), out _, out _));
        Assert.True(b.TryOpen(idA, 1, sealedFrame, out _, out _));
    }

    [Fact]
    public void RepeatedFramesAreDroppedButReorderedOnesPlayOnce()
    {
        var (a, b, idA, _, _, _) = Ciphers();
        var f1 = a.Seal(1, new byte[40], default);
        var f2 = a.Seal(2, new byte[40], default);
        var f3 = a.Seal(3, new byte[40], default);
        Assert.True(b.TryOpen(idA, 3, f3, out _, out _));
        Assert.False(b.TryOpen(idA, 3, f3, out _, out _));
        Assert.True(b.TryOpen(idA, 1, f1, out _, out _));
        Assert.False(b.TryOpen(idA, 1, f1, out _, out _));
        Assert.True(b.TryOpen(idA, 2, f2, out _, out _));
    }

    [Fact]
    public void RejoiningStartsANewEpochAndOldEpochsCannotBeReplayed()
    {
        var call = CallSignal.NewCallId();
        var secret = CallSignal.NewSecret();
        Guid idA = Guid.NewGuid(), idB = Guid.NewGuid();
        var listener = new CallMediaCipher(secret, call, idB);
        var firstJoin = new CallMediaCipher(secret, call, idA);
        var old = firstJoin.Seal(1, new byte[40], default);
        Assert.True(listener.TryOpen(idA, 1, old, out _, out _));
        var secondJoin = new CallMediaCipher(secret, call, idA); // saiu e entrou: sequência recomeça, época nova
        Assert.True(listener.TryOpen(idA, 1, secondJoin.Seal(1, new byte[40], default), out _, out _));
        Assert.False(listener.TryOpen(idA, 1, old, out _, out _));
    }

    [Fact]
    public void EachSenderHasItsOwnKeyAndASenderCannotBeImpersonated()
    {
        var call = CallSignal.NewCallId();
        var secret = CallSignal.NewSecret();
        Guid idA = Guid.NewGuid(), idB = Guid.NewGuid(), idC = Guid.NewGuid();
        var a = new CallMediaCipher(secret, call, idA);
        var c = new CallMediaCipher(secret, call, idC);
        var frame = a.Seal(1, new byte[40], default);
        // C (que tem o segredo) não consegue fazer um quadro passar por A: a chave de A é só de A.
        Assert.False(c.TryOpen(idB, 1, frame, out _, out _));
        Assert.True(c.TryOpen(idA, 1, frame, out _, out _));
        Assert.Throws<ArgumentException>(() => new CallMediaCipher(new byte[10], call, idA));
    }

    // ───────────────────────── Máquina de estados ─────────────────────────

    [Fact]
    public void OutgoingCallGoesThroughRingingAcceptedConnectingConnectedEnded()
    {
        var m = new CallStateMachine(CallDirection.Outgoing, T0);
        Assert.Equal(CallState.Initializing, m.State);
        Assert.True(m.Dial(T0));
        Assert.True(m.RemoteRinging(T0.AddSeconds(1)));
        Assert.True(m.RemoteAccepted(T0.AddSeconds(5)));
        Assert.True(m.MediaConnecting(T0.AddSeconds(5)));
        Assert.True(m.MediaConnected(T0.AddSeconds(7)));
        Assert.Equal(CallState.Connected, m.State);
        Assert.Equal(TimeSpan.FromSeconds(30), m.Duration(T0.AddSeconds(37)));
        Assert.True(m.End(T0.AddSeconds(67)));
        Assert.Equal(CallState.Ended, m.State);
        Assert.Equal(TimeSpan.FromSeconds(60), m.Duration(T0.AddHours(1)));
        Assert.True(m.IsTerminal);
    }

    [Fact]
    public void IncomingCallAcceptedOnce()
    {
        var m = new CallStateMachine(CallDirection.Incoming, T0);
        Assert.False(m.Accept(T0));
        Assert.True(m.Receive(T0));
        Assert.True(m.Accept(T0.AddSeconds(2)));
        Assert.False(m.Accept(T0.AddSeconds(3)));
        Assert.False(m.Decline(T0.AddSeconds(3)));
        Assert.Equal(CallState.Accepted, m.State);
    }

    [Fact]
    public void InvalidTransitionsDoNothing()
    {
        var m = new CallStateMachine(CallDirection.Outgoing, T0);
        Assert.False(m.RemoteAccepted(T0));
        Assert.False(m.End(T0));
        Assert.False(m.MediaConnected(T0));
        Assert.False(m.Accept(T0));
        Assert.False(m.PresenceLost(T0));
        m.Dial(T0);
        Assert.False(m.Dial(T0));
        Assert.True(m.Cancel(T0.AddSeconds(1)));
        Assert.False(m.End(T0.AddSeconds(2)));
        Assert.False(m.RemoteAccepted(T0.AddSeconds(2)));
        Assert.False(m.Fail(T0.AddSeconds(2)));
        Assert.Equal(CallState.Canceled, m.State);
        Assert.Equal(TimeSpan.Zero, m.Duration(T0.AddSeconds(9)));
    }

    [Fact]
    public void EndAfterEndedIsRejected()
    {
        var m = new CallStateMachine(CallDirection.Incoming, T0);
        m.Receive(T0);
        m.Accept(T0);
        m.MediaConnecting(T0);
        m.MediaConnected(T0.AddSeconds(1));
        Assert.True(m.End(T0.AddSeconds(5)));
        Assert.False(m.End(T0.AddSeconds(6)));
        Assert.Equal(T0.AddSeconds(5), m.EndedAt);
    }

    [Fact]
    public void RingingTimesOutAfterThirtySecondsOnBothSides()
    {
        var caller = new CallStateMachine(CallDirection.Outgoing, T0);
        caller.Dial(T0);
        Assert.False(caller.Tick(T0.AddSeconds(29)));
        Assert.True(caller.Tick(T0.AddSeconds(30)));
        Assert.Equal(CallState.NoAnswer, caller.State);
        var callee = new CallStateMachine(CallDirection.Incoming, T0);
        callee.Receive(T0);
        Assert.True(callee.Tick(T0.AddSeconds(31)));
        Assert.Equal(CallState.NoAnswer, callee.State);
        Assert.False(callee.Tick(T0.AddSeconds(90)));
    }

    [Fact]
    public void LostPresenceReconnectsForFifteenSecondsThenFails()
    {
        var m = new CallStateMachine(CallDirection.Outgoing, T0);
        m.Dial(T0);
        m.RemoteAccepted(T0);
        m.MediaConnecting(T0);
        m.MediaConnected(T0.AddSeconds(1));
        Assert.True(m.PresenceLost(T0.AddSeconds(10)));
        Assert.Equal(CallState.Reconnecting, m.State);
        Assert.False(m.Tick(T0.AddSeconds(24)));
        Assert.True(m.PresenceRestored(T0.AddSeconds(24)));
        Assert.Equal(CallState.Connected, m.State);
        Assert.True(m.PresenceLost(T0.AddSeconds(30)));
        Assert.True(m.Tick(T0.AddSeconds(45)));
        Assert.Equal(CallState.Failed, m.State);
        Assert.Equal(TimeSpan.FromSeconds(44), m.Duration(T0.AddHours(1)));
        Assert.False(m.PresenceRestored(T0.AddSeconds(46)));
    }

    [Fact]
    public void MediaThatNeverConnectsFails()
    {
        var m = new CallStateMachine(CallDirection.Incoming, T0);
        m.Receive(T0);
        m.Accept(T0);
        m.MediaConnecting(T0);
        Assert.False(m.Tick(T0.AddSeconds(19)));
        Assert.True(m.Tick(T0.AddSeconds(20)));
        Assert.Equal(CallState.Failed, m.State);
    }

    [Fact]
    public void RemoteOutcomesLandInTheRightTerminalStates()
    {
        var declined = new CallStateMachine(CallDirection.Outgoing, T0);
        declined.Dial(T0);
        Assert.True(declined.RemoteDeclined(T0));
        Assert.Equal(CallState.Declined, declined.State);
        var busy = new CallStateMachine(CallDirection.Outgoing, T0);
        busy.Dial(T0);
        busy.RemoteRinging(T0);
        Assert.True(busy.RemoteBusy(T0));
        Assert.Equal(CallState.Busy, busy.State);
        var missed = new CallStateMachine(CallDirection.Incoming, T0);
        missed.Receive(T0);
        Assert.True(missed.RemoteCanceled(T0));
        Assert.Equal(CallState.Canceled, missed.State);
        var host = new CallStateMachine(CallDirection.Outgoing, T0);
        Assert.True(host.StartHosting(T0));
        Assert.True(host.MediaConnected(T0.AddSeconds(1)));
        Assert.True(host.End(T0.AddSeconds(9)));
    }
}
