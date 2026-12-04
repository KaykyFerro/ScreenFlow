using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.7.3) O ícone da barra de tarefas na cor do tema. A janela recebe os ícones no tamanho certo do Windows
/// (WM_SETICON); e, como o botão fixado na barra de tarefas mostra o ícone do atalho fixado (não o da janela), o atalho
/// fixado do ScreenFlow passa a apontar para um .ico na cor do tema, guardado na pasta do app. Só mexe em atalhos
/// fixados que abrem este ScreenFlow.exe.
/// </summary>
internal static class TaskbarIcon
{
    private static readonly Dictionary<nint, (nint Small, nint Big)> Handles = [];
    private static string? _lastIco;

    /// <summary>Põe o ícone na cor do tema na janela (barra de tarefas e Alt+Tab).</summary>
    public static void ApplyToWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        try
        {
            var dpi = GetDpiForWindow(hwnd) is > 0 and var d ? d : 96u;
            var small = Math.Max(16, GetSystemMetricsForDpi(SmCxSmIcon, dpi));
            var big = Math.Max(32, GetSystemMetricsForDpi(SmCxIcon, dpi));
            var smallIcon = TrayIcon.CreateAppIcon(small);
            var bigIcon = TrayIcon.CreateAppIcon(big);
            if (smallIcon == 0 || bigIcon == 0)
            {
                if (smallIcon != 0) DestroyIcon(smallIcon);
                if (bigIcon != 0) DestroyIcon(bigIcon);
                return;
            }
            SendMessage(hwnd, WmSetIcon, IconSmall, smallIcon);
            SendMessage(hwnd, WmSetIcon, IconBig, bigIcon);
            // Os de antes só saem depois que a janela já está com os novos.
            if (Handles.TryGetValue(hwnd, out var old))
            {
                DestroyIcon(old.Small);
                DestroyIcon(old.Big);
            }
            Handles[hwnd] = (smallIcon, bigIcon);
        }
        catch (Exception exception) { Log.Debug($"Ícone da janela na cor do tema: {exception.Message}"); }
    }

    /// <summary>A janela fechou: solta os ícones dela.</summary>
    public static void Release(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (Handles.Remove(hwnd, out var old))
        {
            DestroyIcon(old.Small);
            DestroyIcon(old.Big);
        }
    }

    /// <summary>Atualiza o atalho fixado na barra de tarefas (se houver um) para o ícone na cor do tema.</summary>
    public static void UpdatePinnedShortcut()
    {
        if (AppServices.DemoMode || Environment.ProcessPath is not { } exe) return;
        try
        {
            var pinned = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");
            if (!Directory.Exists(pinned)) return;
            var shortcuts = Directory.EnumerateFiles(pinned, "*.lnk").Take(200).Where(path => PointsTo(path, exe)).ToList();
            if (shortcuts.Count == 0) return;
            var ico = WriteThemeIco(Path.Combine(AppInfo.DataDirectory, "icones"));
            if (ico is null || string.Equals(ico, _lastIco, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var shortcut in shortcuts) SetIcon(shortcut, ico);
            _lastIco = ico;
            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
            Log.Info($"Atalho fixado na barra de tarefas com o ícone do tema ({Path.GetFileName(ico)}).");
        }
        catch (Exception exception) { Log.Warn($"Não deu para pôr a cor do tema no atalho da barra de tarefas: {exception.Message}"); }
    }

    /// <summary>Grava o .ico da cor atual (16 a 256 pixels) e apaga os de outras cores. Devolve o caminho.</summary>
    internal static string WriteThemeIco(string folder)
    {
        var accent = Controls.BrandLogo.CurrentAccent();
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, IcoFile.NameFor(accent.R, accent.G, accent.B));
        if (!File.Exists(path))
        {
            var images = new[] { 16, 20, 24, 32, 40, 48, 64, 256 }.Select(size => (size, Png(size))).ToList();
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, IcoFile.Build(images));
            File.Move(temp, path, overwrite: true);
        }
        foreach (var other in Directory.EnumerateFiles(folder, "screenflow-*.ico"))
        {
            if (string.Equals(other, path, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(other); }
            catch (IOException) { } // o Windows ainda está lendo: fica para a próxima troca
            catch (UnauthorizedAccessException) { }
        }
        return path;
    }

    private static byte[] Png(int size)
    {
        var bitmap = new FormatConvertedBitmap(Controls.BrandLogo.AppIconBitmap(size), PixelFormats.Bgra32, null, 0);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    internal static bool PointsTo(string shortcut, string exe)
    {
        object? link = null;
        try
        {
            link = new ShellLink();
            ((IPersistFile)link).Load(shortcut, 0 /* STGM_READ */);
            var target = new StringBuilder(1024);
            ((IShellLinkW)link).GetPath(target, target.Capacity, 0, 0);
            return string.Equals(Path.GetFullPath(target.ToString()), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
        finally { if (link is not null) Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>Para o autoteste: cria um atalho para <paramref name="target"/>.</summary>
    internal static void CreateShortcut(string shortcut, string target)
    {
        var link = new ShellLink();
        try
        {
            ((IShellLinkW)link).SetPath(target);
            ((IPersistFile)link).Save(shortcut, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>O ícone que o atalho usa (o caminho), ou null.</summary>
    internal static string? IconOf(string shortcut)
    {
        var link = new ShellLink();
        try
        {
            ((IPersistFile)link).Load(shortcut, 0);
            var path = new StringBuilder(1024);
            ((IShellLinkW)link).GetIconLocation(path, path.Capacity, out _);
            return path.Length == 0 ? null : path.ToString();
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>O ícone grande que a janela tem agora (0: nenhum).</summary>
    internal static nint WindowIcon(nint hwnd) => SendMessage(hwnd, WmGetIcon, IconBig, 0);

    internal static void SetIcon(string shortcut, string ico)
    {
        object? link = null;
        try
        {
            link = new ShellLink();
            var file = (IPersistFile)link;
            file.Load(shortcut, 2 /* STGM_READWRITE */);
            ((IShellLinkW)link).SetIconLocation(ico, 0);
            file.Save(shortcut, true);
            SHChangeNotify(ShcneUpdateItem, ShcnfPathW, Marshal.StringToHGlobalUni(shortcut), 0, free: true);
        }
        finally { if (link is not null) Marshal.FinalReleaseComObject(link); }
    }

    private static void SHChangeNotify(int eventId, uint flags, nint item1, nint item2, bool free)
    {
        try { SHChangeNotify(eventId, flags, item1, item2); }
        finally { if (free && item1 != 0) Marshal.FreeHGlobal(item1); }
    }

    private const int WmSetIcon = 0x0080;
    private const int WmGetIcon = 0x007F;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const int SmCxIcon = 11;
    private const int SmCxSmIcon = 49;
    private const int ShcneUpdateItem = 0x00002000;
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;
    private const uint ShcnfPathW = 0x0005;

    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, nint findData, uint flags);
        void GetIDList(out nint pidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
