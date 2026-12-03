using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) Lado de quem assiste do controle remoto: enquanto o host deixa e a pessoa ligou "Controlar", pega o mouse sobre o
/// vídeo, o teclado e o controle de jogo (XInput) e manda tudo selado para o host. Só funciona com o player na frente; ao
/// sair da frente, soltar a tecla de saída (Ctrl+Alt+Home) ou o host cortar, para e manda soltar tudo.
/// O teclado e os cliques sobre o vídeo não chegam ao PC de quem assiste enquanto está controlando.
/// </summary>
internal sealed class RemoteInputCapture : IDisposable
{
    private const int WhKeyboardLl = 13, WhMouseLl = 14;
    private const int WmMouseMove = 0x200, WmLButtonDown = 0x201, WmLButtonUp = 0x202, WmRButtonDown = 0x204, WmRButtonUp = 0x205,
        WmMButtonDown = 0x207, WmMButtonUp = 0x208, WmMouseWheel = 0x20A, WmXButtonDown = 0x20B, WmXButtonUp = 0x20C, WmMouseHWheel = 0x20E,
        WmKeyDown = 0x100, WmKeyUp = 0x101, WmSysKeyDown = 0x104, WmSysKeyUp = 0x105;
    private const uint KeyInjected = 0x10, KeyExtended = 0x1;
    private const int VkControl = 0x11, VkMenu = 0x12, VkHome = 0x24;

    private readonly ViewerSession _session;
    private readonly Func<(int X, int Y, int Width, int Height)?> _videoArea;
    private readonly Func<nint> _windowHandle;
    private readonly Action _stopped;
    private readonly ConcurrentQueue<RemoteInputEvent> _queue = new();
    private readonly HookProc _keyboardProc, _mouseProc;
    private readonly bool[] _keysDown = new bool[256];
    private readonly bool[] _buttonsDown = new bool[5];
    private nint _keyboardHook, _mouseHook;
    private CancellationTokenSource? _cancel;
    private Task? _sender;
    private long _pendingMove = -1;
    private volatile bool _wasForeground;
    private GamepadState _lastPad;

    public RemoteInputCapture(ViewerSession session, Func<(int X, int Y, int Width, int Height)?> videoArea, Func<nint> windowHandle, Action stopped)
    {
        _session = session;
        _videoArea = videoArea;
        _windowHandle = windowHandle;
        _stopped = stopped;
        _keyboardProc = KeyboardHook;
        _mouseProc = MouseHook;
    }

    public bool Running => _cancel is not null;

    /// <summary>Precisa rodar na thread da interface (os ganchos do Windows usam o laço de mensagens dela).</summary>
    public void Start()
    {
        if (Running) return;
        _cancel = new CancellationTokenSource();
        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
        if (_keyboardHook == 0 || _mouseHook == 0) Log.Warn("Controle remoto: o Windows não deixou capturar o teclado ou o mouse.");
        var token = _cancel.Token;
        _sender = Task.Run(() => SendLoopAsync(token));
    }

    public void Stop()
    {
        if (_cancel is null) return;
        _cancel.Cancel();
        Unhook();
        try { _sender?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        // Solta tudo no PC do host.
        _queue.Clear();
        _ = _session.SendControlInputAsync([RemoteInputEvent.ReleaseAll]);
        Array.Clear(_keysDown);
        Array.Clear(_buttonsDown);
        _lastPad = default;
        _cancel.Dispose();
        _cancel = null;
        _sender = null;
        _stopped();
    }

    public void Dispose() => Stop();

    private void Unhook()
    {
        if (_keyboardHook != 0) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != 0) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = _mouseHook = 0;
    }

    private bool InForeground => GetForegroundWindow() == _windowHandle();

    // ───────────────────────── Teclado ─────────────────────────

