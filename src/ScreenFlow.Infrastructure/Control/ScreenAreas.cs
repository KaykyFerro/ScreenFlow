using System.Runtime.InteropServices;
using ScreenFlow.Core;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Media;

namespace ScreenFlow.Infrastructure.Control;

/// <summary>
/// (1.6.0, segurança) A área de trabalho do Windows e a área transmitida, em pixels físicos (o app é PerMonitorV2), para
/// o mouse do controle remoto ficar preso no que está sendo mostrado (<see cref="RemoteInputArea"/>).
/// </summary>
public static class ScreenAreas
{
    private const int SmXVirtualScreen = 76, SmYVirtualScreen = 77, SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;
    private const int DwmaExtendedFrameBounds = 9;

    /// <summary>A área de trabalho inteira (todos os monitores).</summary>
    public static ScreenRect VirtualScreen()
        => new(GetSystemMetrics(SmXVirtualScreen), GetSystemMetrics(SmYVirtualScreen), GetSystemMetrics(SmCxVirtualScreen), GetSystemMetrics(SmCyVirtualScreen));

    /// <summary>
    /// Onde o mouse pode andar nesta transmissão: o monitor ou a janela, com o recorte. Null quando não dá para saber
    /// (câmera, janela fechada ou minimizada): aí o mouse não anda.
    /// </summary>
    public static RemoteInputArea? For(CaptureTarget target, DisplayMonitor? monitor, CaptureArea? area)
    {
        ScreenRect source;
        switch (target.Kind)
        {
            case CaptureKind.Monitor when monitor is not null:
                source = new ScreenRect(monitor.X, monitor.Y, monitor.Width, monitor.Height);
                break;
            case CaptureKind.Window when target.Handle != 0:
                if (!IsWindow(target.Handle) || IsIconic(target.Handle)) return null;
                if (DwmGetWindowAttribute(target.Handle, DwmaExtendedFrameBounds, out var frame, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(target.Handle, out frame)) return null;
                source = new ScreenRect(frame.Left, frame.Top, frame.Right - frame.Left, frame.Bottom - frame.Top);
                break;
            default:
                return null;
        }
        if (source.IsEmpty) return null;
        // (1.8.3) Todos os monitores não têm recorte (a captura ignora): o mouse anda na área de trabalho inteira.
        return new RemoteInputArea(RemoteInputArea.Crop(source, MonitorLayout.IsAll(monitor?.DeviceName) ? null : area?.Region), VirtualScreen());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);
}
