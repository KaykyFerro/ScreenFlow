using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ScreenFlow.Core.Media;

namespace ScreenFlow.App.Services;

/// <summary>A área útil (sem a barra de tarefas) do monitor onde uma janela está, em pixels físicos.</summary>
internal static class ScreenArea
{
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32 { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect32 Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    public static PixelRect WorkAreaOf(Window? window)
    {
        try
        {
            var hwnd = window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(MonitorFromWindow(hwnd, MonitorDefaultToNearest), ref info))
                return new PixelRect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        }
        catch (Exception)
        {
            // cai na área principal abaixo
        }
        return new PixelRect(0, 0, (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight);
    }
}
