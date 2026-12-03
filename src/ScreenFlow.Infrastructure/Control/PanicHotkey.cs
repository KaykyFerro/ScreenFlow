using System.Runtime.InteropServices;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Control;

/// <summary>
/// Tecla de pânico do host: um atalho global (padrão Ctrl+Alt+F12) que corta todo o controle remoto na hora, mesmo com o
/// app em segundo plano ou um jogo em tela cheia. Roda numa thread própria com janela só de mensagens.
/// </summary>
public sealed class PanicHotkey : IDisposable
{
    public const uint ModControl = 0x2, ModAlt = 0x1, ModShift = 0x4, ModNoRepeat = 0x4000;
    public const uint VkF12 = 0x7B;
    private const int WmHotkey = 0x0312, WmQuit = 0x0012, HotkeyId = 0x5F01;
    private static readonly nint MessageOnly = new(-3);

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private volatile uint _threadId;
    private volatile bool _registered;

    public PanicHotkey(Action onPanic, uint modifiers = ModControl | ModAlt, uint key = VkF12)
    {
        _thread = new Thread(() => Loop(onPanic, modifiers | ModNoRepeat, key)) { IsBackground = true, Name = "ScreenFlow-panic-hotkey" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
    }

    /// <summary>O Windows aceitou o atalho (outro app pode já ter pegado a mesma combinação).</summary>
    public bool Registered => _registered;

    private void Loop(Action onPanic, uint modifiers, uint key)
    {
        _threadId = GetCurrentThreadId();
        var hwnd = CreateWindowEx(0, "STATIC", "ScreenFlowPanic", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        _registered = hwnd != 0 && RegisterHotKey(hwnd, HotkeyId, modifiers, key);
        if (!_registered) Log.Warn("A tecla de pânico do controle remoto não foi registrada (outro programa usa a combinação).");
        _ready.Set();
        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            if (msg.Message == WmHotkey && msg.WParam == HotkeyId)
            {
                try { onPanic(); } catch (Exception exception) { Log.Warn($"Tecla de pânico: {exception.Message}"); }
            }
        }
        if (hwnd != 0) { UnregisterHotKey(hwnd, HotkeyId); DestroyWindow(hwnd); }
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint Hwnd; public uint Message; public nint WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
}
