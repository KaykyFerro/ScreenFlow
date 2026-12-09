using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Services;

/// <summary>Os atalhos globais do app.</summary>
public enum HotkeyAction { ToggleMute = 1, ToggleDeafen = 2, ToggleDoNotDisturb = 3, ToggleBroadcast = 4 }

/// <summary>
/// (1.7.0) Presença deste PC: o status (Disponível, Ausente, Não perturbar, Invisível), a atividade detectada (o programa
/// em primeiro plano, se a pessoa deixou), os atalhos globais e a política de avisos. As outras telas só leem daqui e
/// escutam <see cref="Changed"/>; a sala (RoomService) recebe o status e a atividade sozinha.
/// </summary>
/// <remarks>
/// Privacidade: a atividade é só o nome do programa (nunca o título da janela) e só de programa em tela cheia (jogos e
/// vídeos; um navegador, um gerenciador de senhas ou uma conversa numa janela comum não aparecem), some com o status
/// Invisível e com a opção desligada, e nunca sai deste PC se a opção está desligada. Nada disso é guardado em disco além das configurações.
/// </remarks>
public sealed class PresenceService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ActivityMemory = TimeSpan.FromMinutes(3);

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private GlobalHotkeys? _hotkeys;
    private bool _started;
    private bool _polling;
    private UserStatus _effective = UserStatus.Available;
    private string? _detected;
    private string? _candidate;
    private DateTimeOffset _detectedAt;
    private readonly Dictionary<int, (string Executable, string Name)> _names = [];

    public PresenceService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = Poll };
        _timer.Tick += async (_, _) => await TickAsync();
    }

    /// <summary>O status que vale agora (o escolhido, ou Ausente por inatividade).</summary>
    public UserStatus Effective => _effective;

    /// <summary>O status que a pessoa escolheu.</summary>
    public UserStatus Chosen => AppServices.Settings.Current.Status;

    /// <summary>O programa detectado em primeiro plano (null: nenhum), mesmo que não seja mostrado para ninguém.</summary>
    public string? Detected => _detected;

    /// <summary>O que a sala vê: a atividade, se a opção está ligada e o status deixa.</summary>
    public string? PublishedActivity => PresenceRules.PublishedActivity(AppServices.Settings.Current.ShowActivity, _effective, _detected);

    /// <summary>(1.7.0) O status personalizado que a pessoa escreveu (vazio: nenhum).</summary>
    public string CustomStatus => UserStatuses.CleanCustom(AppServices.Settings.Current.CustomStatus);

    /// <summary>(1.7.0) Escreve (ou, vazio, limpa) o status personalizado e avisa a sala na hora.</summary>
    public void SetCustomStatus(string? text)
    {
        var clean = UserStatuses.CleanCustom(text);
        var settings = AppServices.Settings.Current;
        if (settings.CustomStatus != clean)
        {
            settings.CustomStatus = clean;
            AppServices.Settings.Save();
        }
        Recompute();
    }

    /// <summary>O status e a atividade em uma linha, para o canto do menu.</summary>
    public string Summary
    {
        get
        {
            var label = UserStatuses.Label(_effective);
            if (CustomStatus is { Length: > 0 } custom) label = $"{label} · {custom}";
            return PublishedActivity is { } activity ? $"{label} · {activity}" : label;
        }
    }

    /// <summary>Não perturbar ligado: sem som nem aviso de mensagem.</summary>
    public bool SilencesNotifications => PresenceRules.SilencesNotifications(_effective);

    /// <summary>Os atalhos que o Windows não deixou registrar (texto para a tela), ou vazio.</summary>
    public string HotkeyProblem { get; private set; } = string.Empty;

    /// <summary>O status, a atividade ou os atalhos mudaram.</summary>
    public event Action? Changed;

    /// <summary>(1.7.0) O atalho de transmissão foi usado: a janela principal liga ou desliga a transmissão.</summary>
    public event Action? ToggleBroadcastRequested;

    /// <summary>Um atalho global foi usado: o texto que o app pode mostrar ("Microfone desligado").</summary>
    public event Action<string>? Feedback;

    public void Start()
    {
        if (_started) return;
        _started = true;
        AppServices.Settings.Saved += OnSettingsSaved;
        _effective = ComputeEffective(IdleFor());
        ApplyHotkeys();
        _timer.Start();
        Publish(raiseChanged: true);
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _timer.Stop();
        AppServices.Settings.Saved -= OnSettingsSaved;
        _hotkeys?.Dispose();
        _hotkeys = null;
    }

    /// <summary>Escolhe o status (o que o menu do perfil faz). Guarda nas configurações e avisa a sala na hora.</summary>
    public void SetStatus(UserStatus status)
    {
        if (!Enum.IsDefined(status)) return;
        var settings = AppServices.Settings.Current;
        if (settings.Status != status)
        {
            settings.Status = status;
            AppServices.Settings.Save();
        }
        Recompute();
    }

    // ───────────────────────── Estado ─────────────────────────

    private void OnSettingsSaved(Core.Settings.AppSettings settings)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => OnSettingsSaved(settings));
            return;
        }
        ApplyHotkeys();
        Recompute();
    }

    private UserStatus ComputeEffective(TimeSpan idle)
    {
        var settings = AppServices.Settings.Current;
        // Na voz ou ao vivo você está usando o PC mesmo sem teclado: não vira Ausente.
        var busy = !AppServices.DemoMode && AppServices.Room.InVoice;
        return PresenceRules.Effective(settings.Status, idle, settings.AutoIdleMinutes, busy);
    }

    private void Recompute()
    {
        var next = ComputeEffective(IdleFor());
        var changed = next != _effective;
        _effective = next;
        Publish(raiseChanged: true, force: changed);
    }

    private void Publish(bool raiseChanged, bool force = false)
    {
        if (!AppServices.DemoMode) AppServices.Room.RefreshPresence();
        if (raiseChanged || force) Changed?.Invoke();
    }

    private async Task TickAsync()
    {
        if (_polling || !_started) return;
        _polling = true;
        try
        {
            var idle = IdleFor();
            var settings = AppServices.Settings.Current;
            string? seen = null;
            var foregroundKnown = false;
            if (settings.ShowActivity && settings.Status != UserStatus.Invisible)
            {
                (seen, foregroundKnown) = await Task.Run(ForegroundActivity);
            }
            var now = DateTimeOffset.UtcNow;
            var activityChanged = false;
            if (!settings.ShowActivity || settings.Status == UserStatus.Invisible)
            {
                if (_detected is not null) { _detected = null; _candidate = null; activityChanged = true; }
            }
            else if (seen is not null)
            {
                // Só vale depois de aparecer duas vezes seguidas: alternar rápido de janela não pisca para os outros.
                if (seen == _detected) { _candidate = null; _detectedAt = now; }
                else if (seen == _candidate) { _detected = seen; _candidate = null; _detectedAt = now; activityChanged = true; }
                else _candidate = seen;
            }
            else if (foregroundKnown && _detected is not null && now - _detectedAt > ActivityMemory)
            {
                // O jogo ficou em segundo plano e nada de novo apareceu por alguns minutos.
                _detected = null;
                activityChanged = true;
            }
            var effective = ComputeEffective(idle);
            if (effective != _effective || activityChanged)
            {
                _effective = effective;
                Publish(raiseChanged: true);
            }
        }
        catch (Exception exception)
        {
            Log.Debug($"Presença: {exception.Message}");
        }
        finally { _polling = false; }
    }

    // ───────────────────────── Detecção (Windows) ─────────────────────────

    private (string? Name, bool Known) ForegroundActivity()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == IntPtr.Zero) return (null, false);
            GetWindowThreadProcessId(window, out var pid);
            if (pid == 0 || pid == Environment.ProcessId) return (null, true);
            // (1.7.0) Só programa em tela cheia conta (jogo, vídeo): a presença vai para todo mundo das salas, inclusive
            // quem você não conhece na rede do Radmin, então o programa de uma janela comum fica só neste PC.
            if (!CoversMonitor(window)) return (null, true);
            if (_names.TryGetValue((int)pid, out var cached)) return (cached.Name.Length == 0 ? null : cached.Name, true);
            using var process = Process.GetProcessById((int)pid);
            var path = process.MainModule?.FileName;
            string? product = null, description = null;
            if (path is not null)
            {
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    product = info.ProductName;
                    description = info.FileDescription;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            var name = ActivityNames.Friendly(path ?? process.ProcessName, product, description);
            if (_names.Count > 64) _names.Clear();
            _names[(int)pid] = (path ?? string.Empty, name);
            return (name.Length == 0 ? null : name, true);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // Programas de outro usuário ou protegidos não deixam ler o caminho: não contam como atividade.
            return (null, true);
        }
    }

    private static TimeSpan IdleFor()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        var elapsed = unchecked((uint)Environment.TickCount - info.Time);
        return TimeSpan.FromMilliseconds(elapsed);
    }

    // ───────────────────────── Atalhos globais ─────────────────────────

    private void ApplyHotkeys()
    {
        var settings = AppServices.Settings.Current;
        if (!settings.GlobalHotkeys || AppServices.DemoMode)
        {
            _hotkeys?.Dispose();
            _hotkeys = null;
            SetHotkeyProblem(string.Empty);
            return;
        }
        _hotkeys ??= new GlobalHotkeys(OnHotkey);
        var wanted = new List<(int, HotkeySpec)>();
        void Add(HotkeyAction action, string text)
        {
            if (HotkeySpec.TryParse(text, out var spec)) wanted.Add(((int)action, spec));
        }
        Add(HotkeyAction.ToggleMute, settings.MuteHotkey);
        Add(HotkeyAction.ToggleDeafen, settings.DeafenHotkey);
        Add(HotkeyAction.ToggleDoNotDisturb, settings.DoNotDisturbHotkey);
        Add(HotkeyAction.ToggleBroadcast, settings.BroadcastHotkey);
        var failed = _hotkeys.Apply(wanted);
        SetHotkeyProblem(failed.Count == 0 ? string.Empty
            : "Outro programa já usa: " + string.Join(", ", wanted.Where(w => failed.Contains(w.Item1)).Select(w => $"{ActionLabel((HotkeyAction)w.Item1)} ({w.Item2})")) + ". Escolha outra combinação.");
    }

    private void SetHotkeyProblem(string problem)
    {
        if (HotkeyProblem == problem) return;
        HotkeyProblem = problem;
        if (problem.Length > 0)
            Notifications.Post(new Notice("hotkeys", NoticeKind.Info, "Atalho não registrado", problem));
        else Notifications.Remove("hotkeys");
        Changed?.Invoke();
    }

    public static string ActionLabel(HotkeyAction action) => action switch
    {
        HotkeyAction.ToggleMute => "Ligar ou desligar o microfone",
        HotkeyAction.ToggleDeafen => "Ensurdecer ou voltar a ouvir",
        HotkeyAction.ToggleBroadcast => "Iniciar ou parar a transmissão",
        _ => "Não perturbar",
    };

    private void OnHotkey(int id)
    {
        var room = AppServices.Room;
        switch ((HotkeyAction)id)
        {
            case HotkeyAction.ToggleMute:
                room.ToggleMute();
                Feedback?.Invoke(room.MicrophoneOff ? "Microfone desligado." : "Microfone ligado.");
                break;
            case HotkeyAction.ToggleDeafen:
                room.ToggleDeafen();
                Feedback?.Invoke(room.Deafened ? "Som desligado (você também fica mudo)." : "Som ligado.");
                break;
            case HotkeyAction.ToggleBroadcast:
                // Quem sabe iniciar ou parar a transmissão é a janela principal (a tela de transmissão é dela).
                ToggleBroadcastRequested?.Invoke();
                break;
            case HotkeyAction.ToggleDoNotDisturb:
                var on = Chosen != UserStatus.DoNotDisturb;
                SetStatus(on ? UserStatus.DoNotDisturb : UserStatus.Available);
                Feedback?.Invoke(on ? "Não perturbar ligado: sem sons nem avisos." : "Não perturbar desligado.");
                break;
        }
    }

    // ───────────────────────── Avisos ─────────────────────────

    /// <summary>Se um aviso da sala vira som e aviso na tela agora (Não perturbar corta tudo).</summary>
    public NoticeDecision Decide(NoticeSource source)
    {
        var settings = AppServices.Settings.Current;
        return NotificationPolicy.Decide(source, _effective, new NotificationPreferences(settings.NotifyDirectMessages, settings.NotifyChannelMessages,
            settings.NotifyPersonLive, settings.NotifyFriends, settings.MessageSounds, settings.SoundFriendRequests, settings.SoundCritical));
    }

    /// <summary>(1.8.0) Outro programa está em tela cheia (jogo, vídeo) em primeiro plano: pop-up só atrapalharia.</summary>
    public bool ForegroundCoversMonitor()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == IntPtr.Zero) return false;
            GetWindowThreadProcessId(window, out var pid);
            return pid != 0 && pid != Environment.ProcessId && CoversMonitor(window);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>A janela cobre o monitor inteiro (tela cheia de verdade ou sem bordas, como os jogos e os players de vídeo).</summary>
    private static bool CoversMonitor(IntPtr window)
    {
        if (!GetWindowRect(window, out var rect)) return false;
        var monitor = MonitorFromWindow(window, 0); // MONITOR_DEFAULTTONULL
        if (monitor == IntPtr.Zero) return false;
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;
        var screen = info.Monitor;
        return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
