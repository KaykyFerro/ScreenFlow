using System.Runtime.InteropServices;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Control;

/// <summary>
/// Injeta mouse e teclado com SendInput. A tecla vai pelo código de varredura (que os jogos leem), calculado aqui a partir do
/// código virtual: o número que veio da rede nunca é usado como veio. Não alcança janelas de administrador (o Windows
/// bloqueia entrada de um app comum para elas) e a tela de bloqueio/UAC.
/// </summary>
public sealed class SendInputInjector : IInputInjector
{
    private const uint InputMouse = 0, InputKeyboard = 1;
    private const uint MouseMove = 0x0001, MouseLeftDown = 0x0002, MouseLeftUp = 0x0004, MouseRightDown = 0x0008, MouseRightUp = 0x0010,
        MouseMiddleDown = 0x0020, MouseMiddleUp = 0x0040, MouseXDown = 0x0080, MouseXUp = 0x0100, MouseWheel = 0x0800, MouseHWheel = 0x1000, MouseVirtualDesk = 0x4000, MouseAbsolute = 0x8000;
    private const uint KeyExtended = 0x0001, KeyUp = 0x0002, KeyScan = 0x0008;
    private const uint MapVkToVscEx = 4;

    public void Inject(RemoteInputEvent e)
    {
        switch (e.Kind)
        {
            case RemoteInputKind.MouseMove:
                // (Segurança) A posição já vem levada para a área transmitida (RemoteInputArea) sobre a área de trabalho
                // inteira; sem VirtualDesk o Windows a leria como posição no monitor principal.
                Send(Mouse(MouseMove | MouseAbsolute | (e.VirtualDesk ? MouseVirtualDesk : 0), 0, e.X, e.Y));
                break;
            case RemoteInputKind.MouseButton:
                Send(e.Button switch
                {
                    RemoteInputEvent.MouseButtonLeft => Mouse(e.Down ? MouseLeftDown : MouseLeftUp),
                    RemoteInputEvent.MouseButtonRight => Mouse(e.Down ? MouseRightDown : MouseRightUp),
                    RemoteInputEvent.MouseButtonMiddle => Mouse(e.Down ? MouseMiddleDown : MouseMiddleUp),
                    RemoteInputEvent.MouseButtonX1 => Mouse(e.Down ? MouseXDown : MouseXUp, 1),
                    _ => Mouse(e.Down ? MouseXDown : MouseXUp, 2),
                });
                break;
            case RemoteInputKind.Wheel:
                Send(Mouse(e.Horizontal ? MouseHWheel : MouseWheel, unchecked((uint)(int)e.Delta)));
                break;
            case RemoteInputKind.Key:
                SendKey(e);
                break;
        }
    }

    /// <summary>(1.7.5) Onde está o ponteiro real, de 0 a 65535 sobre a área de trabalho inteira (para devolvê-lo depois de um clique de outra pessoa).</summary>
    public (ushort X, ushort Y)? CursorPosition()
    {
        if (!GetCursorPos(out var point)) return null;
        var screen = ScreenAreas.VirtualScreen();
        if (screen.IsEmpty) return null;
        return (Normalize(point.X - screen.X, screen.Width), Normalize(point.Y - screen.Y, screen.Height));
    }

    private static ushort Normalize(int offset, int size) => (ushort)Math.Clamp((long)((offset + 0.5) * 65536.0 / size), 0, 65535);

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    private static void SendKey(RemoteInputEvent e)
    {
        var (useScan, code, extended) = RemoteInputMapping.KeyPlan(e.VirtualKey, MapVirtualKey(e.VirtualKey, MapVkToVscEx), e.Extended);
        var flags = (e.Down ? 0u : KeyUp) | (useScan ? KeyScan : 0u) | (extended ? KeyExtended : 0u);
        Send(new INPUT { Type = InputKeyboard, U = new InputUnion { Keyboard = new KEYBDINPUT { VirtualKey = useScan ? (ushort)0 : code, ScanCode = useScan ? code : (ushort)0, Flags = flags } } });
    }

    private static INPUT Mouse(uint flags, uint data = 0, int x = 0, int y = 0)
        => new() { Type = InputMouse, U = new InputUnion { Mouse = new MOUSEINPUT { Dx = x, Dy = y, MouseData = data, Flags = flags } } };

    private static long _lastFailureLog;

    /// <summary>O último SendInput foi aceito pelo Windows (o autoteste usa para saber se a área de trabalho aceita entrada).</summary>
    public static bool LastSendSucceeded { get; private set; }

    /// <summary>
    /// O Windows recusa entrada para janelas de administrador (UIPI) e na tela de bloqueio ou do UAC: o SendInput devolve 0.
    /// Fica no log (no máximo a cada 10 s) para explicar "o controle não faz nada" nesses casos.
    /// </summary>
    private static void Send(INPUT input)
    {
        LastSendSucceeded = SendInput(1, [input], Marshal.SizeOf<INPUT>()) != 0;
        if (LastSendSucceeded) return;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFailureLog) < 10_000) return;
        Interlocked.Exchange(ref _lastFailureLog, now);
        Log.Warn($"Controle remoto: o Windows recusou a entrada (erro {Marshal.GetLastWin32Error()}). A janela em foco pode estar rodando como administrador, ou a tela está bloqueada.");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint Type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int Dx, Dy; public uint MouseData, Flags, Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort VirtualKey, ScanCode; public uint Flags, Time; public nint ExtraInfo; }
}
