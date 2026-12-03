using System.Security.Cryptography;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Protocol;
using Xunit;

namespace ScreenFlow.Tests;

public sealed class RemoteInputTests
{
    private sealed class FakeInjector : IInputInjector
    {
        public List<RemoteInputEvent> Events { get; } = [];
        public void Inject(RemoteInputEvent e) => Events.Add(e);
    }

    private sealed class FakePad : IVirtualPad
    {
        public List<GamepadState> States { get; } = [];
        public bool Disposed;
        public void Submit(GamepadState state) => States.Add(state);
        public void Dispose() => Disposed = true;
    }

    private sealed class FakePads(bool driver = true, int max = 4) : IVirtualPadFactory
    {
        public List<FakePad> Created { get; } = [];
        public bool DriverAvailable => driver;
        public IVirtualPad? Create()
        {
            if (!driver || Created.Count(p => !p.Disposed) >= max) return null;
            var pad = new FakePad();
            Created.Add(pad);
            return pad;
        }
        public void Dispose() { }
    }

    private sealed class Denied : IRemoteControlAuthority
    {
        public bool MayRequestRemoteControl(Guid? member) => false;
    }

    private sealed class OnlyMembers(Guid allowed) : IRemoteControlAuthority
    {
        public bool MayRequestRemoteControl(Guid? member) => member == allowed;
    }

    [Fact]
    public void RolePermissionIsPerPersonAndHostStillGrants()
    {
        var allowed = Guid.NewGuid();
        using var host = new RemoteControlHost(new FakeInjector(), new FakePads(), new OnlyMembers(allowed));
        Assert.True(host.MayRequest(allowed));
        Assert.False(host.MayRequest(Guid.NewGuid()));
        Assert.False(host.MayRequest(null));
        Assert.Equal(GrantOutcome.NotAllowed, host.Grant(Alice, "Alice", RemoteControlScope.Mouse, Guid.NewGuid()));
        Assert.Empty(host.Grants);
        // Ter a permissão não liga nada: só o Grant do host.
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        Assert.Equal(GrantOutcome.Granted, host.Grant(Alice, "Alice", RemoteControlScope.Mouse, allowed));
    }

    private static readonly Guid Alice = Guid.NewGuid();

    // ───────── codec ─────────

