using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

/// <summary>Onde está o player agora (atualizado pela interface): o que os ganchos do mouse e do teclado consultam.</summary>
/// <param name="Window">A janela de cima que mostra o player (a própria ou a do ScreenFlow, no modo janela única).</param>
/// <param name="View">A área do player na tela, em pixels físicos.</param>
/// <param name="PassThrough">Partes da tela onde o clique fica com quem assiste (a barra de controles do player, quando aparece).</param>
/// <param name="KeysToHost">
/// (1.7.0) O foco do teclado está no player. Na chamada o chat e os outros quadros ficam na mesma janela: com o foco num
/// deles, o que a pessoa digita fica no PC dela e não vai para o host.
/// </param>
internal sealed record CaptureGeometry(nint Window, ScreenRect View, int VideoWidth, int VideoHeight, ScreenRect[] PassThrough, bool KeysToHost = true);

/// <summary>
/// (1.6.0) Lado de quem assiste do controle remoto: enquanto o host deixa e a pessoa ligou "Controlar", pega o mouse sobre o
/// vídeo, o teclado e o controle de jogo (XInput) e manda tudo selado para o host. Só funciona com o player na frente; ao
/// sair da frente, apertar a tecla de saída (Ctrl+Alt+Home) ou o host cortar, para e manda soltar tudo.
/// O teclado e os cliques sobre o vídeo não chegam ao PC de quem assiste enquanto está controlando.
/// </summary>
/// <remarks>
/// (1.6.3) Os ganchos rodam numa thread própria, sem tocar na interface: na thread da interface (ocupada desenhando o
/// vídeo) o mouse do PC inteiro ficava travando, e o Windows desliga sem aviso um gancho que demora para responder.
/// A posição do player chega pronta em <see cref="CaptureGeometry"/>. Só pega o que o host liberou: com só o controle de
/// jogo liberado, o teclado e o mouse continuam do PC de quem assiste.
/// </remarks>
internal sealed class RemoteInputCapture : IDisposable
{
    private const int WhKeyboardLl = 13, WhMouseLl = 14, WmQuit = 0x12;
    private const int WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202, WmRButtonDown = 0x204, WmRButtonUp = 0x205,
        WmMButtonDown = 0x207, WmMButtonUp = 0x208, WmMouseWheel = 0x20A, WmXButtonDown = 0x20B, WmXButtonUp = 0x20C, WmMouseHWheel = 0x20E,
        WmKeyDown = 0x100, WmKeyUp = 0x101, WmSysKeyDown = 0x104, WmSysKeyUp = 0x105;
    private const uint KeyInjected = 0x10, KeyExtended = 0x1, MouseInjected = 0x1;
    private const int VkControl = 0x11, VkMenu = 0x12, VkHome = 0x24;

    /// <summary>Só um player controla por vez (com vários abertos em grade, o teclado iria para todos).</summary>
    private static RemoteInputCapture? _active;

    private readonly ViewerSession _session;
    private readonly Dispatcher _dispatcher;
    private readonly Action _stopped;
    private readonly ConcurrentQueue<RemoteInputEvent> _queue = new();
    private readonly HookProc _keyboardProc, _mouseProc;
    private readonly bool[] _buttonsDown = new bool[5];
    private readonly GamepadSampler _pad = new();
    private volatile CaptureGeometry? _geometry;
    private CancellationTokenSource? _cancel;
    private Task? _sender;
    private Thread? _hookThread;
    private volatile uint _hookThreadId;
    private long _pendingMove = -1;
    private volatile bool _wasForeground;
    private bool _wasKeys;
    private int _padIndex = -1;
    private long _nextPadScan;

    public RemoteInputCapture(ViewerSession session, Dispatcher dispatcher, Action stopped)
    {
        _session = session;
        _dispatcher = dispatcher;
        _stopped = stopped;
        _keyboardProc = KeyboardHook;
        _mouseProc = MouseHook;
    }

    public bool Running => _cancel is not null;

    /// <summary>
    /// (1.7.5) Só o controle de jogo (sem ganchos de mouse e teclado): é o que vale sempre para quem assiste, sem pedir ao host.
    /// Mouse e teclado do PC de quem assiste não são tocados.
    /// </summary>
    public bool GamepadOnly { get; private set; }

