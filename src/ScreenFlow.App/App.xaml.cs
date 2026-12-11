using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using ScreenFlow.App.Services;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.PrivateNetwork;

namespace ScreenFlow.App;

public partial class App : Application
{
    private const string InstanceName = @"Local\ScreenFlow.Instancia";
    private const string ShowEventName = @"Local\ScreenFlow.Mostrar";
    private Mutex? _instance;
    private EventWaitHandle? _showEvent;
    private DeepLinkChannel? _links;
    private volatile bool _exiting;

    /// <summary>Rodando sem ninguém olhando (diagnóstico, autoteste, capturas do CI): nunca abre uma janela de aviso.</summary>
    private bool _headless;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // (1.8.0) O AppUserModelID liga o app ao atalho do instalador: é ele que faz as notificações do Windows aparecerem.
        Services.NativeToast.RegisterProcess();
        Log.Info($"{AppInfo.Name} {AppInfo.DisplayVersion} iniciando ({Environment.OSVersion.VersionString})");
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Exceção não tratada", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Error("Task não observada", args.Exception); args.SetObserved(); };
        // Um link screenflow:// nunca entrega opções ao app: se veio um link, todos os argumentos são descartados (ver DeepLink).
        var safeArgs = SafeArguments(e.Args, out var link);
        _headless = safeArgs.Any(a => a is "--diagnostico" or "--diagnostics" or "/diag" or "--autoteste" or "--selftest" or "--capturas" or Services.NetworkServiceCommands.InstallFlag or Services.NetworkServiceCommands.RemoveFlag or Services.NetworkServiceCommands.ClientProbeFlag);
        try
        {
            await StartAsync(safeArgs, link);
        }
        catch (Exception exception)
        {
            // Sem isto, um erro aqui deixava o ScreenFlow aberto sem janela nenhuma (e o CI esperando para sempre).
            Log.Error("O ScreenFlow não abriu", exception);
            Log.Flush();
            if (!_headless)
            {
                MessageBox.Show($"O ScreenFlow não abriu: {exception.Message}\n\nOs detalhes foram salvos no log ({Log.Directory}).", AppInfo.Name,
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(3);
        }
    }

    private async Task StartAsync(string[] args, DeepLinkRequest link)
    {
        // Instalar/remover o serviço da rede privada (aberto elevado pelo próprio app ou pelo instalador): sem janela, sem configurações.
        if (Services.NetworkServiceCommands.TryRun(args, out var serviceExit))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Log.Flush();
            Shutdown(serviceExit);
            return;
        }
        // Capturas de tela do CI: ScreenFlow.exe --capturas <pasta>. Usa dados de exemplo e configurações descartáveis.
        var captures = ArgumentValue(args, "--capturas");
        if (captures is not null)
        {
            AppServices.DemoMode = true;
            AppServices.Initialize(Path.Combine(Path.GetTempPath(), $"screenflow-capturas-{Guid.NewGuid():N}.json"));
        }
        else AppServices.Initialize();
        ThemeManager.RegisterFonts();

        // Diagnóstico: ScreenFlow.exe --diagnostico
        if (args.Any(a => a is "--diagnostico" or "--diagnostics" or "/diag"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var report = await AppServices.BuildDiagnosticsAsync();
            Finish(report, $"diagnostico-{DateTime.Now:yyyyMMdd-HHmmss}.txt", 0);
            return;
        }

        // Autoteste: ScreenFlow.exe --autoteste (festa de música no 127.0.0.1 com tom de teste)
        if (args.Any(a => a is "--autoteste" or "--selftest"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var (ok, report) = await SelfTest.RunAsync();
            Finish(report, $"autoteste-{DateTime.Now:yyyyMMdd-HHmmss}.txt", ok ? 0 : 1);
            return;
        }

        ThemeManager.Apply(AppServices.Settings.Current.Theme, AppServices.Settings.Current.ColorTheme);

        if (captures is not null)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ok = false;
            try { ok = await Screenshots.RunAsync(Path.GetFullPath(captures)); }
            catch (Exception exception) { Log.Error("Capturas falharam", exception); }
            Log.Flush();
            Shutdown(ok ? 0 : 1);
            return;
        }

        // Uma cópia só: abrir o ScreenFlow de novo (atalho, menu Iniciar) traz de volta a que está na bandeja.
        if (!TryBecomeSingleInstance())
        {
            Log.Info("O ScreenFlow já está aberto: pedindo para a outra cópia aparecer.");
            if (link.Kind == DeepLinkKind.Invite && link.Token is { } token)
            {
                var delivered = DeepLinkChannel.TrySend(LinkPipeName(), token, TimeSpan.FromSeconds(2));
                Log.Info($"Rede privada: link de convite entregue à outra cópia: {(delivered ? "sim" : "não")}.");
            }
            Log.Flush();
            Shutdown(0);
            return;
        }

        // (1.4.1) O que o instalador pediu: este PC é o servidor, entrar num servidor, instalar o Tailscale ou o Radmin.
        var startup = Core.Settings.StartupOptions.Parse(args).Merge(ReadInstallerRequests());
        if (startup.Apply(AppServices.Settings.Current))
        {
            AppServices.Settings.Save();
            Log.Info($"Instalador: servidor {AppServices.Settings.Current.ServerRole}" + (startup.ServerAddress is { } address ? $" ({address})" : string.Empty) + ".");
        }
        AppServices.Startup = startup;

        var window = new MainWindow();
        MainWindow = window;
        SessionEnding += (_, _) => window.PrepareForSessionEnd();
        // (1.7.3) Aberto junto com o Windows: começa minimizado e vai para a bandeja assim que o ícone estiver lá.
        AppServices.StartInTray = Core.Settings.WindowsStartup.StartsInTray(args);
        if (AppServices.StartInTray)
        {
            window.ShowActivated = false;
            window.WindowState = WindowState.Minimized;
        }
        window.Show();

        // Links screenflow:// que chegam depois (o Windows abre uma 2ª cópia, que entrega a esta e fecha).
        _links = new DeepLinkChannel(LinkPipeName());
        _links.InviteReceived += token => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ReceiveInvite(token));
        _links.Start();
        if (link.Kind == DeepLinkKind.Invite && link.Token is { } own) window.ReceiveInvite(own);
    }

