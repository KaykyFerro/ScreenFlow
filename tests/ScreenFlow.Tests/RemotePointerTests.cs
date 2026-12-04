using ScreenFlow.Core.Control;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.5) Uma seta por pessoa, o controle de jogo sempre ligado e o ponteiro real que só vai até a seta durante um clique.</summary>
public sealed class RemotePointerTests
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    private static readonly ScreenRect Desktop = new(0, 0, 1920, 1080);

    private sealed class Injector : IInputInjector
    {
        public List<RemoteInputEvent> Events { get; } = [];
        public (ushort X, ushort Y)? Cursor { get; set; } = (111, 222);
        public void Inject(RemoteInputEvent e) => Events.Add(e);
        public (ushort X, ushort Y)? CursorPosition() => Cursor;
    }

    private sealed class Pad : IVirtualPad
    {
        public List<GamepadState> States { get; } = [];
        public void Submit(GamepadState state) => States.Add(state);
        public void Dispose() { }
    }

    private sealed class Pads : IVirtualPadFactory
    {
        public List<Pad> Created { get; } = [];
        public bool DriverAvailable => true;
        public IVirtualPad? Create() { var pad = new Pad(); Created.Add(pad); return pad; }
        public void Dispose() { }
    }

    private static RemoteControlHost NewHost(Injector injector, Pads? pads = null, IRemoteControlAuthority? authority = null)
        => new(injector, pads ?? new Pads(), authority, () => new RemoteInputArea(Desktop, Desktop));

    private static readonly RemoteControlScope Pc = RemoteControlScope.Mouse | RemoteControlScope.Keyboard;
    private static RemoteInputEvent Down(int button = 0) => RemoteInputEvent.MouseButtonEvent(button, true);
    private static RemoteInputEvent Up(int button = 0) => RemoteInputEvent.MouseButtonEvent(button, false);

    [Fact]
    public void EachControllingPersonHasOwnArrowAndTheRealPointerStaysPut()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(1000, 2000)], 0);
        host.Apply(Bob, [RemoteInputEvent.Move(60000, 30000)], 0);
        Assert.Empty(injector.Events);
        var pointers = host.Pointers;
        Assert.Equal(2, pointers.Count);
        Assert.NotEqual(pointers[0].Color, pointers[1].Color);
        Assert.Equal(["Alice", "Bob"], pointers.Select(p => p.Name).Order());
        Assert.All(pointers, p => Assert.Equal(0xFFu, p.Color >> 24));
    }

    [Fact]
    public void PointerVersionChangesWhenAnArrowMoves()
    {
        using var host = NewHost(new Injector());
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        var before = host.PointerVersion;
        host.Apply(Alice, [RemoteInputEvent.Move(5, 5)], 0);
        Assert.NotEqual(before, host.PointerVersion);
    }

    [Fact]
    public void AClickGoesToTheArrowAndThePointerReturnsAfterwards()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(30000, 40000), Down(), Up()], 0);
        Assert.Equal([RemoteInputKind.MouseMove, RemoteInputKind.MouseButton, RemoteInputKind.MouseButton, RemoteInputKind.MouseMove], injector.Events.Select(e => e.Kind));
        Assert.True(injector.Events[0].VirtualDesk);
        Assert.True(injector.Events[3].Down is false);
        // O ponteiro real foi até a seta para clicar e voltou para onde o host o deixou.
        Assert.Equal(((ushort)111, (ushort)222), (injector.Events[3].X, injector.Events[3].Y));
        Assert.True(injector.Events[3].VirtualDesk);
        Assert.Equal(host.Pointers[0].X, injector.Events[0].X);
    }

    [Fact]
    public void OnlyTheHolderDragsAndOthersCannotClickMeanwhile()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(100, 100), Down()], 0);
        host.Apply(Bob, [RemoteInputEvent.Move(50000, 50000)], 0);
        injector.Events.Clear();
        // Bob só mexe a própria seta e o clique dele espera; Alice arrasta o ponteiro real.
        host.Apply(Bob, [Down(), Up()], 1);
        Assert.Empty(injector.Events);
        host.Apply(Alice, [RemoteInputEvent.Move(200, 200)], 1);
        Assert.Single(injector.Events);
        Assert.Equal(RemoteInputKind.MouseMove, injector.Events[0].Kind);
        Assert.Contains(host.Pointers, p => p.Name == "Alice" && p.Holding);
        host.Apply(Alice, [Up()], 2);
        injector.Events.Clear();
        // Solto: agora Bob pode clicar.
        host.Apply(Bob, [Down(), Up()], 3);
        Assert.Equal(4, injector.Events.Count);
    }

    [Fact]
    public void CuttingTheHolderGivesThePointerBack()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(9, 9), Down()], 0);
        injector.Events.Clear();
        host.Revoke(Alice);
        Assert.Equal([RemoteInputKind.MouseButton, RemoteInputKind.MouseMove], injector.Events.Select(e => e.Kind));
        Assert.Empty(host.Pointers);
        // De novo: outra pessoa clica normalmente.
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse);
        injector.Events.Clear();
        host.Apply(Bob, [RemoteInputEvent.Move(1, 1), Down(), Up()], 5);
        Assert.Equal(4, injector.Events.Count);
    }

    [Fact]
    public void ClickWithoutAnArrowOrAWheelAwayFromTheAreaIsDropped()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [Down(), Up(), RemoteInputEvent.WheelEvent(120, false)], 0);
        Assert.Empty(injector.Events);
        host.Apply(Alice, [RemoteInputEvent.Move(10, 10), RemoteInputEvent.WheelEvent(120, false)], 1);
        Assert.Equal([RemoteInputKind.MouseMove, RemoteInputKind.Wheel, RemoteInputKind.MouseMove], injector.Events.Select(e => e.Kind));
    }

    [Fact]
    public void GamepadIsAlwaysOnButMouseAndKeyboardAreNot()
    {
        var injector = new Injector();
        var pads = new Pads();
        using var host = NewHost(injector, pads);
        Assert.True(host.EnsureGamepad(Alice, "Alice"));
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Empty(host.Grants);
        // Mouse e teclado continuam barrados; o controle de jogo passa, e o controle virtual só nasce quando a pessoa mexe no dela.
        host.Apply(Alice, [RemoteInputEvent.Move(1, 1), RemoteInputEvent.KeyEvent(0x41, 0, true, false), RemoteInputEvent.MouseButtonEvent(0, true)], 0);
        Assert.Empty(injector.Events);
        Assert.Empty(pads.Created);
        host.Apply(Alice, [RemoteInputEvent.PadEvent(GamepadState.Neutral)], 1);
        Assert.Empty(pads.Created);
        host.Apply(Alice, [RemoteInputEvent.PadEvent(new GamepadState(0x1000, 0, 0, 0, 0, 0, 0))], 2);
        Assert.Single(pads.Created);
        Assert.Single(pads.Created[0].States);
    }

    [Fact]
    public void RevokeAndPanicKeepTheGamepadBaselineButCutMouseAndKeyboard()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.EnsureGamepad(Alice, "Alice");
        host.Grant(Alice, "Alice", Pc);
        Assert.Equal(RemoteControlScope.All, host.ScopeOf(Alice));
        Assert.Single(host.Grants);
        var changed = 0;
        host.Changed += () => changed++;
        host.Revoke(Alice);
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Empty(host.Grants);
        Assert.Equal(1, changed);
        host.Grant(Alice, "Alice", Pc);
        host.RevokeAll();
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Empty(host.Grants);
        // Sem nada para cortar, não avisa de novo.
        changed = 0;
        host.RevokeAll();
        Assert.Equal(0, changed);
    }

    [Fact]
    public void ForgetRemovesEverythingIncludingTheGamepadBaseline()
    {
        using var host = NewHost(new Injector());
        host.EnsureGamepad(Alice, "Alice");
        host.Forget(Alice);
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        host.Forget(Alice);
    }

    private sealed class Denied : IRemoteControlAuthority
    {
        public bool MayRequestRemoteControl(Guid? member) => false;
    }

    [Fact]
    public void RoleThatCannotControlGetsNoGamepadEither()
    {
        using var host = NewHost(new Injector(), authority: new Denied());
        Assert.False(host.EnsureGamepad(Alice, "Alice"));
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
    }

    [Fact]
    public void PalettePicksUnusedColorsAndNeverRunsOut()
    {
        var used = new HashSet<uint>();
        var random = new Random(7);
        for (var i = 0; i < PointerPalette.Colors.Length; i++) Assert.True(used.Add(PointerPalette.Pick(used, random)));
        Assert.Contains(PointerPalette.Pick(used, random), PointerPalette.Colors);
        Assert.Equal(PointerPalette.Colors.Length, PointerPalette.Colors.Distinct().Count());
    }
}