    private nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        if (code < 0 || !Running || !InForeground) return CallNextHookEx(0, code, wParam, lParam);
        var data = Marshal.PtrToStructure<KbdLlHook>(lParam);
        if ((data.Flags & KeyInjected) != 0) return CallNextHookEx(0, code, wParam, lParam);
        var message = (int)wParam;
        var down = message is WmKeyDown or WmSysKeyDown;
        if (!down && message is not (WmKeyUp or WmSysKeyUp)) return CallNextHookEx(0, code, wParam, lParam);
        var vk = (int)data.VirtualKey;
        // Ctrl+Alt+Home: a saída. Nunca vai para o host.
        if (down && vk == VkHome && (GetAsyncKeyState(VkControl) & 0x8000) != 0 && (GetAsyncKeyState(VkMenu) & 0x8000) != 0)
        {
            _ = Task.Run(() => System.Windows.Application.Current?.Dispatcher.BeginInvoke(Stop));
            return 1;
        }
        if (vk is > 0 and < 256)
        {
            _keysDown[vk] = down;
            _queue.Enqueue(RemoteInputEvent.KeyEvent((ushort)vk, (ushort)data.ScanCode, down, (data.Flags & KeyExtended) != 0));
        }
        return 1;
    }

    // ───────────────────────── Mouse ─────────────────────────

    private nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code < 0 || !Running) return CallNextHookEx(0, code, wParam, lParam);
        var data = Marshal.PtrToStructure<MsLlHook>(lParam);
        if ((data.Flags & 1) != 0) return CallNextHookEx(0, code, wParam, lParam);
        var message = (int)wParam;
        var inside = InForeground && Normalize(data.X, data.Y) is not null;

        if (message == WmMouseMove)
        {
            if (inside && Normalize(data.X, data.Y) is { } point) Interlocked.Exchange(ref _pendingMove, ((long)point.X << 16) | point.Y);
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
            if (down && !inside) return CallNextHookEx(0, code, wParam, lParam);
            if (!down && !_buttonsDown[button]) return CallNextHookEx(0, code, wParam, lParam);
            _buttonsDown[button] = down;
            _queue.Enqueue(RemoteInputEvent.MouseButtonEvent(button, down));
            return 1;
        }
        if (message is WmMouseWheel or WmMouseHWheel && inside)
        {
            var delta = (short)((data.MouseData >> 16) & 0xFFFF);
            if (delta != 0) _queue.Enqueue(RemoteInputEvent.WheelEvent(delta, message == WmMouseHWheel));
            return 1;
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    /// <summary>A posição na tela do PC (pixels) vira 0..65535 sobre o vídeo (descontando as faixas pretas). Null: fora do vídeo.</summary>
    private (ushort X, ushort Y)? Normalize(int screenX, int screenY)
    {
        if (_videoArea() is not { Width: > 0, Height: > 0 } area) return null;
        var (x, y, w, h) = (area.X, area.Y, area.Width, area.Height);
        if (_session.Config is { Width: > 0, Height: > 0 } config)
        {
            var scale = Math.Min(w / (double)config.Width, h / (double)config.Height);
            var vw = config.Width * scale;
            var vh = config.Height * scale;
            x += (int)((w - vw) / 2);
            y += (int)((h - vh) / 2);
            (w, h) = ((int)vw, (int)vh);
            if (w <= 0 || h <= 0) return null;
        }
        if (screenX < x || screenY < y || screenX >= x + w || screenY >= y + h) return null;
        return ((ushort)((screenX - x) * 65535L / Math.Max(1, w - 1)), (ushort)((screenY - y) * 65535L / Math.Max(1, h - 1)));
    }

    // ───────────────────────── Envio e controle de jogo ─────────────────────────

    private async Task SendLoopAsync(CancellationToken token)
    {
        var batch = new List<RemoteInputEvent>(RemoteInputCodec.MaxEventsPerPacket);
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(8, token); } catch (OperationCanceledException) { return; }
            var foreground = InForeground;
            if (_wasForeground && !foreground)
            {
                // O player saiu da frente: solta tudo no host e esquece o que estava pressionado.
                _queue.Clear();
                Array.Clear(_keysDown);
                Array.Clear(_buttonsDown);
                _lastPad = default;
                await _session.SendControlInputAsync([RemoteInputEvent.ReleaseAll]);
            }
            _wasForeground = foreground;
            if (!foreground) { _queue.Clear(); continue; }

            if (_session.ControlScope.HasFlag(RemoteControlScope.Gamepad) && ReadPad() is { } pad && pad != _lastPad)
            {
                _lastPad = pad;
                _queue.Enqueue(RemoteInputEvent.PadEvent(pad));
            }
            var move = Interlocked.Exchange(ref _pendingMove, -1);
            if (move >= 0) _queue.Enqueue(RemoteInputEvent.Move((ushort)(move >> 16), (ushort)(move & 0xFFFF)));
            while (_queue.TryDequeue(out var e))
            {
                batch.Add(e);
                if (batch.Count == RemoteInputCodec.MaxEventsPerPacket) { await _session.SendControlInputAsync(batch); batch.Clear(); }
            }
            if (batch.Count > 0) { await _session.SendControlInputAsync(batch); batch.Clear(); }
        }
    }

    private int _padIndex = -1;

    private GamepadState? ReadPad()
    {
        try
        {
            if (_padIndex >= 0 && XInputGetState(_padIndex, out var current) == 0) return ToState(current);
            for (var i = 0; i < 4; i++)
                if (XInputGetState(i, out var state) == 0) { _padIndex = i; return ToState(state); }
            _padIndex = -1;
            return null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static GamepadState ToState(XInputState s)
        => new(s.Gamepad.Buttons, s.Gamepad.LeftTrigger, s.Gamepad.RightTrigger, s.Gamepad.ThumbLX, s.Gamepad.ThumbLY, s.Gamepad.ThumbRX, s.Gamepad.ThumbRY);

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)] private struct KbdLlHook { public uint VirtualKey, ScanCode, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MsLlHook { public int X, Y; public uint MouseData, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputGamepad { public ushort Buttons; public byte LeftTrigger, RightTrigger; public short ThumbLX, ThumbLY, ThumbRX, ThumbRY; }
    [StructLayout(LayoutKind.Sequential)] private struct XInputState { public uint PacketNumber; public XInputGamepad Gamepad; }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("xinput1_4.dll")] private static extern int XInputGetState(int index, out XInputState state);
}
