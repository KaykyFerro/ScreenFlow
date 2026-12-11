using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenFlow.App.Pages;
using ScreenFlow.App.Services;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Settings;
using ScreenFlow.Infrastructure.Capture;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.7.3) "O que transmitir": aparece toda vez que alguém aperta para transmitir (tela, câmera ou festa), antes de
/// qualquer pessoa ver alguma coisa. Na tela: qual monitor ou janela (com miniatura), o som (sem som, o PC ou só um
/// app) e a qualidade. Na câmera: qual câmera, a qualidade e o som. Na festa: o que toca (o PC ou um app).
/// </summary>
public static class GoLiveDialog
{
    /// <summary>O que a pessoa escolheu. <see cref="Source"/> só na tela; <see cref="Camera"/> só na câmera.</summary>
    public sealed record Choice(StreamMode Mode, CaptureTarget? Source, CameraDevice? Camera, Resolution Resolution, int Fps, StreamSound Sound);

    private const int ThumbWidth = 190;
    private const int ThumbHeight = 107;

    /// <summary>Abre a escolha (modal). Null: a pessoa cancelou.</summary>
    /// <param name="currentSourceId">A fonte marcada na tela de transmissão (vem marcada aqui também).</param>
    public static Choice? Ask(Window? owner, StreamMode mode, string? currentSourceId = null)
    {
        var window = Build(owner, mode, currentSourceId, out var result);
        return window.ShowDialog() == true ? result() : null;
    }

    /// <summary>Para as capturas do CI: mostra sem esperar resposta.</summary>
    internal static Window ShowDemo(Window owner, StreamMode mode)
    {
        var window = Build(owner, mode, null, out _);
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.ShowActivated = false;
        window.Show();
        return window;
    }

