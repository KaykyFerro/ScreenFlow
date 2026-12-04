using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.7.3) As miniaturas de "O que transmitir": um retrato pequeno de cada monitor (BitBlt da tela) e de cada janela
/// (PrintWindow, que desenha a janela mesmo atrás de outras). Só para mostrar na escolha: nada sai do PC.
/// </summary>
internal static class SourceThumbnails
{
    /// <summary>Uma miniatura que cabe em <paramref name="maxWidth"/> × <paramref name="maxHeight"/>, ou null se o Windows não deixar.</summary>
    public static BitmapSource? Capture(CaptureTarget target, DisplayMonitor? monitor, int maxWidth, int maxHeight)
    {
        try
        {
            return target.Kind switch
            {
                CaptureKind.Monitor when monitor is { Width: > 0, Height: > 0 } m => FromScreen(m.X, m.Y, m.Width, m.Height, maxWidth, maxHeight),
                CaptureKind.Window when target.Handle != 0 => FromWindow(target.Handle, maxWidth, maxHeight),
                _ => null,
            };
        }
        catch (Exception exception)
        {
            Log.Debug($"Miniatura de {target.Label}: {exception.Message}");
            return null;
        }
    }

    private static (int Width, int Height) Fit(int width, int height, int maxWidth, int maxHeight)
    {
        var scale = Math.Min((double)maxWidth / width, (double)maxHeight / height);
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    private static BitmapSource? FromScreen(int x, int y, int width, int height, int maxWidth, int maxHeight)
    {
        var (w, h) = Fit(width, height, maxWidth, maxHeight);
        var screen = GetDC(0);
        if (screen == 0) return null;
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(memory, bitmap);
        try
        {
            SetStretchBltMode(memory, Halftone);
            SetBrushOrgEx(memory, 0, 0, 0);
            if (!StretchBlt(memory, 0, 0, w, h, screen, x, y, width, height, SrcCopy | CaptureBlt)) return null;
            SelectObject(memory, old);
            old = 0;
            return Freeze(bitmap);
        }
        finally
        {
            if (old != 0) SelectObject(memory, old);
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    private static BitmapSource? FromWindow(nint hwnd, int maxWidth, int maxHeight)
    {
        // Uma janela travada segura o PrintWindow: fica sem miniatura.
        if (IsHungAppWindow(hwnd) || !GetWindowRect(hwnd, out var rect)) return null;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        // Janelas gigantes (ou com tamanho estranho) ficam sem miniatura em vez de pesar a memória.
        if (width is < 8 or > 16384 || height is < 8 or > 16384) return null;
        var screen = GetDC(0);
        if (screen == 0) return null;
        var full = CreateCompatibleDC(screen);
        var fullBitmap = CreateCompatibleBitmap(screen, width, height);
        var oldFull = SelectObject(full, fullBitmap);
        var (w, h) = Fit(width, height, maxWidth, maxHeight);
        var small = CreateCompatibleDC(screen);
        var smallBitmap = CreateCompatibleBitmap(screen, w, h);
        var oldSmall = SelectObject(small, smallBitmap);
        try
        {
            if (!PrintWindow(hwnd, full, RenderFullContent)) return null;
            SetStretchBltMode(small, Halftone);
            SetBrushOrgEx(small, 0, 0, 0);
            if (!StretchBlt(small, 0, 0, w, h, full, 0, 0, width, height, SrcCopy)) return null;
            SelectObject(small, oldSmall);
            oldSmall = 0;
            return Freeze(smallBitmap);
        }
        finally
        {
            if (oldSmall != 0) SelectObject(small, oldSmall);
            SelectObject(full, oldFull);
            DeleteObject(smallBitmap);
            DeleteObject(fullBitmap);
            DeleteDC(small);
            DeleteDC(full);
            ReleaseDC(0, screen);
        }
    }

    private static BitmapSource Freeze(nint bitmap)
    {
        var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    private const int Halftone = 4;
    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;
    private const uint RenderFullContent = 2;

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetBrushOrgEx(nint dc, int x, int y, nint previous);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, int sw, int sh, uint rop);
}
