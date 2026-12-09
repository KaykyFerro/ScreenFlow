using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Infrastructure.Control;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

public static partial class SelfTest
{
    private sealed class RecordingInjector : IInputInjector
    {
        public ConcurrentQueue<RemoteInputEvent> Events { get; } = new();
        public void Inject(RemoteInputEvent e) => Events.Enqueue(e);
    }

    private sealed class RecordingPads : IVirtualPadFactory
    {
        public ConcurrentQueue<GamepadState> States { get; } = new();
        public bool DriverAvailable => true;
        public IVirtualPad? Create() => new Pad(States);
        public void Dispose() { }

        private sealed class Pad(ConcurrentQueue<GamepadState> states) : IVirtualPad
        {
            public void Submit(GamepadState state) => states.Enqueue(state);
            public void Dispose() { }
        }
    }

    private sealed class NobodyMayAsk : IRemoteControlAuthority
    {
        public bool MayRequestRemoteControl(Guid? member) => false;
    }

    /// <summary>
    /// (1.6.3) O controle remoto do PC de ponta a ponta pela rede (127.0.0.1), com um injetor que só anota no lugar do
    /// Windows: quem assiste pede, o host recebe o pedido, libera, a entrada selada chega na ordem (teclado, mouse e
    /// controle de jogo, inclusive com envios ao mesmo tempo), "soltar tudo" solta o que estava apertado, o corte chega a
    /// quem assiste e um pedido recusado pelo cargo recebe resposta.
    /// </summary>
    private static async Task<bool> PcControlTestAsync(HostSession host, ViewerSession viewer, Action<string> line)
    {
        var injector = new RecordingInjector();
        var pads = new RecordingPads();
        var previous = host.RemoteInput;
        using var control = new RemoteControlHost(injector, pads);
        host.RemoteInput = control;
        var asked = new TaskCompletionSource<RemoteControlRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAsked(RemoteControlRequest request) => asked.TrySetResult(request);
        host.ControlRequested += OnAsked;
        string? lastNote = null;
        void OnControl(RemoteControlScope scope, string? note) => lastNote = note ?? lastNote;
        viewer.ControlChanged += OnControl;
        try
        {
            if (!viewer.ControlAvailable)
            {
                line("FALHOU: o viewer não vê o controle remoto do host.");
                return false;
            }
            // (Segurança) Nada vale sem o "sim" de quem transmite: nem o controle de jogo (de 1.7.5 a 1.7.8 valia sem pedir).
            var firstPad = new GamepadState(0x2000, 7, 0, 0, 0, 0, 0);
            await Task.Delay(400);
            await viewer.SendControlInputAsync([RemoteInputEvent.PadEvent(firstPad)]);
            await viewer.SendControlInputAsync([RemoteInputEvent.KeyEvent(0x5A, 0x2C, true, false), RemoteInputEvent.Move(100, 100), RemoteInputEvent.MouseButtonEvent(0, true)]);
            await Task.Delay(400);
            var padWithoutGrant = viewer.ControlScope != RemoteControlScope.None || !pads.States.IsEmpty;
            var sentWithoutGrant = injector.Events.Any(e => e.Kind is RemoteInputKind.Key or RemoteInputKind.MouseMove or RemoteInputKind.MouseButton);
            line($"Controle remoto: controle de jogo {(padWithoutGrant ? "LIGOU sem liberação" : "barrado sem liberação")}; teclado e mouse {(sentWithoutGrant ? "VAZARAM sem liberação" : "ficaram barrados sem liberação")}.");
            if (padWithoutGrant)
            {
                line("FALHOU: o controle de jogo não pode valer sem o \"sim\" de quem transmite.");
                return false;
            }
            var requested = await viewer.RequestControlAsync(wantsGamepad: true);
            var request = await asked.Task.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null);
            line($"Controle remoto: pedido {(requested && request is not null ? "chegou ao host" : "não chegou")} (pediu: {request?.Scopes.ToString() ?? "nada"}).");
            if (sentWithoutGrant || request is null || request.Scopes != RemoteControlScope.All)
            {
                line(sentWithoutGrant ? "FALHOU: teclado ou mouse passaram sem liberação." : "FALHOU: o pedido de controle não chegou ao host com o que foi pedido.");
                return false;
            }

            var outcome = host.GrantControl(request.ViewerId, RemoteControlScope.All);
            var granted = await WaitAsync(() => viewer.ControlScope == RemoteControlScope.All, 5);
            var pad = new GamepadState(0x1000, 0, 255, 12000, -8000, 0, 0);
            var ok = outcome == GrantOutcome.Granted && granted
                     && await viewer.SendControlInputAsync([RemoteInputEvent.Move(32768, 32768), RemoteInputEvent.MouseButtonEvent(0, true), RemoteInputEvent.MouseButtonEvent(0, false)])
                     && await viewer.SendControlInputAsync([RemoteInputEvent.PadEvent(pad)])
                     && await viewer.SendControlInputAsync([RemoteInputEvent.KeyEvent(0x10, 0x2A, true, false)]);
            // Vários envios ao mesmo tempo: o host só aceita número maior que o último, então todos têm de sair em ordem.
            var parallel = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
                viewer.SendControlInputAsync([RemoteInputEvent.KeyEvent((ushort)(0x41 + i), 0, true, false), RemoteInputEvent.KeyEvent((ushort)(0x41 + i), 0, false, false)]))));
            ok &= parallel.All(sent => sent) && await viewer.SendControlInputAsync([RemoteInputEvent.ReleaseAll]);
            await WaitAsync(() => injector.Events.Count(e => e.Kind == RemoteInputKind.Key) >= 50, 5);
            var events = injector.Events.ToArray();
            var keys = events.Count(e => e.Kind == RemoteInputKind.Key && e.VirtualKey is >= 0x41 and < 0x41 + 24);
            var clicks = events.Count(e => e.Kind == RemoteInputKind.MouseButton);
            var shiftReleased = events.Any(e => e.Kind == RemoteInputKind.Key && e.VirtualKey == 0x10 && !e.Down);
            var states = pads.States.ToArray();
            line($"Controle remoto: liberado ({outcome}); o host executou {events.Length} evento(s): {keys}/48 teclas dos envios simultâneos, " +
                 $"{clicks} clique(s), Shift solto pelo \"soltar tudo\": {(shiftReleased ? "sim" : "não")}, controle de jogo: {states.Length} estado(s).");
            ok &= keys == 48 && clicks == 2 && shiftReleased && states.Contains(pad) && states[^1].IsNeutral;

            host.RevokeControl(request.ViewerId);
            // O que o "Liberar" deu sai inteiro (o controle de jogo só fica quando foi ligado à parte).
            var revoked = await WaitAsync(() => viewer.ControlScope == RemoteControlScope.None, 5);
            var keysBefore = injector.Events.Count(e => e.Kind == RemoteInputKind.Key && e.VirtualKey == 0x5A);
            await viewer.SendControlInputAsync([RemoteInputEvent.KeyEvent(0x5A, 0x2C, true, false)]);
            await Task.Delay(400);
            var blockedAfter = injector.Events.Count(e => e.Kind == RemoteInputKind.Key && e.VirtualKey == 0x5A) == keysBefore;
            ok &= revoked && blockedAfter;

            // (Segurança) A tecla de pânico corta até o controle de jogo, e nada volta sozinho: só uma nova liberação do host.
            host.RevokeAllControl();
            var panicCut = await WaitAsync(() => viewer.ControlScope == RemoteControlScope.None, 5);
            var padsBefore = pads.States.Count;
            await viewer.SendControlInputAsync([RemoteInputEvent.PadEvent(firstPad)]);
            await Task.Delay(400);
            var padBlocked = pads.States.Count == padsBefore && viewer.ControlScope == RemoteControlScope.None;
            host.GrantControl(request.ViewerId, RemoteControlScope.Gamepad);
            var padBack = await WaitAsync(() => viewer.ControlScope == RemoteControlScope.Gamepad, 5);
            line($"Controle remoto: pânico {(panicCut && padBlocked ? "cortou até o controle de jogo" : "NÃO cortou o controle de jogo")}; liberar de novo {(padBack ? "devolveu" : "não devolveu")} só o controle de jogo.");
            ok &= panicCut && padBlocked && padBack;

            // O cargo não deixa: o pedido recebe resposta (antes ficava "pedido enviado" para sempre).
            using var denied = new RemoteControlHost(injector, pads, new NobodyMayAsk());
            host.RemoteInput = denied;
            lastNote = null;
            await viewer.RequestControlAsync(wantsGamepad: false);
            var answered = await WaitAsync(() => lastNote == ControlGrantMessage.NoteNotAllowed, 5);
            ok &= answered;
            line($"Controle remoto: corte {(revoked ? "chegou" : "não chegou")} ao viewer; pedido recusado pelo cargo {(answered ? "recebeu resposta" : "ficou sem resposta")}.");
            line(ok ? "PASSOU: pedir, liberar, controlar (teclado, mouse e controle de jogo), soltar tudo e cortar funcionaram pela rede."
                    : "FALHOU: o controle remoto do PC não fez o caminho completo.");
            return ok;
        }
        finally
        {
            host.ControlRequested -= OnAsked;
            viewer.ControlChanged -= OnControl;
            host.RevokeAllControl();
            host.RemoteInput = previous;
        }
    }

    /// <summary>
    /// (1.6.3) O mouse de verdade: o SendInput do controle remoto leva o ponteiro para o pixel certo da área de trabalho
    /// inteira (vários monitores e DPI), pela mesma conta usada com quem controla. Onde o Windows não aceita entrada
    /// (sem área de trabalho interativa), o teste é pulado e diz isso.
    /// </summary>
    private static bool SendInputMouseTest(Action<string> line)
    {
        try
        {
            var desk = ScreenAreas.VirtualScreen();
            if (desk.IsEmpty || !GetCursorPos(out var before))
            {
                line("PULADO: sem área de trabalho para testar o mouse do controle remoto.");
                return true;
            }
            var area = new RemoteInputArea(desk, desk);
            var injector = new SendInputInjector();
            var ok = true;
            var results = new List<string>();
            foreach (var (fx, fy) in new[] { (0.25, 0.25), (0.5, 0.5), (0.8, 0.7) })
            {
                var x = (ushort)(fx * 65535);
                var y = (ushort)(fy * 65535);
                if (area.Map(x, y) is not { } at) { ok = false; continue; }
                var expected = area.ToPixels(at.X, at.Y);
                injector.Inject(RemoteInputEvent.Move(at.X, at.Y) with { VirtualDesk = true });
                if (!SendInputInjector.LastSendSucceeded)
                {
                    line("PULADO: o Windows desta máquina não aceita entrada simulada (sem sessão interativa).");
                    return true;
                }
                Thread.Sleep(30);
                GetCursorPos(out var now);
                results.Add($"({expected.X},{expected.Y})→({now.X},{now.Y})");
                ok &= Math.Abs(now.X - expected.X) <= 1 && Math.Abs(now.Y - expected.Y) <= 1;
            }
            SetCursorPos(before.X, before.Y);
            line($"Controle remoto, mouse de verdade na área de trabalho {desk.Width}×{desk.Height} em ({desk.X},{desk.Y}): {string.Join(", ", results)}.");
            line(ok ? "PASSOU: o SendInput levou o ponteiro ao pixel calculado." : "FALHOU: o ponteiro não foi para onde devia.");
            return ok;
        }
        catch (Exception exception)
        {
            line($"FALHOU com erro no mouse do controle remoto: {exception.Message}");
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
