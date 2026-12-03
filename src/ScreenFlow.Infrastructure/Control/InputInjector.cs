using System.Runtime.InteropServices;
using ScreenFlow.Core.Control;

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

    private static void SendKey(RemoteInputEvent e)
    {
        var scan = MapVirtualKey(e.VirtualKey, MapVkToVscEx);
        var flags = e.Down ? 0u : KeyUp;
        ushort code = (ushort)(scan & 0xFF);
        if (scan != 0)
        {
            flags |= KeyScan;
            if ((scan & 0xFF00) == 0xE000 || e.Extended) flags |= KeyExtended;
        }
        var input = new INPUT { Type = InputKeyboard, U = new InputUnion { Keyboard = new KEYBDINPUT { VirtualKey = scan != 0 ? (ushort)0 : e.VirtualKey, ScanCode = code, Flags = flags } } };
        Send(input);
    }

    private static INPUT Mouse(uint flags, uint data = 0, int x = 0, int y = 0)
        => new() { Type = InputMouse, U = new InputUnion { Mouse = new MOUSEINPUT { Dx = x, Dy = y, MouseData = data, Flags = flags } } };

    private static void Send(INPUT input) => SendInput(1, [input], Marshal.SizeOf<INPUT>());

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
