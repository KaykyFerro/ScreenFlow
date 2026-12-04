using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Presence;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.7.0) Atalhos globais: funcionam com qualquer programa em primeiro plano. Registra pelo Windows (RegisterHotKey) numa
/// janela só de mensagens; não lê o teclado nem guarda o que é digitado.
/// </summary>
internal sealed class GlobalHotkeys : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private static readonly IntPtr MessageOnlyParent = new(-3);

    private readonly Action<int> _pressed;
    private HwndSource? _source;
    private readonly List<int> _registered = [];

    public GlobalHotkeys(Action<int> pressed) => _pressed = pressed;

    /// <summary>
    /// Troca os atalhos registrados pelos de <paramref name="wanted"/> (id, atalho). Devolve os ids que o Windows não deixou
    /// registrar (outro programa já usa a combinação).
    /// </summary>
    public IReadOnlyList<int> Apply(IEnumerable<(int Id, HotkeySpec Spec)> wanted)
    {
        UnregisterAll();
        var failed = new List<int>();
        var list = wanted.ToList();
        if (list.Count == 0) return failed;
        if (!EnsureWindow()) return list.Select(h => h.Id).ToList();
        foreach (var (id, spec) in list)
        {
            if (!TryKey(spec.Key, out var key)) { failed.Add(id); continue; }
            var modifiers = ModNoRepeat;
            if (spec.Modifiers.HasFlag(HotkeyModifiers.Alt)) modifiers |= 0x1;
            if (spec.Modifiers.HasFlag(HotkeyModifiers.Control)) modifiers |= 0x2;
            if (spec.Modifiers.HasFlag(HotkeyModifiers.Shift)) modifiers |= 0x4;
            if (spec.Modifiers.HasFlag(HotkeyModifiers.Windows)) modifiers |= 0x8;
            if (RegisterHotKey(_source!.Handle, id, modifiers, (uint)KeyInterop.VirtualKeyFromKey(key))) _registered.Add(id);
            else
            {
                failed.Add(id);
                Log.Info($"Atalho global {spec} não registrado (erro {Marshal.GetLastWin32Error()}): provavelmente outro programa já usa.");
            }
        }
        return failed;
    }

    private bool EnsureWindow()
    {
        if (_source is not null) return true;
        try
        {
            _source = new HwndSource(new HwndSourceParameters("ScreenFlowHotkeys") { ParentWindow = MessageOnlyParent, Width = 0, Height = 0, WindowStyle = 0 });
            _source.AddHook(WndProc);
            return true;
        }
        catch (Exception exception)
        {
            Log.Warn($"Atalhos globais: a janela de mensagens não abriu: {exception.Message}");
            _source = null;
            return false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;
        handled = true;
        var id = wParam.ToInt32();
        if (_registered.Contains(id)) _pressed(id);
        return IntPtr.Zero;
    }

    private void UnregisterAll()
    {
        if (_source is not null)
            foreach (var id in _registered) UnregisterHotKey(_source.Handle, id);
        _registered.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source?.Dispose();
        _source = null;
    }

    // ───────────────────────── Nomes de tecla ─────────────────────────

    /// <summary>A tecla do WPF para o nome do atalho ("M", "F9", "Space").</summary>
    public static bool TryKey(string name, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Length == 1)
        {
            var c = name[0];
            if (c is >= 'A' and <= 'Z') return Enum.TryParse(name, out key);
            if (c is >= '0' and <= '9') return Enum.TryParse("D" + name, out key);
            return false;
        }
        var mapped = name switch { "Enter" => "Return", "Scroll" => "Scroll", _ => name };
        return Enum.TryParse(mapped, out key) && key != Key.None;
    }

    /// <summary>O nome do atalho para uma tecla apertada (vazio se não serve como tecla de atalho).</summary>
    public static string NameOf(Key key)
    {
        if (key is >= Key.A and <= Key.Z) return key.ToString();
        if (key is >= Key.D0 and <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
        if (key is >= Key.F1 and <= Key.F24) return key.ToString();
        return key switch
        {
            Key.Space => "Space", Key.Return => "Enter", Key.Tab => "Tab", Key.Insert => "Insert", Key.Delete => "Delete",
            Key.Home => "Home", Key.End => "End", Key.PageUp => "PageUp", Key.PageDown => "PageDown",
            Key.Up => "Up", Key.Down => "Down", Key.Left => "Left", Key.Right => "Right",
            Key.OemTilde => "OemTilde", Key.OemMinus => "OemMinus", Key.OemPlus => "OemPlus", Key.OemComma => "OemComma",
            Key.OemPeriod => "OemPeriod", Key.Pause => "Pause", Key.Scroll => "Scroll",
            _ => string.Empty,
        };
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
