using ScreenFlow.Core.Control;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.5) Uma seta por pessoa, o controle de jogo só com o "sim" do host e o ponteiro real que só vai até a seta durante um clique.</summary>
public sealed class RemotePointerTests
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    private static readonly ScreenRect Desktop = new(0, 0, 1920, 1080);

    private sealed class Injector : IInputInjector
    {
        public List<RemoteInputEvent> Events { get; } = [];
        public (ushort X, ushort Y)? Cursor { get; set; } = (111, 222);
        public void Inject(RemoteInputEvent e)
        {
            Events.Add(e);
            // Como o Windows: um movimento absoluto leva o ponteiro real até lá.
            if (e.Kind == RemoteInputKind.MouseMove && e.VirtualDesk) Cursor = (e.X, e.Y);
        }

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
    public void NothingIsOnUntilTheHostChoosesNotEvenTheGamepad()
    {
        var injector = new Injector();
        var pads = new Pads();
        using var host = NewHost(injector, pads);
        // (Segurança) Sem liberação, nem o controle de jogo passa (de 1.7.5 a 1.7.8 ele valia sem pedir).
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        Assert.Equal(0, host.Apply(Alice, [RemoteInputEvent.PadEvent(new GamepadState(0x1000, 0, 0, 0, 0, 0, 0)), RemoteInputEvent.Move(1, 1)], 0));
        Assert.Empty(pads.Created);
        Assert.Empty(injector.Events);

        Assert.Equal(GrantOutcome.Granted, host.Grant(Alice, "Alice", RemoteControlScope.Gamepad));
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Empty(host.Grants);
        Assert.Equal(RemoteControlScope.Gamepad, Assert.Single(host.AllGrants).Scope);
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

    [Theory]
    [InlineData(RemoteControlScope.Mouse)]
    [InlineData(RemoteControlScope.Keyboard)]
    [InlineData(RemoteControlScope.Gamepad)]
    [InlineData(RemoteControlScope.Mouse | RemoteControlScope.Keyboard)]
    [InlineData(RemoteControlScope.Keyboard | RemoteControlScope.Gamepad)]
    [InlineData(RemoteControlScope.All)]
    public void GrantGivesExactlyTheChosenScopes(RemoteControlScope scope)
    {
        using var host = NewHost(new Injector());
        host.Grant(Alice, "Alice", scope);
        Assert.Equal(scope, host.ScopeOf(Alice));
        // Mudar a escolha tira o que foi desmarcado (inclusive o controle de jogo).
        host.Grant(Alice, "Alice", RemoteControlScope.Keyboard);
        Assert.Equal(RemoteControlScope.Keyboard, host.ScopeOf(Alice));
    }

    [Fact]
    public void AGrantWithADeadlineEndsOnTheTick()
    {
        var injector = new Injector();
        var pads = new Pads();
        using var host = NewHost(injector, pads);
        host.Grant(Alice, "Alice", RemoteControlScope.All, expiresAtMs: 60_000);
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse);
        Assert.Equal(60_000, host.ExpiresAt(Alice));
        Assert.Null(host.ExpiresAt(Bob));
        host.Apply(Alice, [RemoteInputEvent.KeyEvent(0x41, 0, true, false), RemoteInputEvent.PadEvent(SomePad)], 10);
        Assert.Empty(host.Tick(59_999));
        Assert.Equal(RemoteControlScope.All, host.ScopeOf(Alice));
        var expired = Assert.Single(host.Tick(60_000));
        Assert.Equal((Alice, "Alice", RemoteControlScope.All), (expired.ViewerId, expired.Name, expired.Scope));
        // Cortado por inteiro: a tecla foi solta, o controle virtual parou e saiu, e quem não tinha prazo continua.
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        Assert.Contains(injector.Events, e => e is { Kind: RemoteInputKind.Key, VirtualKey: 0x41, Down: false });
        Assert.Equal(RemoteControlScope.Mouse, host.ScopeOf(Bob));
        Assert.Empty(host.Tick(120_000));
        // Liberar de novo sem prazo tira o prazo.
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse, expiresAtMs: 200_000);
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse);
        Assert.Empty(host.Tick(300_000));
    }

    [Fact]
    public void RevokeKeepsAGamepadTurnedOnSeparatelyButCutsMouseAndKeyboard()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", Pc);
        host.SetGamepad(Alice, "Alice", true);
        Assert.Equal(RemoteControlScope.All, host.ScopeOf(Alice));
        Assert.Single(host.Grants);
        var changed = 0;
        host.Changed += () => changed++;
        host.Revoke(Alice);
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Empty(host.Grants);
        Assert.Equal(1, changed);
        // O que veio só do "Liberar" (mesmo com o controle de jogo marcado) sai inteiro.
        host.Grant(Bob, "Bob", RemoteControlScope.All);
        host.Revoke(Bob);
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Bob));
    }

    [Fact]
    public void PanicCutsEverythingAndNothingComesBackByItself()
    {
        var pads = new Pads();
        using var host = NewHost(new Injector(), pads);
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        host.Grant(Bob, "Bob", RemoteControlScope.All);
        var changed = 0;
        host.Changed += () => changed++;
        host.RevokeAll();
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Bob));
        Assert.Empty(host.AllGrants);
        Assert.Equal(1, changed);
        Assert.Equal(0, host.Apply(Alice, [RemoteInputEvent.PadEvent(new GamepadState(0x1000, 0, 0, 0, 0, 0, 0))], 0));
        Assert.Empty(pads.Created);
        host.Tick(1_000);
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        // Sem nada para cortar, não avisa de novo.
        changed = 0;
        host.RevokeAll();
        Assert.Equal(0, changed);
        // Só uma nova liberação de quem transmite devolve (e só o que foi escolhido).
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Bob));
    }

    [Fact]
    public void HostCutOfOnePersonIncludesTheGamepadAndGrantGivesBackOnlyWhatWasChosen()
    {
        using var host = NewHost(new Injector());
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        host.Grant(Bob, "Bob", RemoteControlScope.Gamepad);
        host.Revoke(Alice, includeGamepad: true);
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Bob));
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        Assert.Equal(RemoteControlScope.Mouse, host.ScopeOf(Alice));
    }

    [Fact]
    public void GamepadOnlyCannotPressTheXboxButton()
    {
        var pads = new Pads();
        using var host = NewHost(new Injector(), pads);
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        // Guide (0x0400) abre a Game Bar e o Steam; 0x0800 não existe. A (0x1000) passa.
        host.Apply(Alice, [RemoteInputEvent.PadEvent(new GamepadState(0x1000 | 0x0400 | 0x0800, 0, 0, 0, 0, 0, 0))], 0);
        Assert.Equal((ushort)0x1000, pads.Created.Single().States.Single().Buttons);
        // Só o Guide: vira um controle parado, que nem cria o controle virtual de quem ainda não tem.
        host.Grant(Bob, "Bob", RemoteControlScope.Gamepad);
        host.Apply(Bob, [RemoteInputEvent.PadEvent(new GamepadState(0x0400, 0, 0, 0, 0, 0, 0))], 0);
        Assert.Single(pads.Created);
        // Com mouse ou teclado também liberados, o botão Xbox vale.
        host.Grant(Alice, "Alice", RemoteControlScope.Keyboard | RemoteControlScope.Gamepad);
        host.Apply(Alice, [RemoteInputEvent.PadEvent(new GamepadState(0x0400, 0, 0, 0, 0, 0, 0))], 1);
        Assert.Equal((ushort)0x0400, pads.Created[0].States[^1].Buttons);
    }

    [Fact]
    public void GamepadOnlyVirtualPadsAreCappedAndSpacedOut()
    {
        var pads = new Pads();
        using var host = NewHost(new Injector(), pads);
        var press = new GamepadState(0x1000, 0, 0, 0, 0, 0, 0);
        var people = Enumerable.Range(0, RemoteControlHost.MaxVirtualPads + 2).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in people) host.Grant(id, "x", RemoteControlScope.Gamepad);
        // Todos apertam ao mesmo tempo: só um controle virtual nasce agora (um por segundo).
        foreach (var id in people) host.Apply(id, [RemoteInputEvent.PadEvent(press)], 0);
        Assert.Single(pads.Created);
        for (var round = 0; round < people.Count + 2; round++)
        {
            Thread.Sleep(RemoteControlHost.PadCreateSpacingMs + 50);
            foreach (var id in people) host.Apply(id, [RemoteInputEvent.PadEvent(press with { LeftTrigger = (byte)(round + 1) })], round + 1);
            if (pads.Created.Count >= RemoteControlHost.MaxVirtualPads) break;
        }
        Thread.Sleep(RemoteControlHost.PadCreateSpacingMs + 50);
        foreach (var id in people) host.Apply(id, [RemoteInputEvent.PadEvent(press with { LeftTrigger = 200 })], 100);
        Assert.Equal(RemoteControlHost.MaxVirtualPads, pads.Created.Count);
    }

    [Fact]
    public void CuttingSomeoneHoldingTwoButtonsReleasesBothOnTheHost()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(30000, 30000), Down(0), Down(1)], 0);
        host.Revoke(Alice);
        var buttons = injector.Events.Where(e => e.Kind == RemoteInputKind.MouseButton).ToList();
        Assert.Equal(4, buttons.Count);
        Assert.Contains(buttons, e => e.Button == 0 && !e.Down);
        Assert.Contains(buttons, e => e.Button == 1 && !e.Down);
        // E o ponteiro real voltou para onde estava.
        Assert.Equal(((ushort)111, (ushort)222), (injector.Events[^1].X, injector.Events[^1].Y));
    }

    [Fact]
    public void AStuckHolderLosesTheTurnAfterGoingQuiet()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Grant(Bob, "Bob", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(1000, 1000), Down()], 0);
        host.Apply(Bob, [RemoteInputEvent.Move(50000, 50000)], 0);
        // Alice ainda está ativa: o clique de Bob espera.
        host.Apply(Bob, [Down()], RemoteControlHost.StaleHoldMs - 1);
        Assert.True(host.Pointers.Single(p => p.ViewerId == Alice).Holding);
        host.Apply(Bob, [Up()], RemoteControlHost.StaleHoldMs);
        // Alice ficou quieta segurando o botão: o próximo clique de Bob solta o botão dela e vale.
        injector.Events.Clear();
        host.Apply(Bob, [Down()], RemoteControlHost.StaleHoldMs + 1);
        Assert.Contains(injector.Events, e => e.Kind == RemoteInputKind.MouseButton && e.Button == 0 && !e.Down);
        Assert.True(host.Pointers.Single(p => p.ViewerId == Bob).Holding);
        Assert.Equal(RemoteInputKind.MouseButton, injector.Events[^1].Kind);
        Assert.True(injector.Events[^1].Down);
        // O "soltar" atrasado de Alice não solta o botão de Bob.
        injector.Events.Clear();
        host.Apply(Alice, [Up()], RemoteControlHost.StaleHoldMs + 2);
        Assert.Empty(injector.Events);
    }

    [Fact]
    public void ForgetRemovesEverythingIncludingTheGamepad()
    {
        using var host = NewHost(new Injector());
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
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
        Assert.Equal(GrantOutcome.NotAllowed, host.Grant(Alice, "Alice", RemoteControlScope.Gamepad));
        Assert.Equal(GrantOutcome.NotAllowed, host.SetGamepad(Alice, "Alice", true));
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

    [Fact]
    public void IfTheHostMovesTheirOwnMouseDuringAClickItIsNotPulledBack()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(30000, 40000), Down()], 0);
        // Quem transmite mexeu o próprio mouse enquanto o botão estava pressionado.
        injector.Cursor = (5000, 6000);
        injector.Events.Clear();
        host.Apply(Alice, [Up()], 1);
        // O botão foi solto, mas o ponteiro não foi puxado de volta contra a mão do host.
        Assert.Equal([RemoteInputKind.MouseButton], injector.Events.Select(e => e.Kind));
        Assert.Equal(((ushort)5000, (ushort)6000), injector.Cursor);
    }

    [Fact]
    public void AHoldWhoseReleaseWasLostEndsByItselfEvenWhileTheArrowKeepsMoving()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(30000, 40000), Down()], 0);
        // O "soltar" se perdeu, mas ela continua mexendo o mouse: nada de outra pessoa clicando para destravar.
        for (var t = 1_000; t < RemoteControlHost.MaxHoldMs; t += 1_000) host.Apply(Alice, [RemoteInputEvent.Move(30000, (ushort)(40000 + t / 10))], t);
        host.Tick(RemoteControlHost.MaxHoldMs - 1);
        Assert.Contains(host.Pointers, p => p.Holding);
        injector.Events.Clear();
        host.Tick(RemoteControlHost.MaxHoldMs);
        // Botão solto e o ponteiro real devolvido ao lugar de antes.
        Assert.Equal([RemoteInputKind.MouseButton, RemoteInputKind.MouseMove], injector.Events.Select(e => e.Kind));
        Assert.Equal(((ushort)111, (ushort)222), injector.Cursor);
        Assert.DoesNotContain(host.Pointers, p => p.Holding);
        // Mexer o mouse depois disso só mexe a seta.
        injector.Events.Clear();
        host.Apply(Alice, [RemoteInputEvent.Move(100, 100)], RemoteControlHost.MaxHoldMs + 5);
        Assert.Empty(injector.Events);
    }

    [Fact]
    public void ASilentHolderLosesTheTurnOnTheTimerEvenWithNobodyElseClicking()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse);
        host.Apply(Alice, [RemoteInputEvent.Move(30000, 40000), Down()], 0);
        injector.Events.Clear();
        host.Tick(RemoteControlHost.StaleHoldMs - 1);
        Assert.Empty(injector.Events);
        host.Tick(RemoteControlHost.StaleHoldMs);
        Assert.Equal([RemoteInputKind.MouseButton, RemoteInputKind.MouseMove], injector.Events.Select(e => e.Kind));
        Assert.Equal(((ushort)111, (ushort)222), injector.Cursor);
    }

    private static readonly GamepadState SomePad = new(0x1000, 0, 0, 0, 0, 0, 0);

    [Fact]
    public void TheHostCanTurnOnTheGamepadOfOnePersonAfterThePanicWithoutTurningItOnForEveryone()
    {
        var pads = new Pads();
        using var host = NewHost(new Injector(), pads);
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        host.Grant(Bob, "Bob", RemoteControlScope.Gamepad);
        host.RevokeAll();
        Assert.Equal(0, host.Apply(Alice, [RemoteInputEvent.PadEvent(SomePad)], 0));

        Assert.Equal(GrantOutcome.Granted, host.SetGamepad(Alice, "Alice", true));
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        Assert.Equal(1, host.Apply(Alice, [RemoteInputEvent.PadEvent(SomePad)], 10));
        Assert.Single(pads.Created);
        Assert.Single(pads.Created[0].States);
        // Bob continua cortado.
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Bob));
    }

    [Fact]
    public void ACutPersonGetsTheGamepadBackFromTheHostChoice()
    {
        var injector = new Injector();
        using var host = NewHost(injector);
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        host.Revoke(Alice, includeGamepad: true);
        Assert.Equal(0, host.Apply(Alice, [RemoteInputEvent.PadEvent(SomePad)], 0));
        host.SetGamepad(Alice, "Alice", true);
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
        // Cortar só o mouse e o teclado depois não leva o controle de jogo que o host escolheu.
        host.Grant(Alice, "Alice", RemoteControlScope.Mouse | RemoteControlScope.Gamepad);
        host.Revoke(Alice);
        Assert.Equal(RemoteControlScope.Gamepad, host.ScopeOf(Alice));
    }

    [Fact]
    public void TurningTheGamepadOffKeepsMouseAndKeyboardAndStopsTheVirtualPad()
    {
        var pads = new Pads();
        using var host = NewHost(new Injector(), pads);
        host.Grant(Alice, "Alice", Pc | RemoteControlScope.Gamepad);
        host.Apply(Alice, [RemoteInputEvent.PadEvent(SomePad)], 0);
        Assert.Single(pads.Created);
        host.SetGamepad(Alice, "Alice", false);
        Assert.Equal(Pc, host.ScopeOf(Alice));
        Assert.Equal(GamepadState.Neutral, pads.Created[0].States[^1]);
        var before = pads.Created[0].States.Count;
        // O pacote de controle de jogo não passa mais, e ele não volta sozinho.
        Assert.Equal(0, host.Apply(Alice, [RemoteInputEvent.PadEvent(SomePad)], 5));
        Assert.Equal(before, pads.Created[0].States.Count);
        host.Tick(1_000);
        Assert.Equal(Pc, host.ScopeOf(Alice));
        // Mouse e teclado seguem valendo.
        Assert.Equal(1, host.Apply(Alice, [RemoteInputEvent.Move(10, 10)], 6));
    }

    [Fact]
    public void TurningTheGamepadOffForSomeoneWithOnlyTheGamepadCutsThemAndTheCargoStillDecidesOnTurningItOn()
    {
        using var host = NewHost(new Injector());
        host.Grant(Alice, "Alice", RemoteControlScope.Gamepad);
        host.SetGamepad(Alice, "Alice", false);
        Assert.Equal(RemoteControlScope.None, host.ScopeOf(Alice));
        using var strict = NewHost(new Injector(), authority: new Nobody());
        Assert.Equal(GrantOutcome.NotAllowed, strict.SetGamepad(Alice, "Alice", true));
        Assert.Equal(RemoteControlScope.None, strict.ScopeOf(Alice));
    }

    private sealed class Nobody : IRemoteControlAuthority
    {
        public bool MayRequestRemoteControl(Guid? member) => false;
    }
}
