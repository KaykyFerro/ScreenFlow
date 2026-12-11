using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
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

    /// <summary>
    /// Põe o ícone na cor do tema em todo atalho que abre este ScreenFlow.exe: o fixado na barra de tarefas, o do Menu Iniciar e os da
    /// área de trabalho. Desde a 1.8.0 o app tem um AppUserModelID e o Windows passa a mostrar na barra de tarefas o ícone do atalho
    /// do Menu Iniciar que tem esse ID, não o da janela; por isso só trocar o ícone da janela não bastava. Devolve o .ico do tema
    /// (ou null), que também vai para a janela como ícone de "reabrir" (<see cref="SetRelaunch"/>).
    /// </summary>
    public static string? UpdateShortcuts()
    {
        if (AppServices.DemoMode || Environment.ProcessPath is not { } exe) return null;
        string ico;
        try { ico = WriteThemeIco(Path.Combine(AppInfo.DataDirectory, "icones")); }
        catch (Exception exception)
        {
            Log.Warn($"Não deu para gravar o ícone do tema: {exception.Message}");
            return null;
        }
        // Varrer as pastas e mexer nos atalhos (COM) não trava a janela: vai numa thread própria (STA, como o shell espera).
        var worker = new Thread(() => ApplyToShortcuts(exe, ico)) { IsBackground = true, Name = "Atalhos com o ícone do tema" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return ico;
    }

    private static void ApplyToShortcuts(string exe, string ico)
    {
        try
        {
            var changed = 0;
            foreach (var folder in ShortcutFolders())
            {
                List<string> files;
                try { files = Directory.EnumerateFiles(folder, "*.lnk").Take(200).ToList(); }
                catch (Exception) { continue; }
                foreach (var shortcut in files)
                {
                    try
                    {
                        if (!PointsTo(shortcut, exe)) continue;
                        if (string.Equals(IconOf(shortcut), ico, StringComparison.OrdinalIgnoreCase)) continue;
                        SetIcon(shortcut, ico);
                        changed++;
                    }
                    // Atalho de todos os usuários sem permissão de escrita, ou aberto por outro programa: segue com os demais.
                    catch (Exception exception) { Log.Debug($"Atalho {Path.GetFileName(shortcut)} sem o ícone do tema: {exception.Message}"); }
                }
            }
            if (changed > 0)
            {
                SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
                Log.Info($"{changed} atalho(s) do ScreenFlow com o ícone do tema ({Path.GetFileName(ico)}).");
            }
        }
        catch (Exception exception) { Log.Warn($"Não deu para pôr a cor do tema nos atalhos: {exception.Message}"); }
    }

    /// <summary>Onde ficam os atalhos que a pessoa vê: barra de tarefas e Menu Iniciar (fixados), Menu Iniciar e área de trabalho.</summary>
    internal static IEnumerable<string> ShortcutFolders()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var pinned = Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned");
        yield return Path.Combine(pinned, "TaskBar");
        yield return Path.Combine(pinned, "StartMenu");
        foreach (var programs in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms) })
        {
            if (string.IsNullOrEmpty(programs)) continue;
            yield return programs;
            string[] subfolders;
            try { subfolders = Directory.Exists(programs) ? Directory.GetDirectories(programs).Take(100).ToArray() : []; }
            catch (Exception) { subfolders = []; }
            foreach (var subfolder in subfolders) yield return subfolder;
        }
        foreach (var desktop in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
            if (!string.IsNullOrEmpty(desktop)) yield return desktop;
    }

    /// <summary>
    /// Diz à barra de tarefas qual ícone usar para este botão (RelaunchIconResource, junto com o comando e o nome, que o Windows exige
    /// em conjunto). Vale também para quem fixa o ScreenFlow enquanto ele está aberto.
    /// </summary>
    public static void SetRelaunch(Window window, string? ico)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || ico is null || Environment.ProcessPath is not { } exe) return;
        IPropertyStore? store = null;
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store is null) return;
            SetString(store, 5, AppInfo.AppUserModelId);
            SetString(store, 2, $"\"{exe}\"");
            SetString(store, 3, $"{ico},0");
            SetString(store, 4, "ScreenFlow");
            store.Commit();
        }
        catch (Exception exception) { Log.Debug($"Ícone de reabrir da janela: {exception.Message}"); }
        finally { if (store is not null) Marshal.FinalReleaseComObject(store); }
    }

    private static void SetString(IPropertyStore store, uint property, string value)
    {
        var key = new PropertyKey { FormatId = AppUserModelFormat, Property = property };
        var variant = new PropVariant { Type = VtLpwstr, Pointer = Marshal.StringToCoTaskMemUni(value) };
        try { store.SetValue(ref key, ref variant); }
        finally { PropVariantClear(ref variant); }
    }

    private static readonly Guid AppUserModelFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private const ushort VtLpwstr = 31;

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
        // Os das últimas cores ficam: um atalho que não deu para trocar (todos os usuários, sem permissão) ainda aponta para um deles.
        var others = Directory.EnumerateFiles(folder, "screenflow-*.ico")
            .Where(other => !string.Equals(other, path, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc).Skip(7).ToList();
        foreach (var other in others)
        {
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

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant variant);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint Property;
    }

    /// <summary>PROPVARIANT: o tipo e, no deslocamento 8, o ponteiro (o resto da união não é usado aqui).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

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