    /// <summary>Alguma captura (de teclado e mouse, ou só do controle de jogo) está rodando agora, neste ou em outro player.</summary>
    public static bool AnyRunning => _active is not null;

    /// <summary>A pessoa apertou Ctrl+Alt+Home (na thread da interface, antes de parar).</summary>
    public event Action? ExitPressed;

    /// <summary>
    /// (1.7.0) Clicou no vídeo com o foco do teclado fora do player (o clique não chega à interface, ele vai para o host):
    /// na thread da interface, o player pega o foco para o teclado voltar a ir para o host.
    /// </summary>
    public event Action? VideoClicked;

    /// <summary>Atualiza onde está o player (na thread da interface, sempre que ele muda de lugar ou de tamanho).</summary>
    public void Update(CaptureGeometry? geometry) => _geometry = geometry;

    /// <summary>Começa a capturar. Na thread da interface.</summary>
    public bool Start(CaptureGeometry? geometry, bool gamepadOnly = false)
    {
        if (Running) return true;
        // O controle de jogo sozinho não toma o lugar de ninguém (nem de outro player): só a captura completa faz isso.
        if (gamepadOnly && _active is not null) return false;
        if (_active is { } other && !ReferenceEquals(other, this)) other.Stop();
        GamepadOnly = gamepadOnly;
        _active = this;
        _geometry = geometry;
        _cancel = new CancellationTokenSource();
        _pad.Reset();
        if (!gamepadOnly)
        {
            var ready = new ManualResetEventSlim();
            _hookThread = new Thread(() => HookLoop(ready)) { IsBackground = true, Name = "ScreenFlow-controle-remoto", Priority = ThreadPriority.AboveNormal };
            _hookThread.Start();
            ready.Wait(TimeSpan.FromSeconds(2));
        }
        var token = _cancel.Token;
        _sender = Task.Run(() => SendLoopAsync(token));
        return true;
    }

    public void Stop()
    {
        if (_cancel is null) return;
        _cancel.Cancel();
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WmQuit, 0, 0);
        _hookThread?.Join(TimeSpan.FromSeconds(1));
        try { _sender?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        // Solta tudo no PC do host (os envios são em ordem: este vai depois de tudo que já saiu).
        _queue.Clear();
        _ = _session.SendControlInputAsync([RemoteInputEvent.ReleaseAll]);
        Array.Clear(_buttonsDown);
        _pad.Reset();
        _cancel.Dispose();
        _cancel = null;
        _sender = null;
        _hookThread = null;
        _hookThreadId = 0;
        if (ReferenceEquals(_active, this)) _active = null;
        _stopped();
    }

    public void Dispose() => Stop();

    private void HookLoop(ManualResetEventSlim ready)
    {
        _hookThreadId = GetCurrentThreadId();
        var module = GetModuleHandle(null);
        var keyboard = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
        var mouse = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
        if (keyboard == 0 || mouse == 0) Log.Warn($"Controle remoto: o Windows não deixou capturar o teclado ou o mouse (erro {Marshal.GetLastWin32Error()}).");
        ready.Set();
        while (GetMessage(out _, 0, 0, 0) > 0) { }
        if (keyboard != 0) UnhookWindowsHookEx(keyboard);
        if (mouse != 0) UnhookWindowsHookEx(mouse);
    }

    private RemoteControlScope Scope => _session.ControlScope;

    private bool InForeground(CaptureGeometry? geometry) => geometry is not null && GetForegroundWindow() == geometry.Window;

    /// <summary>(1.7.0) O teclado vai para o host: o player está na frente e com o foco do teclado.</summary>
    private bool KeysToHost(CaptureGeometry? geometry) => InForeground(geometry) && geometry!.KeysToHost;

    // ───────────────────────── Teclado ─────────────────────────