    [Fact]
    public void CodecRoundTripsEveryKind()
    {
        List<RemoteInputEvent> events =
        [
            RemoteInputEvent.Move(65535, 1234), RemoteInputEvent.MouseButtonEvent(2, true), RemoteInputEvent.WheelEvent(-120, true),
            RemoteInputEvent.KeyEvent(0x41, 0x1E, true, false), RemoteInputEvent.KeyEvent(0x27, 0x4D, false, true),
            RemoteInputEvent.PadEvent(new GamepadState(0x1001, 255, 7, -32768, 32767, -5, 5)), RemoteInputEvent.ReleaseAll,
        ];
        Assert.True(RemoteInputCodec.TryRead(RemoteInputCodec.Write(events), out var read));
        Assert.Equal(events, read);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 1 })]
    [InlineData(new byte[] { 1, 99 })]
    [InlineData(new byte[] { 1, 1, 0, 0, 0 })]
    [InlineData(new byte[] { 1, 2, 9, 1 })]
    [InlineData(new byte[] { 1, 2, 0, 2 })]
    [InlineData(new byte[] { 1, 6, 0 })]
    [InlineData(new byte[] { 255 })]
    public void CodecRejectsMalformedPackets(byte[] data) => Assert.False(RemoteInputCodec.TryRead(data, out _));

    [Fact]
    public void CodecRejectsOversizedAndTooManyEvents()
    {
        Assert.False(RemoteInputCodec.TryRead(new byte[RemoteInputCodec.MaxPacketBytes + 1], out _));
        Assert.Throws<ArgumentException>(() => RemoteInputCodec.Write([.. Enumerable.Repeat(RemoteInputEvent.ReleaseAll, RemoteInputCodec.MaxEventsPerPacket + 1)]));
    }

    // ───────── selo ─────────

    [Fact]
    public void SealerOpensWhatTheOtherSideSealedAndRejectsTamperReplayAndWrongKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var viewer = new InputSealer(key);
        using var host = new InputSealer(key);
        var plain = RemoteInputCodec.Write([RemoteInputEvent.Move(10, 20)]);

        var (seq1, data1) = viewer.Seal(plain);
        var (seq2, data2) = viewer.Seal(plain);
        Assert.True(host.TryOpen(seq1, data1, out var opened));
        Assert.Equal(plain, opened);
        Assert.False(host.TryOpen(seq1, data1, out _), "repetição");
        Assert.True(host.TryOpen(seq2, data2, out _));
        Assert.False(host.TryOpen(seq1, data1, out _), "volta");

        var (seq3, data3) = viewer.Seal(plain);
        data3[0] ^= 1;
        Assert.False(host.TryOpen(seq3, data3, out _), "adulterada");
        var (seq4, data4) = viewer.Seal(plain);
        Assert.False(host.TryOpen(seq4 + 1, data4, out _), "número trocado");
        Assert.True(host.TryOpen(seq4, data4, out _), "a tentativa ruim não queima o número");

        using var stranger = new InputSealer(RandomNumberGenerator.GetBytes(32));
        var (seq5, data5) = stranger.Seal(plain);
        Assert.False(host.TryOpen(seq5 + 10, data5, out _));
        Assert.False(host.TryOpen(0, data5, out _));
    }

    [Fact]
    public void SealerKeyDiffersFromTheMediaKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var sealer = new InputSealer(key);
        using var media = new ScreenFlow.Core.Security.PacketCipher(key, new byte[4]);
        var plain = new byte[] { 1, 6 };
        var (seq, sealedBytes) = sealer.Seal(plain);
        var buffer = new byte[plain.Length];
        Assert.False(media.TryDecrypt(seq, "sf-input-v1"u8, sealedBytes, buffer));
    }

    // ───────── porta de entrada ─────────

    [Fact]
    public void GateBlocksWhatIsNotGranted()
    {
        var gate = new RemoteInputGate(RemoteControlScope.Mouse);
        var accepted = gate.Filter([RemoteInputEvent.Move(1, 1), RemoteInputEvent.KeyEvent(0x41, 0, true, false), RemoteInputEvent.PadEvent(new GamepadState(1, 0, 0, 0, 0, 0, 0))], 0);
        Assert.Single(accepted);
        Assert.Equal(RemoteInputKind.MouseMove, accepted[0].Kind);
        Assert.Empty(new RemoteInputGate(RemoteControlScope.None).Filter([RemoteInputEvent.Move(1, 1)], 0));
    }

    [Theory]
    [InlineData(0x5B)]
    [InlineData(0x5C)]
    [InlineData(0x5F)]
    [InlineData(0xE7)]
    [InlineData(0)]
    [InlineData(0x1FF)]
    public void GateBlocksDangerousKeys(int vk)
        => Assert.Empty(new RemoteInputGate(RemoteControlScope.All).Filter([RemoteInputEvent.KeyEvent((ushort)vk, 0, true, false)], 0));

    [Fact]
    public void GateReleasesEverythingHeld()
    {
        var gate = new RemoteInputGate(RemoteControlScope.All);
        gate.Filter([RemoteInputEvent.KeyEvent(0x57, 0x11, true, false), RemoteInputEvent.KeyEvent(0x27, 0x4D, true, true), RemoteInputEvent.MouseButtonEvent(0, true),
            RemoteInputEvent.PadEvent(new GamepadState(1, 0, 0, 0, 0, 0, 0))], 0);
        var release = gate.ReleaseAll();
        Assert.Contains(release, e => e is { Kind: RemoteInputKind.Key, VirtualKey: 0x57, Down: false });
        Assert.Contains(release, e => e is { Kind: RemoteInputKind.Key, VirtualKey: 0x27, Down: false, Extended: true });
        Assert.Contains(release, e => e is { Kind: RemoteInputKind.MouseButton, Button: 0, Down: false });
        Assert.Contains(release, e => e.Kind == RemoteInputKind.Gamepad && e.Pad.IsNeutral);
        Assert.Empty(gate.ReleaseAll());
    }

    [Fact]
    public void GateDropsReleaseOfWhatWasNeverPressedAndDoublePress()
    {
        var gate = new RemoteInputGate(RemoteControlScope.All);
        Assert.Empty(gate.Filter([RemoteInputEvent.KeyEvent(0x41, 0, false, false), RemoteInputEvent.MouseButtonEvent(1, false)], 0));
        Assert.Single(gate.Filter([RemoteInputEvent.MouseButtonEvent(1, true), RemoteInputEvent.MouseButtonEvent(1, true)], 0));
    }

    [Fact]
    public void GateLimitsTheRateAndRefills()
    {
        var gate = new RemoteInputGate(RemoteControlScope.Mouse, eventsPerSecond: 100, burst: 10);
        var flood = Enumerable.Range(0, 64).Select(i => RemoteInputEvent.Move((ushort)i, 0)).ToList();
        Assert.Equal(10, gate.Filter(flood, 1000).Count);
        Assert.Empty(gate.Filter(flood, 1000));
        Assert.Equal(10, gate.Filter(flood, 1100).Count);
    }

    // ───────── host ─────────

    [Fact]
    public void NothingRunsWithoutGrant()
    {
        var injector = new FakeInjector();
        using var host = new RemoteControlHost(injector, new FakePads());
        Assert.Equal(0, host.Apply(Alice, [RemoteInputEvent.Move(1, 1), RemoteInputEvent.KeyEvent(0x41, 0, true, false)], 0));
        Assert.Empty(injector.Events);
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
    }

    [Fact]
    public void GrantedPersonRunsOnlyWhatWasGrantedAndRevokeReleasesAndStops()
    {
        var injector = new FakeInjector();
        var pads = new FakePads();
        using var host = new RemoteControlHost(injector, pads);
        Assert.Equal(GrantOutcome.Granted, host.Grant(Alice, "Alice", RemoteControlScope.Keyboard | RemoteControlScope.Gamepad));
        host.Apply(Alice, [RemoteInputEvent.Move(1, 1), RemoteInputEvent.KeyEvent(0x57, 0, true, false), RemoteInputEvent.PadEvent(new GamepadState(4, 0, 0, 0, 0, 0, 0))], 0);
        Assert.Single(injector.Events);
        Assert.Single(pads.Created[0].States);

        host.Revoke(Alice);
        Assert.Contains(injector.Events, e => e is { Kind: RemoteInputKind.Key, VirtualKey: 0x57, Down: false });
        Assert.True(pads.Created[0].Disposed);
        var count = injector.Events.Count;
        host.Apply(Alice, [RemoteInputEvent.KeyEvent(0x57, 0, true, false)], 10_000);
        Assert.Equal(count, injector.Events.Count);
        Assert.Empty(host.Grants);
    }

    [Fact]
    public void PanicCutsEveryone()
    {
        var injector = new FakeInjector();
        using var host = new RemoteControlHost(injector, new FakePads());
        var bob = Guid.NewGuid();
        host.Grant(Alice, "Alice", RemoteControlScope.All);
        host.Grant(bob, "Bob", RemoteControlScope.Mouse);
        host.Apply(bob, [RemoteInputEvent.MouseButtonEvent(0, true)], 0);
        var changed = 0;
        host.Changed += () => changed++;
        host.RevokeAll();
        Assert.Empty(host.Grants);
        Assert.Contains(injector.Events, e => e is { Kind: RemoteInputKind.MouseButton, Down: false });
        Assert.Equal(1, changed);
        Assert.Equal(0, host.Apply(bob, [RemoteInputEvent.Move(1, 1)], 99_999));
    }

    [Fact]
    public void WithoutDriverGamepadIsDroppedButMouseAndKeyboardStay()
    {
        using var host = new RemoteControlHost(new FakeInjector(), new FakePads(driver: false));
        Assert.Equal(GrantOutcome.GrantedWithoutGamepad, host.Grant(Alice, "Alice", RemoteControlScope.All));
        Assert.Equal(RemoteControlScope.Mouse | RemoteControlScope.Keyboard, host.ScopeOf(Alice));
        Assert.Equal(GrantOutcome.GrantedWithoutGamepad, host.Grant(Guid.NewGuid(), "Bob", RemoteControlScope.Gamepad));
    }

    [Fact]
    public void RolePermissionHookCanDenyAndNothingIsGranted()
    {
        using var host = new RemoteControlHost(new FakeInjector(), new FakePads(), new Denied());
        Assert.Equal(GrantOutcome.NotAllowed, host.Grant(Alice, "Alice", RemoteControlScope.All));
        Assert.Empty(host.Grants);
    }

    [Fact]
    public void ChangingScopeReleasesHeldInputAndEmptyScopeRevokes()
    {
        var injector = new FakeInjector();
        using var host = new RemoteControlHost(injector, new FakePads());
        host.Grant(Alice, "Alice", RemoteControlScope.All);
        host.Apply(Alice, [RemoteInputEvent.KeyEvent(0x41, 0, true, false)], 0);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        Assert.Contains(injector.Events, e => e is { Kind: RemoteInputKind.Key, Down: false });
        Assert.Equal(RemoteControlScope.Mouse, host.ScopeOf(Alice));
        host.Grant(Alice, "Alice", RemoteControlScope.None);
        Assert.Empty(host.Grants);
    }

    [Fact]
    public void PadLimitIsRespected()
    {
        using var host = new RemoteControlHost(new FakeInjector(), new FakePads(max: 1));
        Assert.Equal(GrantOutcome.Granted, host.Grant(Alice, "Alice", RemoteControlScope.Gamepad));
        Assert.Equal(GrantOutcome.GrantedWithoutGamepad, host.Grant(Guid.NewGuid(), "Bob", RemoteControlScope.Gamepad));
    }

    // ───────── protocolo ─────────

    [Fact]
    public void ControlMessagesRoundTripAndFeaturesAreAnnounced()
    {
        foreach (ControlMessage message in new ControlMessage[] { new ControlGrantMessage(7, "x"), new ControlRequestMessage(true), new ControlInputMessage(5, "AAAA") })
        {
            var frame = ControlFraming.Serialize(message);
            Assert.Equal(message, ControlFraming.Deserialize(frame.AsSpan(4)));
        }
        Assert.Contains(StreamModes.FeatureRemoteInput, StreamModes.ViewerFeatures);
        Assert.Contains(StreamModes.HostFeatureRemoteInput, StreamModes.HostFeatures);
    }
}