    private static Window Build(Window? owner, StreamMode mode, string? currentSourceId, out Func<Choice?> result)
    {
        var settings = AppServices.Settings.Current;
        var app = Application.Current;
        var body = new StackPanel();
        var perApp = AppServices.DemoMode || ProcessLoopbackCapture.Supported;

        // ── Som (vale para os três modos) ──
        var soundCombo = new ComboBox { MinWidth = 260 };
        var soundTouched = false;
        var filling = false;
        soundCombo.SelectionChanged += (_, _) => { if (!filling) soundTouched = true; };
        StreamSound? SelectedSound() => (soundCombo.SelectedItem as Choice<StreamSound>)?.Value;

        // ── Fonte (tela) ──
        CaptureTarget? chosenSource = null;
        var monitors = AppServices.Monitors();
        var tiles = new List<(RadioButton Tile, CaptureTarget Target)>();
        IReadOnlyList<MutedApp> runningApps = [];
        void SuggestSound(CaptureTarget target)
        {
            if (soundTouched || mode != StreamMode.Screen) return;
            var exe = target.Kind == CaptureKind.Window && !AppServices.DemoMode ? WindowDiscovery.ProcessExe(target.Handle) : null;
            var suggested = StreamPicks.DefaultSound(target.Kind, exe, runningApps, perApp, settings.AudioEnabled);
            SelectSound(suggested);
        }
        void SelectSound(StreamSound sound)
        {
            filling = true;
            soundCombo.SelectedItem = soundCombo.Items.OfType<Choice<StreamSound>>().FirstOrDefault(c => c.Value.On == sound.On && c.Value.OnlyApp?.Exe == sound.OnlyApp?.Exe)
                                      ?? soundCombo.Items.OfType<Choice<StreamSound>>().FirstOrDefault(c => c.Value.On == sound.On && c.Value.OnlyApp is null)
                                      ?? soundCombo.Items.OfType<object>().FirstOrDefault();
            filling = false;
        }

        ComboBox? qualityCombo = null;
        ComboBox? fpsCombo = null;
        ComboBox? cameraCombo = null;
        ComboBox? cameraQualityCombo = null;
        TextBlock? emptyText = null;

        switch (mode)
        {
            case StreamMode.Screen:
            {
                var screensTab = new RadioButton { Style = (Style)app.FindResource("Segment"), Content = "Telas", GroupName = "golive-tab", IsChecked = true };
                var windowsTab = new RadioButton { Style = (Style)app.FindResource("Segment"), Content = "Janelas", GroupName = "golive-tab", Margin = new Thickness(6, 0, 0, 0) };
                var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
                tabs.Children.Add(screensTab);
                tabs.Children.Add(windowsTab);
                body.Children.Add(tabs);

                var screensGrid = new WrapPanel();
                var windowsGrid = new WrapPanel { Visibility = Visibility.Collapsed };
                emptyText = new TextBlock { Style = (Style)app.FindResource("Muted"), Text = "Nenhuma janela aberta para transmitir.", Visibility = Visibility.Collapsed, Margin = new Thickness(2, 6, 0, 10) };
                var grids = new StackPanel();
                grids.Children.Add(screensGrid);
                grids.Children.Add(windowsGrid);
                grids.Children.Add(emptyText);
                body.Children.Add(new ScrollViewer { Content = grids, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

                var sources = monitors.Select(CaptureTarget.FromMonitor).ToList();
                if (MonitorLayout.CanCombine(monitors)) sources.Add(CaptureTarget.AllMonitors(monitors)); // (1.8.3) todos ao mesmo tempo
                var windows = AppServices.DemoMode ? DemoWindows() : WindowDiscovery.GetWindows();
                foreach (var target in sources.Concat(windows))
                {
                    var monitor = target.Kind == CaptureKind.Monitor ? MonitorLayout.Find(monitors, target.Id) : null;
                    var tile = SourceTile(target, monitor);
                    tile.Checked += (_, _) =>
                    {
                        chosenSource = target;
                        SuggestSound(target);
                    };
                    (target.Kind == CaptureKind.Monitor ? screensGrid : windowsGrid).Children.Add(tile);
                    tiles.Add((tile, target));
                }
                void ShowTab(bool windowsShown)
                {
                    screensGrid.Visibility = windowsShown ? Visibility.Collapsed : Visibility.Visible;
                    windowsGrid.Visibility = windowsShown ? Visibility.Visible : Visibility.Collapsed;
                    emptyText.Visibility = windowsShown && windowsGrid.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }
                screensTab.Checked += (_, _) => ShowTab(false);
                windowsTab.Checked += (_, _) => ShowTab(true);
                windowsTab.Content = windows.Count > 0 ? $"Janelas ({windows.Count})" : "Janelas";

                // Vem marcada a que estava escolhida (a mesma janela ou o mesmo monitor), senão o monitor principal.
                var initial = tiles.FirstOrDefault(t => t.Target.Id == currentSourceId).Tile
                              ?? tiles.FirstOrDefault(t => t.Target.Kind == CaptureKind.Monitor && monitors.FirstOrDefault(m => m.DeviceName == t.Target.Id)?.IsPrimary == true).Tile
                              ?? tiles.FirstOrDefault().Tile;
                if (initial is not null)
                {
                    if (tiles.First(t => t.Tile == initial).Target.Kind == CaptureKind.Window) windowsTab.IsChecked = true;
                    initial.IsChecked = true;
                }

                body.Children.Add(Section(app, "Som"));
                body.Children.Add(soundCombo);

                body.Children.Add(Section(app, "Qualidade"));
                qualityCombo = new ComboBox { MinWidth = 200 };
                qualityCombo.Fill(Resolution.All.Select(r => new Choice<Resolution>(r, $"{r.Label} · {r.Width} × {r.Height}")));
                qualityCombo.SelectValue(Resolution.FromLabel(settings.Resolution));
                fpsCombo = new ComboBox { MinWidth = 110, Margin = new Thickness(10, 0, 0, 0) };
                fpsCombo.Fill(Quality.FrameRates.Select(f => new Choice<int>(f, $"{f} FPS")));
                fpsCombo.SelectValue(settings.Fps, f => f);
                var quality = new StackPanel { Orientation = Orientation.Horizontal };
                quality.Children.Add(qualityCombo);
                quality.Children.Add(fpsCombo);
                body.Children.Add(quality);
                break;
            }
            case StreamMode.Camera:
            {
                body.Children.Add(Section(app, "Câmera", top: 0));
                cameraCombo = new ComboBox { MinWidth = 320 };
                cameraCombo.Items.Add("Procurando câmeras…");
                cameraCombo.SelectedIndex = 0;
                body.Children.Add(cameraCombo);
                body.Children.Add(Section(app, "Qualidade"));
                cameraQualityCombo = new ComboBox { MinWidth = 260 };
                cameraQualityCombo.Fill(OverviewPage.CameraQualities);
                cameraQualityCombo.SelectValue((Resolution.FromLabel(settings.CameraResolution), settings.CameraFps));
                body.Children.Add(cameraQualityCombo);
                body.Children.Add(Section(app, "Som"));
                body.Children.Add(soundCombo);
                break;
            }
            default:
                body.Children.Add(Section(app, "O que toca na festa", top: 0));
                body.Children.Add(soundCombo);
                body.Children.Add(new TextBlock
                {
                    Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 0, 0),
                    Text = "Escolha só o app da música para notificações, jogos e o resto do PC ficarem de fora. Dá para trocar com a festa no ar.",
                });
                break;
        }

        // A lista de sons começa com o PC e ganha os apps assim que o Windows responder.
        FillSound(soundCombo, StreamPicks.SoundOptions([], perApp, allowOff: mode != StreamMode.AudioOnly));
        SelectSound(InitialSound(mode, settings));
        _ = LoadAppsAsync();
        async Task LoadAppsAsync()
        {
            IReadOnlyList<RunningApp> running = [];
            if (AppServices.DemoMode) running = DemoData.PartyApps;
            else if (perApp)
            {
                try { running = await Task.Run(AppAudioCatalog.List); }
                catch (Exception exception) { Log.Warn($"Não deu para listar os apps abertos: {exception.Message}"); }
            }
            var apps = running.Select(r => (App: new MutedApp(r.Exe, r.Name), r.PlayingSound)).ToList();
            runningApps = apps.Select(a => a.App).ToList();
            var keep = SelectedSound();
            var options = StreamPicks.SoundOptions(apps, perApp, allowOff: mode != StreamMode.AudioOnly).ToList();
            // O app escolhido da última vez continua na lista mesmo fechado agora.
            if (keep?.OnlyApp is { } saved && options.All(o => o.OnlyApp?.Exe != saved.Exe)) options.Add(StreamSound.App(saved));
            FillSound(soundCombo, options);
            if (!soundTouched && mode == StreamMode.Screen && chosenSource is { } source) SuggestSound(source);
            else if (keep is not null) SelectSound(keep);
        }

        if (cameraCombo is not null) _ = LoadCamerasAsync(cameraCombo, settings.CameraId);

        var (title, message, glyph, tileStyle, confirmText) = mode switch
        {
            StreamMode.Camera => ("Transmitir a câmera", "Escolha a câmera e o som. Ninguém vê nada antes de você clicar em Ao vivo.", "", "IconTileCyan", "Ao vivo"),
            StreamMode.AudioOnly => ("Começar uma festa de música", "Escolha o que toca. Ninguém ouve nada antes de você começar.", "", "IconTileAmber", "Começar a festa"),
            _ => ("Transmitir a tela", "Escolha a tela ou a janela, o som e a qualidade. Ninguém vê nada antes de você clicar em Ao vivo.", "", "IconTilePink", "Ao vivo"),
        };
        var window = Dialog.Create(Dialog.Usable(owner), glyph, tileStyle, title, message, body, confirmText, "Cancelar", null, out var confirm);
        window.Width = mode == StreamMode.Screen ? 740 : 540;
        // O conteúdo ocupa a largura toda (sem o recuo do ícone do título).
        body.Margin = new Thickness(0, 18, 0, 0);
        confirm.Click += (_, _) =>
        {
            if (mode == StreamMode.Screen && chosenSource is null)
            {
                if (emptyText is not null)
                {
                    emptyText.Text = "Escolha uma tela ou uma janela.";
                    emptyText.Visibility = Visibility.Visible;
                }
                return;
            }
            if (mode == StreamMode.Camera && cameraCombo?.SelectedItem is not CameraDevice)
                return;
            window.DialogResult = true;
        };

        // As miniaturas chegam depois (o Windows leva alguns milissegundos por janela).
        window.Loaded += async (_, _) =>
        {
            foreach (var (tileButton, target) in tiles)
            {
                var monitor = target.Kind == CaptureKind.Monitor ? MonitorLayout.Find(monitors, target.Id) : null;
                BitmapSource? image;
                if (AppServices.DemoMode) image = target.Kind == CaptureKind.Monitor ? DemoData.ScreenFrame() : DemoData.CameraFrame();
                else
                {
                    try { image = await Task.Run(() => SourceThumbnails.Capture(target, monitor, ThumbWidth * 2, ThumbHeight * 2)); }
                    catch (Exception exception)
                    {
                        Log.Debug($"Miniatura: {exception.Message}");
                        image = null;
                    }
                }
                if (!window.IsVisible) return;
                if (image is not null && tileButton.Tag is Image holder) holder.Source = image;
            }
        };

        result = () =>
        {
            var sound = SelectedSound() ?? (mode == StreamMode.AudioOnly ? StreamSound.WholePc : StreamSound.Off);
            return mode switch
            {
                StreamMode.Camera when cameraCombo?.SelectedItem is CameraDevice camera
                    => CameraChoice(camera, cameraQualityCombo, sound),
                StreamMode.Camera => null,
                StreamMode.AudioOnly => new Choice(mode, null, null, Resolution.P720, 30, sound),
                _ => chosenSource is null ? null
                    : new Choice(mode, chosenSource, null, qualityCombo?.Value<Resolution>() ?? Resolution.P1080, fpsCombo?.SelectedItem is Choice<int> f ? f.Value : 60, sound),
            };
        };
        return window;
    }

    private static Choice CameraChoice(CameraDevice camera, ComboBox? quality, StreamSound sound)
    {
        var (resolution, fps) = quality?.Value<(Resolution, int)>() ?? default;
        return new Choice(StreamMode.Camera, null, camera, resolution ?? Resolution.P1080, fps > 0 ? fps : 30, sound);
    }

    private static StreamSound InitialSound(StreamMode mode, AppSettings settings) => mode == StreamMode.AudioOnly
        ? settings.PartyApp is { } party ? StreamSound.App(party) : StreamSound.WholePc
        : !settings.AudioEnabled ? StreamSound.Off
        : settings.StreamAudioApp is { } only ? StreamSound.App(only) : StreamSound.WholePc;

    private static void FillSound(ComboBox combo, IEnumerable<StreamSound> options)
        => combo.Fill(options.Select(o => new Choice<StreamSound>(o, o.Label)));

    private static async Task LoadCamerasAsync(ComboBox combo, string? savedId)
    {
        IReadOnlyList<CameraDevice> cameras;
        try { cameras = AppServices.DemoMode ? [new CameraDevice("demo", "Logitech C920 HD Pro")] : await CameraDiscovery.GetCamerasAsync(); }
        catch (Exception exception)
        {
            Log.Warn($"Câmeras: {exception.Message}");
            cameras = [];
        }
        combo.Items.Clear();
        foreach (var camera in cameras) combo.Items.Add(camera);
        if (cameras.Count == 0)
        {
            combo.Items.Add("Nenhuma câmera encontrada. Conecte uma webcam e tente de novo.");
            combo.SelectedIndex = 0;
            return;
        }
        combo.SelectedItem = cameras.FirstOrDefault(c => c.Id == savedId) ?? cameras[0];
    }

    private static TextBlock Section(Application app, string text, double top = 18)
        => new() { Style = (Style)app.FindResource("Label"), Text = text, Margin = new Thickness(2, top, 0, 8) };

    /// <summary>Um cartão com a miniatura e o nome (o <see cref="FrameworkElement.Tag"/> guarda a imagem, que chega depois).</summary>
    private static RadioButton SourceTile(CaptureTarget target, DisplayMonitor? monitor)
    {
        var app = Application.Current;
        var image = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var frame = new Border
        {
            Height = ThumbHeight, CornerRadius = new CornerRadius(6), ClipToBounds = true,
            Child = new Grid { Children = { new TextBlock { Style = (Style)app.FindResource("Icon"), Text = target.Kind == CaptureKind.Monitor ? "" : "", FontSize = 22, Opacity = 0.35, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, image } },
        };
        frame.SetResourceReference(Border.BackgroundProperty, "Background");
        var name = target.Kind == CaptureKind.Monitor
            ? (monitor?.FriendlyName is { Length: > 0 } friendly ? friendly : target.Label.Replace("Monitor · ", string.Empty)) + (monitor?.IsPrimary == true && monitor.FriendlyName?.Contains("principal", StringComparison.OrdinalIgnoreCase) != true ? " (principal)" : string.Empty)
            : target.Label.Replace("Janela · ", string.Empty);
        var detail = target.Kind == CaptureKind.Monitor
            ? $"{target.Width} × {target.Height}" + (target.RefreshRateHz > 0 ? $" · {target.RefreshRateHz} Hz" : string.Empty)
            : $"{target.Width} × {target.Height}";
        var content = new StackPanel { Margin = new Thickness(-8, -6, -8, -6) };
        content.Children.Add(frame);
        content.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 8, 18, 0), ToolTip = name });
        content.Children.Add(new TextBlock { Text = detail, Style = (Style)app.FindResource("Caption"), FontSize = 11.5, Margin = new Thickness(2, 2, 0, 0) });
        return new RadioButton
        {
            Style = (Style)app.FindResource("ModeCard"),
            GroupName = "golive-source",
            Width = 214,
            Margin = new Thickness(0, 0, 10, 10),
            Content = content,
            Tag = image,
        };
    }

    /// <summary>Janelas de exemplo para as capturas (o modo de demonstração não lista as janelas do PC).</summary>
    private static IReadOnlyList<CaptureTarget> DemoWindows() =>
    [
        new(CaptureKind.Window, "101", "Janela · Valorant", 1920, 1080, 0, 101),
        new(CaptureKind.Window, "102", "Janela · Spotify Premium", 1280, 800, 0, 102),
        new(CaptureKind.Window, "103", "Janela · Visual Studio Code", 1600, 900, 0, 103),
    ];
}