    private static string LinkPipeName() => DeepLinkChannel.PipeNameFor(Process.GetCurrentProcess().SessionId, Environment.UserName);

    /// <summary>
    /// Os argumentos que o app pode obedecer. Se algum é um link <c>screenflow://</c>, nenhum vale: um link com aspas e opções
    /// dentro (<c>screenflow://x" --autoteste</c>) viraria opções do app. O link em si segue em <paramref name="link"/> já validado.
    /// </summary>
    private static string[] SafeArguments(string[] arguments, out DeepLinkRequest link)
    {
        link = DeepLink.Parse(arguments);
        if (link.Kind == DeepLinkKind.None) return arguments;
        Log.Info(link.Kind == DeepLinkKind.Invite ? "Aberto por um link de convite da rede privada." : $"Link ignorado: {link.Reason}");
        return [];
    }

    private bool TryBecomeSingleInstance()
    {
        try
        {
            _instance = new Mutex(true, InstanceName, out var created);
            if (!created)
            {
                var owned = false;
                try { owned = _instance.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; } // a cópia anterior fechou sem soltar: agora é nossa
                if (!owned)
                {
                    // Cria ou abre o mesmo evento: se a outra cópia ainda está abrindo, ela recebe o pedido assim que começar a ouvir.
                    using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                    AllowSetForegroundWindow(-1); // deixa a outra cópia vir para a frente
                    show.Set();
                    _instance.Dispose();
                    _instance = null;
                    return false;
                }
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            Log.Warn($"Não deu para conferir se já existe outra cópia aberta: {exception.Message}");
            return true;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var listener = new Thread(() =>
        {
            while (!_exiting)
            {
                try
                {
                    if (!_showEvent.WaitOne(1000) || _exiting) continue;
                    Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray());
                }
                catch (ObjectDisposedException) { break; }
            }
        }) { IsBackground = true, Name = "ScreenFlow outra cópia" };
        listener.Start();
        return true;
    }

    /// <summary>O arquivo que o instalador deixou (lido uma vez e apagado). Sem ele, nada.</summary>
    private static Core.Settings.StartupOptions ReadInstallerRequests()
    {
        var path = Path.Combine(AppInfo.DataDirectory, Core.Settings.StartupOptions.FileName);
        try
        {
            if (!File.Exists(path)) return Core.Settings.StartupOptions.None;
            var text = new FileInfo(path).Length <= Core.Settings.StartupOptions.MaxFileLength ? File.ReadAllText(path) : string.Empty;
            File.Delete(path);
            var options = Core.Settings.StartupOptions.ParseFile(text);
            Log.Info($"Pedidos do instalador: {text.Trim()}");
            return options;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Pedidos do instalador não lidos: {exception.Message}");
            return Core.Settings.StartupOptions.None;
        }
    }

    private static string? ArgumentValue(string[] args, string name)
    {
        var index = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        return index + 1 < args.Length && !args[index + 1].StartsWith("--") ? args[index + 1] : "capturas";
    }

    /// <summary>Salva o relatório na pasta de logs, mostra no console (quando aberto por um terminal) e fecha.</summary>
    private void Finish(string report, string fileName, int exitCode)
    {
        var file = Path.Combine(Log.Directory, fileName);
        Directory.CreateDirectory(Log.Directory);
        File.WriteAllText(file, report);
        if (AttachConsole(-1))
        {
            Console.WriteLine();
            Console.WriteLine(report);
            Console.WriteLine($"Relatório salvo em {file}");
        }
        Log.Flush();
        Shutdown(exitCode);
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Erro na interface", e.Exception);
        e.Handled = true;
        if (AppServices.DemoMode || _headless) return;
        MessageBox.Show($"Algo deu errado: {e.Exception.Message}\n\nOs detalhes foram salvos no log.", AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        try { _instance?.ReleaseMutex(); } catch { }
        _instance?.Dispose();
        _showEvent?.Dispose();
        _links?.Dispose();
        Log.Info("Encerrando.");
        Log.Flush();
        base.OnExit(e);
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
