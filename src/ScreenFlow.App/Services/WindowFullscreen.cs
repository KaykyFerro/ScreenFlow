using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.App.Services;

/// <summary>O que a janela era antes da tela cheia, para voltar igual.</summary>
internal sealed class FullscreenState
{
    public WindowState State { get; init; }
    public Rect Bounds { get; init; }
    public bool Topmost { get; init; }
    public EventHandler? Activated { get; set; }
    public EventHandler? Deactivated { get; set; }
}

/// <summary>
/// (1.8.3) Tela cheia de verdade: a janela cobre o monitor inteiro, sem borda, e a barra de tarefas some. Antes ela ficava
/// "maximizada", e o Windows maximiza só até a área útil (sem a barra de tarefas), então a barra continuava aparecendo. Aqui a janela
/// fica no estado normal, com o retângulo exato do monitor onde ela está, sem legenda nem borda: é o que o Windows reconhece como
/// tela cheia (a barra de tarefas se esconde). Enquanto a janela está ativa ela fica por cima de tudo; ao trocar de programa
/// (Alt+Tab) deixa de ficar por cima, para não tapar o outro programa.
/// </summary>
internal static class WindowFullscreen
{
    public static FullscreenState Enter(Window window)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var monitor = MonitorBounds(hwnd);
        var state = new FullscreenState
        {
            State = window.WindowState,
            Bounds = window.WindowState == WindowState.Normal ? new Rect(window.Left, window.Top, window.Width, window.Height) : window.RestoreBounds,
            Topmost = window.Topmost,
        };
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.NoResize;
        window.WindowState = WindowState.Normal;
        Cover(hwnd, monitor, topmost: true);
        // Por cima só enquanto está em uso.
        state.Activated = (_, _) => Cover(hwnd, MonitorBounds(hwnd), topmost: true);
        state.Deactivated = (_, _) => SetWindowPos(hwnd, state.Topmost ? HwndTopmost : HwndNoTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        window.Activated += state.Activated;
        window.Deactivated += state.Deactivated;
        return state;
    }

    public static void Exit(Window window, FullscreenState? state)
    {
        if (state is null) return;
        if (state.Activated is not null) window.Activated -= state.Activated;
        if (state.Deactivated is not null) window.Deactivated -= state.Deactivated;
        window.Topmost = state.Topmost;
        window.WindowStyle = WindowStyle.SingleBorderWindow;
        window.ResizeMode = ResizeMode.CanResize;
        if (state.State == WindowState.Maximized)
        {
            window.WindowState = WindowState.Maximized;
            return;
        }
        window.WindowState = WindowState.Normal;
        window.Left = state.Bounds.Left;
        window.Top = state.Bounds.Top;
        window.Width = state.Bounds.Width;
        window.Height = state.Bounds.Height;
    }

    private static void Cover(nint hwnd, (int Left, int Top, int Width, int Height) monitor, bool topmost)
    {
        try { SetWindowPos(hwnd, topmost ? HwndTopmost : HwndNoTopmost, monitor.Left, monitor.Top, monitor.Width, monitor.Height, SwpNoActivate | SwpFrameChanged | SwpShowWindow); }
        catch (Exception exception) { Log.Debug($"Tela cheia: {exception.Message}"); }
    }

    /// <summary>O retângulo inteiro (não a área útil) do monitor onde a janela está, em pixels.</summary>
    private static (int Left, int Top, int Width, int Height) MonitorBounds(nint hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return (0, 0, (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight);
        return (info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top);
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020, SwpShowWindow = 0x0040;
    private static readonly nint HwndTopmost = -1, HwndNoTopmost = -2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rectangle Monitor, WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}