    private nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        var geometry = _geometry;
        if (code < 0 || !Running || !InForeground(geometry)) return CallNextHookEx(0, code, wParam, lParam);
        var data = Marshal.PtrToStructure<KbdLlHook>(lParam);
        if ((data.Flags & KeyInjected) != 0) return CallNextHookEx(0, code, wParam, lParam);
        var message = (int)wParam;
        var down = message is WmKeyDown or WmSysKeyDown;
        if (!down && message is not (WmKeyUp or WmSysKeyUp)) return CallNextHookEx(0, code, wParam, lParam);
        var vk = (int)data.VirtualKey;
        // Ctrl+Alt+Home: a saída. Nunca vai para o host (e vale mesmo com só o controle de jogo liberado).
        if (down && vk == VkHome && (GetAsyncKeyState(VkControl) & 0x8000) != 0 && (GetAsyncKeyState(VkMenu) & 0x8000) != 0)
        {
            _dispatcher.BeginInvoke(() =>
            {
                ExitPressed?.Invoke();
                Stop();
            });
            return 1;
        }
        // Sem o teclado liberado, a tecla fica no PC de quem assiste.
        if (!Scope.HasFlag(RemoteControlScope.Keyboard)) return CallNextHookEx(0, code, wParam, lParam);
        // (1.7.0) Foco no chat da chamada (ou noutro quadro): a tecla fica com quem assiste, não vai parar no PC do host.
        if (!geometry!.KeysToHost) return CallNextHookEx(0, code, wParam, lParam);
        if (vk is > 0 and < 256)
        {
            _queue.Enqueue(RemoteInputEvent.KeyEvent((ushort)vk, (ushort)data.ScanCode, down, (data.Flags & KeyExtended) != 0));
        }
        return 1;
    }

    // ───────────────────────── Mouse ─────────────────────────

    private nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code < 0 || !Running || !Scope.HasFlag(RemoteControlScope.Mouse)) return CallNextHookEx(0, code, wParam, lParam);
        var data = Marshal.PtrToStructure<MsLlHook>(lParam);
        if ((data.Flags & MouseInjected) != 0) return CallNextHookEx(0, code, wParam, lParam);
        var geometry = _geometry;
        var message = (int)wParam;
        var point = InForeground(geometry) && !Over(geometry!.PassThrough, data.X, data.Y)
            ? RemoteInputMapping.VideoPoint(data.X, data.Y, geometry.View, geometry.VideoWidth, geometry.VideoHeight)
            : null;

        if (message == WmMouseMove)
        {
            // O ponteiro de quem assiste anda normalmente; o do host segue a posição sobre o vídeo.
            if (point is { } p) Interlocked.Exchange(ref _pendingMove, ((long)p.X << 16) | p.Y);
            return CallNextHookEx(0, code, wParam, lParam);
        }
        var (button, down) = message switch
        {
            WmLButtonDown => (0, true), WmLButtonUp => (0, false),
            WmRButtonDown => (1, true), WmRButtonUp => (1, false),
            WmMButtonDown => (2, true), WmMButtonUp => (2, false),
            WmXButtonDown => (((data.MouseData >> 16) & 0xFFFF) == 1 ? 3 : 4, true),
            WmXButtonUp => (((data.MouseData >> 16) & 0xFFFF) == 1 ? 3 : 4, false),
            _ => (-1, false),
        };
        if (button >= 0)
        {
            // O botão que desceu no vídeo sobe no vídeo mesmo que o mouse tenha saído.
            if (down && point is null) return CallNextHookEx(0, code, wParam, lParam);
            if (!down && !_buttonsDown[button]) return CallNextHookEx(0, code, wParam, lParam);
            _buttonsDown[button] = down;
            // O clique vai no lugar certo: a posição vai antes do botão.
            if (point is { } at) _queue.Enqueue(RemoteInputEvent.Move(at.X, at.Y));
            // (1.7.0) Clicou no vídeo com o foco em outro lugar (o chat da chamada): o player pega o foco de volta.
            if (down && point is not null && !geometry!.KeysToHost) _dispatcher.BeginInvoke(() => VideoClicked?.Invoke());
            _queue.Enqueue(RemoteInputEvent.MouseButtonEvent(button, down));
            return 1;
        }
        if (message is WmMouseWheel or WmMouseHWheel && point is not null)
        {
            var delta = (short)((data.MouseData >> 16) & 0xFFFF);
            if (delta != 0) _queue.Enqueue(RemoteInputEvent.WheelEvent(delta, message == WmMouseHWheel));
            return 1;
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private static bool Over(ScreenRect[] areas, int x, int y)
    {
        foreach (var r in areas)
            if (!r.IsEmpty && x >= r.X && y >= r.Y && x < r.Right && y < r.Bottom) return true;
        return false;
    }

    // ───────────────────────── Envio e controle de jogo ─────────────────────────

    private async Task SendLoopAsync(CancellationToken token)
    {
        var batch = new List<RemoteInputEvent>(RemoteInputCodec.MaxEventsPerPacket);
        while (!token.IsCancellationRequested)
        {
            // (1.7.5) O controle de jogo sozinho fica ligado enquanto se assiste: sem controle plugado (ou com o player atrás de outra janela)
            // não precisa acordar 125 vezes por segundo; com controle e player na frente, o ritmo é o de sempre.
            var idle = GamepadOnly && (_padIndex < 0 || !InForeground(_geometry));
            try { await Task.Delay(idle ? 250 : 8, token); } catch (OperationCanceledException) { return; }
            var foreground = InForeground(_geometry);
            var keys = KeysToHost(_geometry);
            if (_wasKeys && !keys && foreground)
            {
                // (1.7.0) O foco saiu do player (foi para o chat da chamada): solta no host as teclas que estavam apertadas.
                // Vai no fim da fila, depois das teclas que já estavam esperando (a repetição de uma tecla segurada que
                // chegasse depois do "soltar tudo" deixaria a tecla presa no host).
                _queue.Enqueue(RemoteInputEvent.ReleaseAll);
            }
            _wasKeys = keys;
            if (_wasForeground && !foreground)
            {
                // O player saiu da frente: solta tudo no host e esquece o que estava pressionado.
                _queue.Clear();
                Interlocked.Exchange(ref _pendingMove, -1);
                Array.Clear(_buttonsDown);
                _pad.Reset();
                await _session.SendControlInputAsync([RemoteInputEvent.ReleaseAll]);
            }
            _wasForeground = foreground;
            if (!foreground) { _queue.Clear(); continue; }

            if (Scope.HasFlag(RemoteControlScope.Gamepad) && _pad.Next(ReadPad()) is { } pad) _queue.Enqueue(RemoteInputEvent.PadEvent(pad));
            var move = Interlocked.Exchange(ref _pendingMove, -1);
            // O movimento vai antes do que chegou depois dele (o clique já leva a própria posição).
            if (move >= 0) batch.Add(RemoteInputEvent.Move((ushort)(move >> 16), (ushort)(move & 0xFFFF)));
            while (_queue.TryDequeue(out var e))
            {
                batch.Add(e);
                if (batch.Count == RemoteInputCodec.MaxEventsPerPacket) { await _session.SendControlInputAsync(batch); batch.Clear(); }
            }
            if (batch.Count > 0) { await _session.SendControlInputAsync(batch); batch.Clear(); }
        }
    }

    /// <summary>O primeiro controle de jogo ligado no PC de quem assiste (XInput: Xbox e os compatíveis). Null: nenhum.</summary>
    private GamepadState? ReadPad()
    {
        try
        {
            if (_padIndex >= 0 && XInputGetState(_padIndex, out var current) == 0) return ToState(current);
            // Sem controle ligado, procurar nas 4 portas a cada 8 ms pesa (o XInput é lento para as portas vazias): olha a cada 1 s.
            var now = Environment.TickCount64;
            if (_padIndex < 0 && now < _nextPadScan) return null;
            _nextPadScan = now + 1_000;
            for (var i = 0; i < 4; i++)
                if (XInputGetState(i, out var state) == 0) { _padIndex = i; return ToState(state); }
            _padIndex = -1;
            return null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>Tem um controle de jogo ligado agora (para o pedido já dizer ao host se é para liberar o controle virtual).</summary>
    public static bool GamepadConnected()
    {
        try
        {
            for (var i = 0; i < 4; i++)
                if (XInputGetState(i, out _) == 0) return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { }
        return false;
    }

    private static GamepadState ToState(XInputState s)
        => new(s.Gamepad.Buttons, s.Gamepad.LeftTrigger, s.Gamepad.RightTrigger, s.Gamepad.ThumbLX, s.Gamepad.ThumbLY, s.Gamepad.ThumbRX, s.Gamepad.ThumbRY);

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)] private struct KbdLlHook { public uint VirtualKey, ScanCode, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MsLlHook { public int X, Y; public uint MouseData, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputGamepad { public ushort Buttons; public byte LeftTrigger, RightTrigger; public short ThumbLX, ThumbLY, ThumbRX, ThumbRY; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputState { public uint PacketNumber; public XInputGamepad Gamepad; }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Hwnd; public uint Message; public nint WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("xinput1_4.dll")] private static extern int XInputGetState(int index, out XInputState state);
}
