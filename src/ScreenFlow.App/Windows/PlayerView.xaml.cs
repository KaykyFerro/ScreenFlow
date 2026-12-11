using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Settings;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Rendering;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Windows;

/// <summary>
/// Player: o vídeo é desenhado direto pela GPU (swapchain D3D11 numa janela nativa) ou, como alternativa, copiado pela
/// CPU. Na festa de música mostra o visualizador. Os controles somem com o mouse parado; com o vídeo na GPU eles ficam
/// em janelas sobrepostas, porque o WPF não desenha por cima de uma janela nativa. Quando a câmera vem junto com a
/// tela, ela aparece num quadrinho num canto (clique muda de canto, C esconde).
/// </summary>
public partial class PlayerView : UserControl
{
    private static readonly Uri DarkTheme = new("/Themes/Dark.xaml", UriKind.Relative);
    private readonly DispatcherTimer _hideControls = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _cameraWatch = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _host;
    private VideoSurface? _surface;
    private D3D11VideoPresenter? _presenter;
    private OverlayWindow? _controlsOverlay;
    private OverlayWindow? _statsOverlay;
    private OverlayWindow? _cameraOverlay;
    private DecodedFrame? _pending;
    private DecodedFrame? _pendingCamera;
    private WriteableBitmap? _bitmap;
    private WriteableBitmap? _cameraBitmap;
    private DateTime _lastCameraFrame = DateTime.MinValue;
    private bool _cameraExpected;
    private bool _cameraHidden;
    private bool _cameraDemo;
    private int _cameraCorner;
    private StreamMode _mode;
    private bool _gpuPath;
    private bool _demo;
    private bool _fullscreen;
    private double _volumeBeforeMute = 0.8;
    private int _framesShown;
    private DateTime _fpsWindow = DateTime.UtcNow;
    private double _displayFps;
    private bool _controlsShown = true;
    private bool _statsShown;
    // (1.7.6) O quadro é pequeno demais para a barra de controles / as estatísticas / as etiquetas: elas somem em vez de sair do quadro.
    private bool _barTooSmall, _statsTooSmall, _chromeTiny;
    private bool _tileQualityWanted, _tileRateWanted;
    private bool _shuttingDown;
    private bool _cleaned;
    private bool _gridSilent;

    // Controles de quem assiste (1.2.0)
    private readonly DispatcherTimer _mediaClock = new() { Interval = TimeSpan.FromMilliseconds(500) };
    /// <summary>Espera um pouco antes de tirar os botões da música (entre uma música e outra o Spotify some por um instante).</summary>
    private readonly DispatcherTimer _mediaGone = new() { Interval = TimeSpan.FromSeconds(4) };
    private static readonly TimeSpan MediaHold = TimeSpan.FromSeconds(4);
    private DateTime _mediaSeenAt = DateTime.MinValue;
    private bool _barMediaShown;
    private SystemMediaSession? _systemMedia;
    private string? _coverKey;
    private byte[]? _coverBytes;
    private bool _remoteOn;
    private RemoteStateMessage _remote = RemoteStateMessage.Disabled;
    private MediaStateMessage _media = MediaStateMessage.None;
    private AudioAppsMessage _apps = new([]);
    private string? _coverShown;
    private bool _seeking;
    // Minutagem (1.4.0): uma busca por vez, resolvida pela resposta do host (ou pela posição, com hosts antigos).
    private readonly SeekTracker _seek = new();
    private string? _seekSessionKey;

    public PlayerView(ViewerSession session, string host, StreamMode? expectedMode = null)
    {
        Session = session;
        _host = host;
        ExpectedMode = expectedMode;
        _mode = expectedMode ?? StreamMode.Screen;
        InitializeComponent();
        SetTitle($"{host} · ScreenFlow");
        BarTitle.Text = host;
        PartyHost.Text = host;

        var settings = AppServices.Settings.Current;
        VolumeSlider.Value = settings.Volume;
        if (settings.Volume > 0.001) _volumeBeforeMute = settings.Volume;
        _statsShown = settings.ShowStatsOverlay;
        _cameraCorner = settings.PlayerCameraCorner;
        _cameraFx = settings.PlayerCameraX;
        _cameraFy = settings.PlayerCameraY;
        _cameraWidthFraction = settings.PlayerCameraWidth;
        PartySpectrum.Source = () => Session.AudioMeter;

        session.FrameReady += frame => Interlocked.Exchange(ref _pending, frame);
        session.CameraFrameReady += frame => Interlocked.Exchange(ref _pendingCamera, frame);
        session.StateChanged += (state, message) => Dispatcher.BeginInvoke(() => ShowState(state, message));
        session.StatisticsUpdated += stats => Dispatcher.BeginInvoke(() => ShowStatistics(stats));
        session.ConfigChanged += config => Dispatcher.BeginInvoke(() => ApplyConfig(config));
        session.RenderPathChanged += gpu => Dispatcher.BeginInvoke(() =>
        {
            _gpuPath = gpu;
            UpdateLayers();
        });
        session.RemoteChanged += () => Dispatcher.BeginInvoke(OnRemoteChanged);
        session.ControlChanged += (_, note) => Dispatcher.BeginInvoke(() => OnControlChanged(note));
        session.MediaResult += result => Dispatcher.BeginInvoke(() =>
        {
            if (_seek.Resolve(result, Environment.TickCount64)) UpdateMediaPosition();
        });
        _mediaClock.Tick += (_, _) =>
        {
            _seek.Tick(Environment.TickCount64);
            UpdateMediaPosition();
            UpdateSystemMedia();
        };
        _mediaGone.Tick += (_, _) =>
        {
            _mediaGone.Stop();
            ShowRemote();
        };
        // As janelinhas acompanham a barra quando ela vai para a janela sobreposta (o nome do botão não é achado lá).
        RemoteQualityPopup.PlacementTarget = QualityButton;
        RemoteAppsPopup.PlacementTarget = AppsButton;

        CompositionTarget.Rendering += OnRendering;
        _hideControls.Tick += (_, _) => HideControls();
        _cameraWatch.Tick += (_, _) => UpdateCameraPip();
        Loaded += (_, _) => OnLoaded();
        Unloaded += (_, _) =>
        {
            DetachFromWindow();
            AppServices.Settings.Saved -= OnStreamSpeakerSaved;
        };
        IsVisibleChanged += (_, _) =>
        {
            UpdateOverlayVisibility();
            // (1.6.3) Escondido (outra tela do ScreenFlow, painel fechado), o player não pode continuar pegando o teclado.
            if (!IsVisible) StopControl();
            else RefreshControl();
        };
        _controlGeometry.Tick += (_, _) => UpdateControlGeometry();
        SizeChanged += (_, _) =>
        {
            ResizeCameraPip();
            UpdateSmallTile();
            FitControlBar();
            RepositionOverlays();
        };
        ShowState(ConnectionState.Connecting, $"Conectando em {host}…");
        UpdateLayers();
        UpdateStatsVisibility();
        PlaceCameraPip();
    }

    public ViewerSession Session { get; }

    /// <summary>
    /// (1.5.0) Pedido para este player ser o que toca o som quando há várias transmissões abertas em grade: ele foi
    /// ativado ou a pessoa mexeu no volume dele.
    /// </summary>
    public event Action<PlayerView>? AudioFocusRequested;

    /// <summary>O título que a janela do player mostra (quem transmite, e "sem som" na grade).</summary>
    public string Title { get; private set; } = "ScreenFlow";

    public event Action<string>? TitleChanged;

    private void SetTitle(string title)
    {
        Title = title;
        TitleChanged?.Invoke(title);
    }

    /// <summary>A pessoa pediu tela cheia (botão, F, F11 ou duplo clique): quem hospeda o player decide como e avisa com <see cref="SetFullscreenState"/>.</summary>
    public event Action? FullscreenRequested;

    /// <summary>O player já terminou de fechar (a sessão, o áudio e o decoder pararam): quem hospeda tira ele da tela.</summary>
    public event Action? Closed;

    /// <summary>O player começou a fechar (some da tela já, enquanto a sessão termina).</summary>
    public event Action? ShuttingDown;

    /// <summary>Verdadeiro quando o player mora dentro da janela do ScreenFlow (modo janela única) e não numa janela própria.</summary>
    public bool Embedded
    {
        get => _embedded;
        set
        {
            _embedded = value;
            PopOutButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateTileChrome();
        }
    }

    private bool _embedded;
    private OverlayWindow? _badgesOverlay;
    private OverlayWindow? _nameOverlay;

    /// <summary>(1.7.1) Quem está transmitindo (a pessoa da sala), quando se sabe: na chamada, o quadro dela vira este player.</summary>
    public Guid? PersonId { get; set; }

    /// <summary>(1.7.1) Pediu para sair da chamada e abrir numa janela separada.</summary>
    public event Action? PopOutRequested;

    private void PopOut_Click(object sender, RoutedEventArgs e) => PopOutRequested?.Invoke();

    /// <summary>(1.7.1) O nome no quadro da chamada ("Ana · tela") e quantos assistem.</summary>
    public void SetTileInfo(string name, int viewers)
    {
        TileNameText.Text = name;
        TileViewersText.Text = viewers == 1 ? "1 assistindo" : $"{viewers} assistindo";
        TileViewersChip.Visibility = viewers > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateTileChrome();
    }

    /// <summary>As etiquetas do quadro só aparecem dentro da chamada e com a transmissão chegando.</summary>
    private void UpdateTileChrome()
    {
        var show = _embedded && !_shuttingDown && !_chromeTiny && (_demo || Session.State == ConnectionState.Connected);
        var named = show && TileNameText.Text.Length > 0;
        if (_badgesOverlay is not null) _badgesOverlay.Visibility = show && IsVisible ? Visibility.Visible : Visibility.Hidden;
        else TileBadges.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (_nameOverlay is not null) _nameOverlay.Visibility = named && IsVisible ? Visibility.Visible : Visibility.Hidden;
        else TileName.Visibility = named ? Visibility.Visible : Visibility.Collapsed;
        // (1.7.6) A qualidade e a bitrate (1080p · 88 FPS · 7,1 Mbps) são estatísticas: só aparecem depois do clique no botão delas.
        TileQualityChip.Visibility = _statsShown && _tileQualityWanted ? Visibility.Visible : Visibility.Collapsed;
        TileRateChip.Visibility = _statsShown && _tileRateWanted ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A janela onde o player está agora (a própria ou a do ScreenFlow).</summary>
    public Window? HostWindow => Window.GetWindow(this);

    internal void RaiseAudioFocus() => AudioFocusRequested?.Invoke(this);

    /// <summary>O clique foi num botão, barra ou janelinha do player (não no vídeo): não é para pôr em foco.</summary>
    private static bool IsControlClick(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = node is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.RangeBase or System.Windows.Controls.Primitives.Popup or System.Windows.Controls.Primitives.TextBoxBase) return true;
        return false;
    }

    private void View_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsKeyboardFocusWithin) Focus();
        if (Embedded && _gridSilent) AudioFocusRequested?.Invoke(this);
        if (Embedded && e.ClickCount == 1 && !IsControlClick(e.OriginalSource)) Clicked?.Invoke(this);
    }

    // ───────────────────────── Janela que hospeda o player ─────────────────────────

    private Window? _attachedWindow;
    private long _lastOverlaySync;

    private void AttachToWindow()
    {
        var window = HostWindow;
        if (window is null || ReferenceEquals(window, _attachedWindow)) return;
        DetachFromWindow();
        _attachedWindow = window;
        window.LocationChanged += HostWindowMoved;
        window.StateChanged += HostWindowMoved;
    }

    private void DetachFromWindow()
    {
        if (_attachedWindow is null) return;
        _attachedWindow.LocationChanged -= HostWindowMoved;
        _attachedWindow.StateChanged -= HostWindowMoved;
        _attachedWindow = null;
    }

    private void HostWindowMoved(object? sender, EventArgs e) => RepositionOverlays();

    /// <summary>Os controles e as estatísticas só aparecem junto com o player (escondido, num painel fechado, eles somem também).</summary>
    private void UpdateOverlayVisibility()
    {
        var visible = IsVisible && !_shuttingDown;
        if (_controlsOverlay is not null) _controlsOverlay.Visibility = visible && !_barTooSmall ? Visibility.Visible : Visibility.Hidden;
        if (_statsOverlay is not null) _statsOverlay.Visibility = visible && _statsShown && !_statsTooSmall ? Visibility.Visible : Visibility.Hidden;
        UpdateTileChrome();
        UpdateCameraPip();
        if (visible) RepositionOverlays();
    }

    /// <summary>A janela que hospeda mudou o estado da tela cheia: o player acompanha (botão, cursor e posição das janelinhas).</summary>
    public void SetFullscreenState(bool fullscreen)
    {
        _fullscreen = fullscreen;
        FullscreenButton.Content = fullscreen ? "\uE73F" : "\uE740";
        if (!fullscreen) SetCursorHidden(false);
        RepositionOverlays();
    }

    /// <summary>
    /// (1.5.0) Na grade só um player toca o som por vez: os outros ficam em silêncio sem mexer no controle de volume
    /// (nem no volume guardado nas configurações), e voltam ao volume de antes quando recebem o som de volta.
    /// </summary>
    public void SetGridAudio(bool audible)
    {
        _gridSilent = !audible;
        Session.ReceiveAudio = audible;
        if (!audible)
        {
            _systemMedia?.Dispose();
            _systemMedia = null;
        }
        else StartSystemMedia();
        Session.Volume = audible ? (float)VolumeSlider.Value : 0f;
        SetTitle(audible ? $"{_host} · ScreenFlow" : $"{_host} (sem som) · ScreenFlow");
    }

    /// <summary>O modo anunciado na rede (antes de conectar). O modo real chega com a configuração do host.</summary>
    public StreamMode? ExpectedMode { get; }

    // ───────────────────────── Vídeo ─────────────────────────

    // (1.8.3) Trocar a saída das transmissões nos ajustes vale na hora para quem já está assistindo.
    private void OnStreamSpeakerSaved(AppSettings settings) => Session.SetSpeaker(settings.ResolveStreamSpeaker());

    private void OnLoaded()
    {
        AppServices.Settings.Saved -= OnStreamSpeakerSaved;
        AppServices.Settings.Saved += OnStreamSpeakerSaved;
        AttachToWindow();
        StartSystemMedia();
        if (Embedded) Focus();
        if (_demo || AppServices.DemoMode) return;
        // (1.7.6) O player muda de lugar na árvore (tela cheia, trocar de página, abrir e fechar a chamada) e o Loaded vem de novo:
        // criar outra superfície trocava a janela de vídeo que o D3D já usava, e o vídeo ficava preto ou parado.
        if (_surface is null && _presenter is null && AppServices.Settings.Current.GpuVideoRenderer) CreateSurface();
    }

    /// <summary>Cria a janela nativa do vídeo; o swapchain é criado assim que ela existir.</summary>
    private void CreateSurface()
    {
        try
        {
            var surface = new VideoSurface();
            surface.HandleCreated += () => CreatePresenter(surface);
            surface.PixelSizeChanged += (width, height) => _presenter?.Resize(width, height);
            surface.MouseMoved += () => Dispatcher.BeginInvoke(OnPointerMoved);
            surface.DoubleClicked += () => Dispatcher.BeginInvoke(ToggleFullscreen);
            _surface = surface;
            SurfaceHost.Child = surface;
            // Se a janela nativa ainda não existir depois do layout, mostra a área por um instante para forçar a criação.
            Dispatcher.BeginInvoke(() =>
            {
                if (surface.SurfaceHandle == 0 && !_shuttingDown) SurfaceHost.Visibility = Visibility.Visible;
            }, DispatcherPriority.Loaded);
        }
        catch (Exception exception)
        {
            Log.Warn($"Superfície de vídeo indisponível ({exception.Message}). Usando a CPU.");
            _surface = null;
            SurfaceHost.Child = null;
        }
    }

    private void CreatePresenter(VideoSurface surface)
    {
        if (_shuttingDown || surface.SurfaceHandle == 0 || _presenter is not null) return;
        try
        {
            var scale = VisualTreeHelper.GetDpi(this);
            var width = (int)Math.Max(1, Root.ActualWidth * scale.DpiScaleX);
            var height = (int)Math.Max(1, Root.ActualHeight * scale.DpiScaleY);
            _presenter = new D3D11VideoPresenter(surface.SurfaceHandle, width, height);
            Session.Presenter = _presenter;
            // O WPF não desenha por cima da janela nativa: controles e estatísticas vão para janelas sobrepostas.
            _controlsOverlay = MoveToOverlay(ControlBar, HorizontalAlignment.Center, VerticalAlignment.Bottom, new Thickness(0, 0, 0, 26));
            _statsOverlay = MoveToOverlay(StatsPanel, HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(18));
            if (_embedded)
            {
                _badgesOverlay = MoveToOverlay(TileBadges, HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(10));
                _nameOverlay = MoveToOverlay(TileName, HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(10));
                UpdateTileChrome();
            }
            UpdateStatsVisibility();
            UpdateLayers();
            UpdateCameraPip();
        }
        catch (Exception exception)
        {
            Log.Warn($"Player na GPU indisponível ({exception.Message}). O vídeo vai pela CPU.");
            _presenter?.Dispose();
            _presenter = null;
            Session.Presenter = null;
            SurfaceHost.Child = null;
            _surface = null;
        }
    }

    private OverlayWindow? MoveToOverlay(FrameworkElement element, HorizontalAlignment horizontal, VerticalAlignment vertical, Thickness margin)
    {
        if (HostWindow is not { } window) return null;
        Root.Children.Remove(element);
        element.Margin = new Thickness(0);
        element.HorizontalAlignment = HorizontalAlignment.Left;
        element.VerticalAlignment = VerticalAlignment.Top;
        element.Visibility = Visibility.Visible;
        var overlay = new OverlayWindow(window, this, element, horizontal, vertical, margin, new ResourceDictionary { Source = DarkTheme });
        if (IsVisible) overlay.Show();
        overlay.Reposition();
        return overlay;
    }

    private void RepositionOverlays()
    {
        _controlsOverlay?.Reposition();
        _statsOverlay?.Reposition();
        _cameraOverlay?.Reposition();
        _badgesOverlay?.Reposition();
        _nameOverlay?.Reposition();
    }

    /// <summary>O que aparece: vídeo pela GPU, vídeo pela CPU ou a festa de música.</summary>
    private void UpdateLayers()
    {
        var connected = _demo || Session.State == ConnectionState.Connected;
        var party = _mode == StreamMode.AudioOnly;
        var gpu = _presenter is { Failed: false } && _gpuPath;
        SurfaceHost.Visibility = connected && !party && gpu ? Visibility.Visible : Visibility.Collapsed;
        VideoImage.Visibility = connected && !party && !gpu ? Visibility.Visible : Visibility.Collapsed;
        PartyView.Visibility = party ? Visibility.Visible : Visibility.Collapsed;
        if (_surface is not null) _surface.SkipErase = gpu;
        UpdateCameraPip();
    }

    private void ApplyConfig(StreamConfigMessage config)
    {
        _mode = config.VideoEnabled ? config.Mode : StreamMode.AudioOnly;
        _cameraExpected = config.VideoEnabled && config.CameraOverlay;
        RefreshControl();
        if (Session.HostName.Length > 0)
        {
            SetTitle($"{Session.HostName} · ScreenFlow");
            BarTitle.Text = PartyHost.Text = Session.HostName;
            CameraLabel.Text = $"Câmera · {Session.HostName}";
        }
        if (_cameraExpected) _cameraWatch.Start();
        else _cameraWatch.Stop();
        UpdateLayers();
        ShowRemote();
    }

    // ───────────────────────── Controles de mídia do Windows (1.3.0) ─────────────────────────

    /// <summary>
    /// O player aparece no Windows como um player de música: no painel de mídia, nas teclas de mídia e nos apps que
    /// mostram o que está tocando.
    /// </summary>
    private void StartSystemMedia()
    {
        // Na grade só o player com som fica ligado aos controles de mídia do Windows (senão a tecla de pausa cai no player errado).
        if (_demo || AppServices.DemoMode || _gridSilent || _systemMedia is not null || !AppServices.Settings.Current.SystemMediaControls) return;
        var handle = HostWindow is { } host ? new WindowInteropHelper(host).Handle : IntPtr.Zero;
        if (handle == IntPtr.Zero) return;
        _systemMedia = SystemMediaSession.Create(handle);
        if (_systemMedia is null) return;
        _systemMedia.ButtonPressed += button => Dispatcher.BeginInvoke(() => OnSystemMediaButton(button));
        _systemMedia.SeekRequested += position => Dispatcher.BeginInvoke(() =>
        {
            if (RemoteMediaControls) _ = SeekToAsync(position.TotalSeconds);
        });
        UpdateSystemMedia();
    }

    /// <summary>Os botões mexem na música de quem transmite quando ele deixa; senão, tocar e pausar ligam e desligam o som aqui.</summary>
    private bool RemoteMediaControls => _remoteOn && _remote.CanControlMedia && _media.Available;

    private bool LocallyMuted => VolumeSlider.Value <= 0.001 || _gridSilent;

    private void OnSystemMediaButton(SystemMediaButton button)
    {
        if (_shuttingDown) return;
        ShowControls();
        if (RemoteMediaControls)
        {
            switch (button)
            {
                case SystemMediaButton.Play when !_media.Playing:
                case SystemMediaButton.Pause when _media.Playing:
                    MediaPlayPause_Click(this, new RoutedEventArgs());
                    break;
                case SystemMediaButton.Next when _media.CanNext:
                    _ = SendMediaAsync(MediaCommandMessage.Next);
                    break;
                case SystemMediaButton.Previous when _media.CanPrevious:
                    _ = SendMediaAsync(MediaCommandMessage.Previous);
                    break;
            }
            return;
        }
        if ((button == SystemMediaButton.Play && LocallyMuted) || (button is SystemMediaButton.Pause or SystemMediaButton.Stop && !LocallyMuted)) ToggleMute();
    }

    /// <summary>Conta para o Windows o que está tocando: a música de quem transmite (com a capa) ou a própria transmissão.</summary>
    private void UpdateSystemMedia()
    {
        if (_systemMedia is null || _shuttingDown) return;
        var host = Session.HostName.Length > 0 ? Session.HostName : _host;
        var remote = RemoteMediaControls;
        var playingHere = !LocallyMuted;
        SystemMediaState state;
        if (_remoteOn && _media.Available)
        {
            var media = _media;
            state = new SystemMediaState(
                media.Title.Length > 0 ? media.Title : media.AppName,
                media.Artist.Length > 0 ? media.Artist : media.AppName,
                $"{host} · ScreenFlow",
                CoverBytes(media.Cover),
                remote ? media.Playing : playingHere,
                CanPlayPause: !remote || media.CanPlayPause,
                CanPrevious: remote && media.CanPrevious,
                CanNext: remote && media.CanNext,
                Position: TimeSpan.FromSeconds(Math.Round(Session.MediaPosition)),
                Duration: TimeSpan.FromSeconds(Math.Round(media.DurationSeconds)),
                CanSeek: remote && !MediaSeek.Range(media).IsEmpty);
        }
        else
        {
            var title = _mode == StreamMode.AudioOnly ? $"Festa de música de {host}" : $"Transmissão de {host}";
            state = new SystemMediaState(title, "ScreenFlow · ao vivo", host, null, playingHere, CanPlayPause: true, CanPrevious: false, CanNext: false);
        }
        _systemMedia.Update(state with { Connecting = Session.State != ConnectionState.Connected });
    }

    /// <summary>A capa em bytes (a mesma matriz enquanto a capa não muda: o Windows só lê de novo quando ela troca).</summary>
    private byte[]? CoverBytes(string? base64)
    {
        if (base64 == _coverKey) return _coverBytes;
        _coverKey = base64;
        _coverBytes = null;
        if (string.IsNullOrEmpty(base64) || base64.Length > RemoteControl.MaxCoverBytes * 4 / 3 + 4) return null;
        try { _coverBytes = Convert.FromBase64String(base64); }
        catch (FormatException) { _coverBytes = null; }
        return _coverBytes;
    }

    /// <summary>Caminho pela CPU: copia o frame mais recente na hora da composição (sem fila, sem latência acumulada).</summary>
    /// <summary>(1.5.0) Na grade, o máximo de quadros por segundo desenhados aqui (0 = sem limite). Não muda o que o host manda.</summary>
    public int DisplayFpsLimit { get; set; }

    private long _lastDrawTicks;

    private void OnRendering(object? sender, EventArgs e)
    {
        ShowCameraFrame();
        // Dentro da janela do ScreenFlow o player pode mudar de lugar sem mudar de tamanho (menu recolhido, grade): as janelinhas acompanham.
        if (Embedded && IsVisible)
        {
            var tick = Environment.TickCount64;
            if (tick - _lastOverlaySync > 250)
            {
                _lastOverlaySync = tick;
                RepositionOverlays();
            }
        }
        if (DisplayFpsLimit > 0)
        {
            var ticks = System.Diagnostics.Stopwatch.GetTimestamp();
            // Um pouco de folga (90%) para o ritmo da tela não derrubar o FPS para a metade.
            if (ticks - _lastDrawTicks < System.Diagnostics.Stopwatch.Frequency / (double)DisplayFpsLimit * 0.9) return;
            _lastDrawTicks = ticks;
        }
        var frame = Interlocked.Exchange(ref _pending, null);
        if (frame is null) return;
        if (_bitmap is null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
        {
            _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
            VideoImage.Source = _bitmap;
        }
        // O lock segura o buffer enquanto ele é copiado (o decoder reaproveita três buffers).
        lock (frame) _bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Stride, 0);
        _framesShown++;
        var now = DateTime.UtcNow;
        if ((now - _fpsWindow).TotalSeconds >= 1)
        {
            _displayFps = _framesShown / (now - _fpsWindow).TotalSeconds;
            _framesShown = 0;
            _fpsWindow = now;
        }
    }

    // ───────────────────────── Câmera junto com a tela ─────────────────────────

    /// <summary>Copia o frame mais novo da câmera para o quadrinho (sempre pela CPU: é pequeno).</summary>
    private void ShowCameraFrame()
    {
        var frame = Interlocked.Exchange(ref _pendingCamera, null);
        if (frame is null) return;
        lock (frame)
        {
            if (_cameraBitmap is null || _cameraBitmap.PixelWidth != frame.Width || _cameraBitmap.PixelHeight != frame.Height)
            {
                _cameraBitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
                CameraBrush.ImageSource = _cameraBitmap;
                ResizeCameraPip();
            }
            _cameraBitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Stride, 0);
        }
        var wasStale = DateTime.UtcNow - _lastCameraFrame > CameraTimeout;
        _lastCameraFrame = DateTime.UtcNow;
        if (wasStale) UpdateCameraPip();
    }

    private static readonly TimeSpan CameraTimeout = TimeSpan.FromSeconds(3);

    /// <summary>O quadrinho aparece quando a câmera está chegando e a pessoa não escondeu.</summary>
    private void UpdateCameraPip()
    {
        var connected = _demo || Session.State == ConnectionState.Connected;
        var arriving = _cameraDemo || DateTime.UtcNow - _lastCameraFrame < CameraTimeout;
        var show = _cameraExpected && !_cameraHidden && connected && _mode == StreamMode.Screen && arriving && !_shuttingDown;
        if (show && _cameraOverlay is null && _presenter is not null && IsVisible && HostWindow is { WindowState: not WindowState.Minimized })
        {
            // Com o vídeo na GPU o quadrinho precisa de uma janela sobreposta; ela só nasce quando a câmera chega.
            var (horizontal, vertical, margin) = CameraPlacement;
            _cameraOverlay = MoveToOverlay(CameraPip, horizontal, vertical, margin);
        }
        if (_cameraOverlay is not null) _cameraOverlay.Visibility = show && IsVisible ? Visibility.Visible : Visibility.Hidden;
        else CameraPip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CameraButton.Visibility = _cameraExpected && _mode == StreamMode.Screen ? Visibility.Visible : Visibility.Collapsed;
        CameraButton.SetResourceReference(ForegroundProperty, _cameraHidden ? "Text" : "AccentText");
        CameraButton.ToolTip = _cameraHidden ? "Mostrar a câmera (C)" : arriving ? "Esconder a câmera (C)" : "A câmera de quem transmite ainda não chegou (C esconde)";
    }

    // (1.7.5) A webcam de quem transmite fica onde quem assiste quiser: arrasta para mudar de lugar, puxa o canto de baixo (ou usa a
    // rodinha) para mudar o tamanho. A posição e o tamanho valem em frações do player (CameraPipLayout) e ficam guardados.
    private double _cameraFx = -1, _cameraFy = -1, _cameraWidthFraction;
    private enum PipDrag { None, Move, Resize }
    private PipDrag _pipDrag;
    private bool _pipMoved;
    private Point _pipStart;
    private double _pipStartX, _pipStartY, _pipStartWidth;

    private double CameraAspect()
        => _cameraBitmap is { PixelWidth: > 0 } bitmap ? bitmap.PixelHeight / (double)bitmap.PixelWidth
            : CameraBrush.ImageSource is BitmapSource { PixelWidth: > 0 } source ? source.PixelHeight / (double)source.PixelWidth
            : 9 / 16.0;

    /// <summary>O tamanho e o lugar do quadrinho no player (o player mudou de tamanho, a câmera chegou ou a pessoa mexeu).</summary>
    private void ResizeCameraPip() => PlaceCameraPip();

    private (double Width, double Height, double X, double Y) CameraBox()
    {
        var aspect = Math.Clamp(CameraAspect(), 0.4, 1.4);
        var width = CameraPipLayout.Width(ActualWidth, ActualHeight, aspect, _cameraWidthFraction);
        var height = Math.Round(width * aspect);
        var (x, y) = CameraPipLayout.Place(ActualWidth, ActualHeight, width, height, _cameraFx, _cameraFy, _cameraCorner);
        return (width, height, x, y);
    }

    /// <summary>A posição inicial da janelinha sobreposta (canto de cima à esquerda do quadrinho).</summary>
    private (HorizontalAlignment Horizontal, VerticalAlignment Vertical, Thickness Margin) CameraPlacement
    {
        get
        {
            var (_, _, x, y) = CameraBox();
            return (HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(x, y, 0, 0));
        }
    }

    private void PlaceCameraPip()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var (width, height, x, y) = CameraBox();
        CameraPip.Width = width;
        CameraPip.Height = height;
        if (_cameraOverlay is not null)
        {
            _cameraOverlay.SetPlacement(HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(x, y, 0, 0));
            return;
        }
        CameraPip.HorizontalAlignment = HorizontalAlignment.Left;
        CameraPip.VerticalAlignment = VerticalAlignment.Top;
        CameraPip.Margin = new Thickness(x, y, 0, 0);
    }

    /// <summary>Onde o mouse está na tela, em pixels (não muda quando a janelinha sobreposta se mexe junto).</summary>
    private static Point ScreenPoint(FrameworkElement element, MouseEventArgs e) => element.PointToScreen(e.GetPosition(element));

    private double PipScale => Math.Max(0.5, VisualTreeHelper.GetDpi(CameraPip).DpiScaleX);

    private void BeginPipDrag(FrameworkElement source, MouseButtonEventArgs e, PipDrag kind)
    {
        var (width, _, x, y) = CameraBox();
        _pipDrag = kind;
        _pipMoved = false;
        _pipStart = ScreenPoint(source, e);
        _pipStartX = x;
        _pipStartY = y;
        _pipStartWidth = width;
        source.CaptureMouse();
        e.Handled = true;
    }

    private void CameraPip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Duas vezes seguidas: volta para o próximo canto (e esquece a posição escolhida).
        if (e.ClickCount == 2)
        {
            _cameraCorner = (_cameraCorner + 1) % 3;
            _cameraFx = _cameraFy = -1;
            SaveCameraPlacement();
            PlaceCameraPip();
            e.Handled = true;
            return;
        }
        BeginPipDrag(CameraPip, e, PipDrag.Move);
    }

    private void CameraPip_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pipDrag != PipDrag.Move || e.LeftButton != MouseButtonState.Pressed) return;
        var now = ScreenPoint(CameraPip, e);
        var dx = (now.X - _pipStart.X) / PipScale;
        var dy = (now.Y - _pipStart.Y) / PipScale;
        if (!_pipMoved && Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
        _pipMoved = true;
        (_cameraFx, _cameraFy) = CameraPipLayout.Fractions(ActualWidth, ActualHeight, CameraPip.Width, CameraPip.Height, _pipStartX + dx, _pipStartY + dy);
        PlaceCameraPip();
        e.Handled = true;
    }

    private void CameraPip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pipDrag != PipDrag.Move) return;
        EndPipDrag(CameraPip);
        e.Handled = true;
    }

    private void CameraPip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // A captura se perdeu no meio (outra janela tomou o mouse): o que já foi mexido fica guardado.
        if (_pipDrag == PipDrag.None) return;
        _pipDrag = PipDrag.None;
        SaveCameraPlacement();
    }

    private void EndPipDrag(FrameworkElement source)
    {
        _pipDrag = PipDrag.None;
        source.ReleaseMouseCapture();
        if (_pipMoved) SaveCameraPlacement();
    }

    private void CameraGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => BeginPipDrag(CameraGrip, e, PipDrag.Resize);

    private void CameraGrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pipDrag != PipDrag.Resize || e.LeftButton != MouseButtonState.Pressed) return;
        var now = ScreenPoint(CameraGrip, e);
        // Maior para a direita e para baixo; a largura manda e a altura segue a proporção da câmera.
        var aspect = Math.Clamp(CameraAspect(), 0.4, 1.4);
        var delta = ((now.X - _pipStart.X) + (now.Y - _pipStart.Y) / aspect) / 2 / PipScale;
        _pipMoved = true;
        ResizeCameraTo(_pipStartWidth + delta, _pipStartX, _pipStartY);
        e.Handled = true;
    }

    private void CameraGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pipDrag != PipDrag.Resize) return;
        EndPipDrag(CameraGrip);
        e.Handled = true;
    }

    private void CameraPip_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var (width, _, x, y) = CameraBox();
        ResizeCameraTo(width * Math.Pow(1.07, e.Delta / 120.0), x, y);
        SaveCameraPlacement();
        e.Handled = true;
    }

    /// <summary>Muda a largura mantendo o canto de cima à esquerda onde está (o quadrinho não pula).</summary>
    private void ResizeCameraTo(double width, double x, double y)
    {
        _cameraWidthFraction = CameraPipLayout.FractionOf(width, ActualWidth);
        var aspect = Math.Clamp(CameraAspect(), 0.4, 1.4);
        var real = CameraPipLayout.Width(ActualWidth, ActualHeight, aspect, _cameraWidthFraction);
        (_cameraFx, _cameraFy) = CameraPipLayout.Fractions(ActualWidth, ActualHeight, real, Math.Round(real * aspect), x, y);
        PlaceCameraPip();
    }

    private void SaveCameraPlacement()
    {
        var settings = AppServices.Settings.Current;
        settings.PlayerCameraCorner = _cameraCorner;
        settings.PlayerCameraX = _cameraFx;
        settings.PlayerCameraY = _cameraFy;
        settings.PlayerCameraWidth = _cameraWidthFraction;
    }

    private void Camera_Click(object sender, RoutedEventArgs e) => ToggleCamera();

    private void ToggleCamera()
    {
        if (!_cameraExpected) return;
        _cameraHidden = !_cameraHidden;
        UpdateCameraPip();
    }

    // ───────────────────────── Estado e estatísticas ─────────────────────────

    private void ShowState(ConnectionState state, string message)
    {
        // (1.5.0) O host encerrou ou está trocando de modo: o player espera e entra sozinho na transmissão nova.
        var following = !_demo && state == ConnectionState.Reconnecting && Session.WaitingForHost;
        var (title, glyph, background, foreground, busy) = state switch
        {
            ConnectionState.Connecting => ("Conectando…", "", "AccentSoft", "AccentText", true),
            ConnectionState.WaitingApproval => ("Esperando aprovação", "", "VioletSoft", "Violet", true),
            ConnectionState.Reconnecting when following => ("Esperando a próxima transmissão", "", "VioletSoft", "Violet", true),
            ConnectionState.Reconnecting => ("Reconectando…", "", "AmberSoft", "Amber", true),
            ConnectionState.Error => ("Não deu para assistir", "", "DangerSoft", "Danger", false),
            ConnectionState.Closed => ("A transmissão terminou", "", "SurfaceRaised", "TextMuted", false),
            _ => ("Conectado", "", "AccentSoft", "AccentText", false),
        };
        StateTitle.Text = title;
        StateMessage.Text = message;
        StateIcon.Text = glyph;
        StateTile.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, background);
        StateTile.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, background);
        StateIcon.SetResourceReference(ForegroundProperty, foreground);
        StateProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StateProgress.IsIndeterminate = busy;
        StateButtons.Visibility = state is ConnectionState.Error or ConnectionState.Closed || following ? Visibility.Visible : Visibility.Collapsed;
        StateOverlay.Visibility = state == ConnectionState.Connected ? Visibility.Collapsed : Visibility.Visible;
        UpdateLayers();
        UpdateTileChrome();
        if (state == ConnectionState.Connected) _hideControls.Start();
        else ShowControls();
        UpdateSystemMedia();
        if (state != ConnectionState.Connected) _controlAsked = false;
        RefreshControl();
    }

    private void ShowStatistics(ViewerStatistics s)
    {
        // (1.7.1) As etiquetas do quadro da chamada: "1440p · 165 FPS" e "12 Mbps" (na festa, a qualidade do som).
        var partyStats = s.Mode == StreamMode.AudioOnly || s.Width == 0;
        TileQualityText.Text = partyStats ? $"Festa de música · {Math.Max(0, s.AudioKbps / 2):0} kbps" : $"{s.Height}p · {s.Fps:0} FPS";
        _tileQualityWanted = partyStats ? s.AudioKbps > 0 : true;
        TileRateText.Text = $"{s.BitrateMbps:0.#} Mbps";
        _tileRateWanted = !partyStats && s.BitrateMbps > 0;
        TileQualityChip.Visibility = _statsShown && _tileQualityWanted ? Visibility.Visible : Visibility.Collapsed;
        TileRateChip.Visibility = _statsShown && _tileRateWanted ? Visibility.Visible : Visibility.Collapsed;
        if (partyStats)
        {
            PartyQuality.Text = s.AudioKbps > 0 ? $"{s.AudioKbps / 2:0} kbps" : "—";
            PartyBuffer.Text = $"{s.AudioBufferMs:0} ms";
            PartyPing.Text = $"{s.RoundTripMs:0} ms";
            PartyRecovered.Text = s.AudioRecovered.ToString("N0");
            StatsText.Text =
                $"Modo          festa de música (só áudio)\n" +
                $"Recebendo     {s.AudioKbps,6:0} kbps (com cópia de segurança)\n" +
                $"Buffer        {s.AudioBufferMs,6:0} ms\n" +
                $"Ping (RTT)    {s.RoundTripMs,6:0} ms\n" +
                $"Perda         {s.LossRate,6:P1}\n" +
                $"Recuperados   {s.AudioRecovered,6:N0} pacotes";
            return;
        }
        var path = s.GpuRendering ? "GPU (D3D11)" : $"CPU · tela {_displayFps:0} FPS";
        StatsText.Text =
            $"FPS           {s.Fps,6:0}\n" +
            $"Bitrate       {s.BitrateMbps,6:0.0} Mbps\n" +
            $"Latência      {(s.LatencyMs > 0 ? $"{s.LatencyMs,6:0} ms" : "     —")}\n" +
            $"Ping (RTT)    {s.RoundTripMs,6:0} ms\n" +
            $"Perda         {s.LossRate,6:P1} agora · {s.TotalLossRate:P2} desde que entrou\n" +
            $"Codec         {s.Codec} · {s.Width}×{s.Height}\n" +
            $"Decoder       {s.Decoder}\n" +
            $"Desenho       {path}\n" +
            $"Áudio         buffer {s.AudioBufferMs:0} ms\n" +
            (s.CameraFps > 0 ? $"Câmera        {s.CameraWidth}×{s.CameraHeight} · {s.CameraFps:0} FPS\n" : _cameraExpected ? "Câmera        esperando a câmera de quem transmite\n" : string.Empty) +
            $"Recuperados   {s.FecRecovered:N0} pelo FEC · {s.NackRecovered:N0} reenviados\n" +
            $"Perdidos      {LostFrames(s)}\n" +
            $"Qualidade     {s.QualityReason}";
    }

    /// <summary>"0 frames", ou "12 frames (9 incompletos · 3 não chegaram)", e o que o decoder deixou para trás.</summary>
    private static string LostFrames(ViewerStatistics s)
    {
        var parts = new List<string>(3);
        if (s.FramesExpired > 0) parts.Add($"{s.FramesExpired:N0} incompletos");
        if (s.FramesMissing > 0) parts.Add($"{s.FramesMissing:N0} não chegaram");
        if (s.FramesSuperseded > 0) parts.Add($"{s.FramesSuperseded:N0} pulados por um keyframe");
        var text = $"{s.FramesDropped:N0} frames" + (parts.Count > 0 && parts.Count < 4 && s.FramesDropped > 0 ? $" ({string.Join(" · ", parts)})" : string.Empty);
        if (s.DecoderLate > 0) text += $" · decoder atrasou {s.DecoderLate:N0}";
        return text;
    }

    // ───────────────────────── Controles ─────────────────────────

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_gridSilent && IsLoaded) AudioFocusRequested?.Invoke(this);
        Session.Volume = _gridSilent ? 0f : (float)e.NewValue;
        MuteButton.Content = e.NewValue <= 0.001 ? "" : e.NewValue < 0.34 ? "" : e.NewValue < 0.67 ? "" : "";
        AppServices.Settings.Current.Volume = e.NewValue;
        if ((e.OldValue <= 0.001) != (e.NewValue <= 0.001)) UpdateSystemMedia();
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (_gridSilent)
        {
            AudioFocusRequested?.Invoke(this);
            return;
        }
        if (VolumeSlider.Value > 0.001)
        {
            _volumeBeforeMute = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else VolumeSlider.Value = _volumeBeforeMute;
    }

    private void Stats_Click(object sender, RoutedEventArgs e) => ToggleStats();

    private void ToggleStats()
    {
        _statsShown = !_statsShown;
        AppServices.Settings.Current.ShowStatsOverlay = _statsShown;
        UpdateStatsVisibility();
    }

    private void UpdateStatsVisibility()
    {
        StatsButton.SetResourceReference(ForegroundProperty, _statsShown ? "AccentText" : "Text");
        if (_statsOverlay is not null) _statsOverlay.Visibility = _statsShown && !_statsTooSmall && IsVisible && !_shuttingDown ? Visibility.Visible : Visibility.Hidden;
        else StatsPanel.Visibility = _statsShown && !_statsTooSmall ? Visibility.Visible : Visibility.Collapsed;
        UpdateTileChrome();
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen() => FullscreenRequested?.Invoke();

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleFullscreen();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.F11:
            case Key.F:
                ToggleFullscreen();
                break;
            case Key.Escape when _fullscreen: ToggleFullscreen(); break;
            case Key.F3:
            case Key.I:
                ToggleStats();
                break;
            case Key.M: ToggleMute(); break;
            case Key.C when _cameraExpected: ToggleCamera(); break;
            // ← e → (ou J e L) voltam e avançam 10 s no vídeo de quem transmite, quando dá; a barra com foco cuida das setas sozinha.
            case Key.Left or Key.J when !SeekRangeNow.IsEmpty && !(Keyboard.FocusedElement is Slider): _ = SkipAsync(-MediaSeek.SkipSeconds); break;
            case Key.Right or Key.L when !SeekRangeNow.IsEmpty && !(Keyboard.FocusedElement is Slider): _ = SkipAsync(MediaSeek.SkipSeconds); break;
            case Key.Up: VolumeSlider.Value = Math.Min(1, VolumeSlider.Value + 0.05); break;
            case Key.Down: VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 0.05); break;
            default: return;
        }
        ShowControls();
        e.Handled = true;
    }

    private void Window_MouseMove(object sender, MouseEventArgs e) => OnPointerMoved();

    /// <summary>
    /// O mouse andou sobre o player: mostra a barra. (1.6.3) Controlando o PC do host, a barra só aparece com o mouse
    /// perto da borda de baixo; antes ela pulava a cada movimento por cima do jogo e tomava os cliques daquela faixa.
    /// </summary>
    private void OnPointerMoved()
    {
        if (_capture is { Running: true } && Session.ControlScope.HasFlag(RemoteControlScope.Mouse) && !PointerNearBottom()) return;
        ShowControls();
    }

    private void ShowControls()
    {
        SetCursorHidden(false);
        if (!_controlsShown)
        {
            _controlsShown = true;
            ControlBar.IsHitTestVisible = true;
            ControlBar.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
        }
        _hideControls.Stop();
        if (_demo || Session.State == ConnectionState.Connected) _hideControls.Start();
    }

    private void HideControls()
    {
        _hideControls.Stop();
        if (ControlBar.IsMouseOver || RemoteQualityPopup.IsOpen || RemoteAppsPopup.IsOpen || Session.State != ConnectionState.Connected) return;
        _controlsShown = false;
        ControlBar.IsHitTestVisible = false;
        ControlBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)));
        if (_fullscreen) SetCursorHidden(true);
    }

    private void SetCursorHidden(bool hidden)
    {
        Cursor = hidden ? Cursors.None : null;
        if (_surface is not null) _surface.HideCursor = hidden;
    }

    // ───────────────────────── Controle remoto do PC (1.6.0) ─────────────────────────

    private RemoteInputCapture? _capture;
    private RemoteInputCapture? _padCapture;
    private bool _controlAsked;
    private string? _controlNote;
    private bool _controlCut;
    private RemoteControlScope _lastControlScope;
    private readonly DispatcherTimer _controlGeometry = new() { Interval = TimeSpan.FromMilliseconds(100) };

    /// <summary>
    /// Onde está o player agora, em pixels físicos (o mesmo sistema do mouse que os ganchos recebem), e a barra de
    /// controles, onde o clique fica com quem assiste. Null: o player não está na tela.
    /// </summary>
    private CaptureGeometry? ControlGeometry()
    {
        if (!Root.IsVisible || Root.ActualWidth <= 0 || PresentationSource.FromVisual(Root) is null || HostWindow is not { } window) return null;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return null;
        var view = ScreenRectOf(Root);
        if (view is not { } area) return null;
        var passThrough = new List<ScreenRect>(3);
        if (_controlsShown && ScreenRectOf(ControlBar) is { } bar) passThrough.Add(bar);
        foreach (var popup in new[] { RemoteQualityPopup, RemoteAppsPopup })
            if (popup.IsOpen && popup.Child is FrameworkElement child && ScreenRectOf(child) is { } open) passThrough.Add(open);
        // (1.7.5) A webcam também é do player: controlando o PC, arrastar ou redimensionar a câmera não vai clicar no host.
        if (CameraPip.IsVisible && ScreenRectOf(CameraPip) is { } camera) passThrough.Add(camera);
        var config = Session.Config;
        // (1.7.0) O teclado só vai para o host com o foco no player: na chamada, o chat e os outros quadros ficam na mesma janela.
        return new CaptureGeometry(handle, area, config?.Width ?? 0, config?.Height ?? 0, [.. passThrough], KeysToHost: IsKeyboardFocusWithin);
    }

    private static ScreenRect? ScreenRectOf(FrameworkElement element)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || PresentationSource.FromVisual(element) is not { } source) return null;
        var scale = source.CompositionTarget.TransformToDevice;
        var origin = element.PointToScreen(new Point(0, 0));
        return new ScreenRect((int)Math.Round(origin.X), (int)Math.Round(origin.Y),
            (int)Math.Round(element.ActualWidth * scale.M11), (int)Math.Round(element.ActualHeight * scale.M22));
    }

    private bool PointerNearBottom()
    {
        if (ScreenRectOf(Root) is not { } view || !GetCursorPos(out var cursor) || PresentationSource.FromVisual(Root) is not { } source) return true;
        return cursor.Y >= view.Bottom - 140 * source.CompositionTarget.TransformToDevice.M22;
    }

    private void UpdateControlGeometry()
    {
        var geometry = _capture is { Running: true } || _padCapture is { Running: true } ? ControlGeometry() : null;
        if (_capture is not { Running: true } && _padCapture is not { Running: true }) { _controlGeometry.Stop(); return; }
        if (_capture is { Running: true } capture) capture.Update(geometry);
        if (_padCapture is { Running: true } pad) pad.Update(geometry);
    }

    private static RemoteControlScope PcScope(RemoteControlScope scope) => scope & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard);

    /// <summary>
    /// (1.7.5) O controle de jogo de quem assiste vale sempre (o host não precisa liberar): com o player na frente, o controle
    /// ligado neste PC vai para o jogo do host. Só ele; mouse e teclado continuam do PC de quem assiste até o host liberar.
    /// </summary>
    private void EnsureGamepad(bool wanted)
    {
        if (!wanted)
        {
            if (_padCapture is { Running: true } running) running.Stop();
            return;
        }
        if (_capture is { Running: true } || _padCapture is { Running: true }) return;
        _padCapture ??= new RemoteInputCapture(Session, Dispatcher, () => { });
        if (_padCapture.Start(ControlGeometry(), gamepadOnly: true)) _controlGeometry.Start();
    }

    /// <summary>
    /// O botão aparece só quando o host entende o controle remoto e a transmissão é de tela. Mostra o que o host liberou,
    /// o pedido em andamento e a resposta dele.
    /// </summary>
    private void RefreshControl()
    {
        if (_demo || _shuttingDown) return;
        var available = Session.ControlAvailable && _mode == StreamMode.Screen && Session.State == ConnectionState.Connected;
        var all = available ? Session.ControlScope : RemoteControlScope.None;
        // Mouse, teclado e controle de jogo dependem, cada um, do "sim" do host.
        var scope = PcScope(all);
        if (scope == RemoteControlScope.None && _capture is { Running: true }) _capture.Stop();
        // Com mouse e teclado em uso, a captura completa já leva o controle de jogo; senão, o controle de jogo anda sozinho.
        EnsureGamepad(all.HasFlag(RemoteControlScope.Gamepad) && IsVisible && _capture is not { Running: true });
        var running = _capture is { Running: true };
        ControlButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        var text = running ? $"Controlando ({Describe(scope)}) · Ctrl+Alt+Home para sair"
            : scope != RemoteControlScope.None ? $"Liberado: {Describe(scope)}. Clique no botão para controlar"
            : _controlNote == ControlGrantMessage.NoteNotAllowed ? "Seu cargo neste servidor não deixa pedir controle remoto"
            : _controlNote == ControlGrantMessage.NoteDenied ? "Quem transmite recusou o pedido. Dá para pedir de novo em alguns segundos"
            : _controlAsked ? "Pedido enviado: quem transmite decide"
            : _controlCut ? "Quem transmite cortou o controle"
            : _padCapture is { Running: true } ? "Controle de jogo ligado (mouse e teclado: peça ao host)"
            : string.Empty;
        ControlLabel.Text = text;
        ControlLabel.Visibility = available && text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ControlButton.ToolTip = running ? "Parar de controlar (Ctrl+Alt+Home)"
            : scope != RemoteControlScope.None ? "Controlar o PC de quem transmite"
            : _controlAsked ? "Pedir de novo para controlar o PC de quem transmite"
            : "Pedir para controlar o PC de quem transmite (só ele pode liberar)";
        if (running || scope != RemoteControlScope.None) ControlButton.SetResourceReference(ForegroundProperty, running ? "Danger" : "AccentText");
        else ControlButton.ClearValue(ForegroundProperty);
        FitControlBar();
    }

    private static string Describe(RemoteControlScope scope)
        => string.Join(", ", new[] { scope.HasFlag(RemoteControlScope.Mouse) ? "mouse" : null, scope.HasFlag(RemoteControlScope.Keyboard) ? "teclado" : null,
            scope.HasFlag(RemoteControlScope.Gamepad) ? "controle de jogo" : null }.OfType<string>());

    private void OnControlChanged(string? note)
    {
        var scope = Session.ControlScope;
        // Quem transmite cortou (botão, tecla de pânico): fica escrito, para não parecer que travou.
        scope = PcScope(scope);
        _controlCut = scope == RemoteControlScope.None && _lastControlScope != RemoteControlScope.None;
        _lastControlScope = scope;
        if (scope != RemoteControlScope.None) _controlAsked = false;
        // Só a resposta mais nova vale (um "não pode" antigo some quando o host libera).
        _controlNote = note ?? (scope == RemoteControlScope.None ? null : _controlNote);
        if (note is ControlGrantMessage.NoteNotAllowed or ControlGrantMessage.NoteDenied) _controlAsked = false;
        RefreshControl();
    }

    /// <summary>(1.7.0) O botão de controle remoto da barra da chamada: este player tem controle para pedir, usar ou largar.</summary>
    public bool CanRemoteControl => ControlButton.Visibility == Visibility.Visible;

    /// <summary>(1.7.0) O mesmo que clicar no botão de controle remoto do player (pede, controla ou larga).</summary>
    public void ToggleRemoteControl() => Control_Click(this, new RoutedEventArgs());

    /// <summary>(1.7.0) Os cliques e as teclas desta transmissão: avisa quando o player foi clicado (para a chamada pôr em foco).</summary>
    public event Action<PlayerView>? Clicked;

    private DateTime _lastAskAt = DateTime.MinValue;
    private static readonly TimeSpan AskInterval = RemoteControlRequests.RenotifyInterval;

    private async void Control_Click(object sender, RoutedEventArgs e)
    {
        if (_capture is { Running: true }) { StopControl(); return; }
        if (PcScope(Session.ControlScope) == RemoteControlScope.None)
        {
            // Pedir de novo tem intervalo (o mesmo do host): sem isso, clicar sem parar encheria a tela de quem transmite de avisos.
            var sinceAsk = DateTime.UtcNow - _lastAskAt;
            if (sinceAsk < AskInterval)
            {
                ControlLabel.Text = $"Espere {Math.Ceiling((AskInterval - sinceAsk).TotalSeconds):0} s para pedir de novo";
                ControlLabel.Visibility = Visibility.Visible;
                return;
            }
            _lastAskAt = DateTime.UtcNow;
            _controlNote = null;
            _controlCut = false;
            // O host já vê se a pessoa tem um controle de jogo ligado (aí ele já vem marcado na janela dele).
            _controlAsked = await Session.RequestControlAsync(wantsGamepad: RemoteInputCapture.GamepadConnected());
            if (!_controlAsked) ControlLabel.Text = "Não deu para mandar o pedido. Tente de novo.";
            RefreshControl();
            return;
        }
        // A captura completa (mouse, teclado e controle de jogo) toma o lugar da que só levava o controle de jogo.
        if (_padCapture is { Running: true } padOnly) padOnly.Stop();
        _capture ??= CreateCapture();
        _capture.Start(ControlGeometry());
        _controlGeometry.Start();
        // O teclado só vai para o host com o player na frente.
        HostWindow?.Activate();
        Focus();
        // (1.7.0) Com o foco no player, o teclado já vai para o host (sem esperar a próxima conferência da posição).
        UpdateControlGeometry();
        RefreshControl();
    }

    private RemoteInputCapture CreateCapture()
    {
        var capture = new RemoteInputCapture(Session, Dispatcher, () => Dispatcher.BeginInvoke(RefreshControl));
        capture.ExitPressed += ShowControls;
        capture.VideoClicked += () =>
        {
            if (!IsKeyboardFocusWithin) Focus();
            UpdateControlGeometry();
        };
        return capture;
    }

    /// <summary>Para de controlar (o host recebe o "soltar tudo"). O que o host liberou continua liberado.</summary>
    private void StopControl()
    {
        _controlGeometry.Stop();
        if (_capture is { Running: true } capture) capture.Stop();
        if (_padCapture is { Running: true } pad) pad.Stop();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    // ───────────────────────── Controles de quem assiste (1.2.0) ─────────────────────────

    private void OnRemoteChanged()
    {
        if (_demo || _shuttingDown) return;
        RefreshControl();
        _remoteOn = Session.RemoteAvailable;
        _remote = Session.RemoteState;
        _media = Session.Media;
        _apps = Session.AudioApps;
        // Outro app ou outra sessão no host: a busca em andamento era para o vídeo antigo.
        if (_media.SessionKey != _seekSessionKey)
        {
            _seekSessionKey = _media.SessionKey;
            _seek.Fail(MediaSeek.OutcomeStale, Environment.TickCount64);
        }
        // Hosts sem resposta (1.3.0 ou mais antigo): a posição que chega confirma a busca.
        if (!Session.HostConfirmsSeek) _seek.Observe(Session.MediaPosition, Environment.TickCount64);
        ShowRemote();
    }

    /// <summary>
    /// Mostra só o que o host deixa: a qualidade (com vídeo), voltar, pausar e pular a música ou o vídeo que está tocando e
    /// os apps do som. Hosts antigos e hosts que desligaram os controles não mostram nada disso.
    /// </summary>
    private void ShowRemote()
    {
        var on = _remoteOn;
        var state = _remote;
        var media = _media;
        var video = _mode != StreamMode.AudioOnly;

        QualityButton.Visibility = on && state.CanChangeQuality && video ? Visibility.Visible : Visibility.Collapsed;
        QualityText.Text = state.Resolution.Length > 0 && state.Fps > 0
            ? $"{state.Resolution} · {state.Fps} FPS{(state.Adaptive ? string.Empty : " fixa")}"
            : "Qualidade";
        AppsButton.Visibility = on && state.CanChooseApps ? Visibility.Visible : Visibility.Collapsed;
        if (QualityButton.Visibility != Visibility.Visible) RemoteQualityPopup.IsOpen = false;
        if (AppsButton.Visibility != Visibility.Visible) RemoteAppsPopup.IsOpen = false;

        var playing = on && media.Available;
        var controls = playing && state.CanControlMedia;
        var title = media.Title.Length > 0 ? media.Title : media.AppName;
        var playGlyph = media.Playing ? "\uE769" : "\uE768";
        var playTip = media.Playing ? "Pausar (vale para todo mundo)" : "Tocar (vale para todo mundo)";

        // Entre uma música e outra o app some dos controles por um instante: o que mostra a música espera uns segundos
        // antes de sair (com os botões desligados), para a barra e o cartão não ficarem sumindo e voltando a cada música.
        var now = DateTime.UtcNow;
        if (playing) _mediaSeenAt = now;
        var hold = !playing && on && now - _mediaSeenAt < MediaHold;
        if (hold && !_mediaGone.IsEnabled) _mediaGone.Start();
        else if (!hold) _mediaGone.Stop();

        if (controls)
        {
            BarMediaTitle.Text = title;
            BarMediaArtist.Text = media.Artist.Length > 0 ? media.Artist : media.AppName;
            BarMedia.ToolTip = media.Artist.Length > 0 ? $"{title} · {media.Artist} ({media.AppName})" : $"{title} ({media.AppName})";
            BarPlayPause.Content = playGlyph;
            BarPlayPause.ToolTip = playTip;
        }
        _barMediaShown = controls || (hold && state.CanControlMedia && _barMediaShown);
        BarMedia.Visibility = _barMediaShown ? Visibility.Visible : Visibility.Collapsed;
        // A linha do tempo fica na barra só com vídeo (na festa de música ela está no cartão "Tocando agora").
        BarTimeline.Visibility = _barMediaShown && video ? Visibility.Visible : Visibility.Collapsed;
        BarPrevious.IsEnabled = PartyPrevious.IsEnabled = controls && media.CanPrevious;
        BarNext.IsEnabled = PartyNext.IsEnabled = controls && media.CanNext;
        BarPlayPause.IsEnabled = PartyPlayPause.IsEnabled = controls && media.CanPlayPause;
        ShowAppVolume(controls ? media.Volume : null);

        var partyShown = !video && (playing || (hold && PartyMedia.Visibility == Visibility.Visible));
        PartyMedia.Visibility = partyShown ? Visibility.Visible : Visibility.Collapsed;
        PartyDetail.Visibility = partyShown ? Visibility.Collapsed : Visibility.Visible;
        if (playing)
        {
            PartyMediaApp.Text = $"{media.AppName} · {(media.Playing ? "tocando agora" : "pausado")}";
            PartyMediaTitle.Text = title;
            PartyMediaArtist.Text = media.Artist;
            PartyMediaArtist.Visibility = media.Artist.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PartyMediaButtons.Visibility = controls ? Visibility.Visible : Visibility.Collapsed;
            PartyPlayGlyph.Text = playGlyph;
            PartyPlayPause.ToolTip = playTip;
        }
        if (playing || !hold)
        {
            ShowCover(playing ? media.Cover : null);
            UpdateMediaPosition();
        }
        if (playing && media.Playing) _mediaClock.Start();
        else _mediaClock.Stop();
        FitControlBar();
        UpdateSystemMedia();
    }

    /// <summary>(1.7.6) Quadros pequenos não têm lugar para as estatísticas nem para as etiquetas: somem em vez de sair do quadro.</summary>
    private void UpdateSmallTile()
    {
        var statsSmall = ActualWidth > 0 && (ActualWidth < 300 || ActualHeight < 200);
        var tiny = ActualWidth > 0 && (ActualWidth < 190 || ActualHeight < 110);
        if (statsSmall == _statsTooSmall && tiny == _chromeTiny) return;
        _statsTooSmall = statsSmall;
        _chromeTiny = tiny;
        UpdateStatsVisibility();
        UpdateOverlayVisibility();
    }

    /// <summary>
    /// A barra tem tamanho fixo: tudo nela tem largura fixa, menos o nome da música, que fica com o espaço que sobra (até
    /// 260). Assim ela só muda de tamanho quando a janela muda ou quando aparece um botão novo, nunca porque a música
    /// trocou. Com o player estreito, o nome da música sai (os botões continuam).
    /// </summary>
    private void FitControlBar()
    {
        if (!IsInitialized) return;
        BarMediaInfo.Visibility = Visibility.Collapsed;
        BarContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var fixedWidth = BarContent.DesiredSize.Width + ControlBar.Padding.Left + ControlBar.Padding.Right + 2;
        var window = ActualWidth > 0 ? ActualWidth : Width;
        // (1.7.6) Num quadro estreito (a fileira ao lado do quadro em foco, a grade da chamada) a barra encolhe para caber dentro
        // dele; se nem encolhida couber, ela some (clicar no quadro o põe em foco, onde a barra aparece inteira).
        const double minScale = 0.6;
        var fits = window <= 0 || fixedWidth <= window - 24;
        var scale = fits ? 1 : Math.Clamp((window - 24) / fixedWidth, minScale, 1);
        ControlBar.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
        var tooSmall = window > 0 && (window - 24 < fixedWidth * minScale || (ActualHeight > 0 && ActualHeight < 150));
        if (tooSmall != _barTooSmall)
        {
            _barTooSmall = tooSmall;
            UpdateOverlayVisibility();
        }
        if (!fits) return;
        var room = Math.Floor(window - 48 - fixedWidth - BarMediaInfo.Margin.Left - BarMediaInfo.Margin.Right);
        if (_barMediaShown && room >= 110)
        {
            BarMediaInfo.Width = Math.Min(room, 260);
            BarMediaInfo.Visibility = Visibility.Visible;
        }
    }

    /// <summary>O trecho em que dá para buscar agora (vazio se o host não deixa ou o app não informa).</summary>
    private SeekRange SeekRangeNow => _remoteOn && _remote.CanControlMedia ? MediaSeek.Range(_media) : SeekRange.Empty;

    /// <summary>
    /// A posição anda sozinha entre uma atualização e outra do host (parada se estiver pausado). Mostra o trecho em que dá
    /// para buscar (ao vivo, só o que o app deixa), o estado da busca e, quando não dá, o porquê.
    /// </summary>
    private void UpdateMediaPosition()
    {
        var media = _media;
        var duration = media.DurationSeconds;
        var range = SeekRangeNow;
        var seekable = !range.IsEmpty;
        var pending = _seek.Phase == SeekPhase.Pending;
        var shown = duration > 0 || seekable;
        PartySeekRow.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        PartySeek.IsEnabled = BarSeek.IsEnabled = seekable;
        PartyBack.IsEnabled = PartyForward.IsEnabled = BarBack.IsEnabled = BarForward.IsEnabled = seekable && !pending;
        var durationText = media.Live ? "ao vivo" : MediaApps.FormatTime(TimeSpan.FromSeconds(duration));
        PartyDuration.Text = BarDuration.Text = durationText;

        // Sem como buscar, a barra dá lugar ao motivo (nunca uma barra que finge funcionar).
        var why = !_remoteOn || !media.Available ? null
            : !_remote.CanControlMedia ? "Só quem transmite mexe no vídeo agora."
            : MediaSeek.Explain(media);
        BarSeek.Visibility = why is null ? Visibility.Visible : Visibility.Hidden;
        BarSeekNote.Text = why ?? string.Empty;
        BarSeekNote.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
        BarSeekNote.ToolTip = why;

        var (status, note) = _seek.Phase switch
        {
            SeekPhase.Pending => ("Indo…", $"Indo para {MediaApps.FormatTime(TimeSpan.FromSeconds(_seek.Target))}…"),
            SeekPhase.Done => ("Pronto", MediaSeek.Describe(_seek.Outcome ?? MediaSeek.OutcomeDone)),
            SeekPhase.Failed => ("Não foi", MediaSeek.Describe(_seek.Outcome ?? MediaSeek.OutcomeUnavailable)),
            _ => (string.Empty, (string?)null),
        };
        if (note is null && why is null && seekable && media.Live) note = $"Ao vivo: dá para voltar até {MediaApps.FormatTime(TimeSpan.FromSeconds(range.Length))}.";
        else if (note is null && why is null && MediaSeek.IsPartial(media))
            note = $"Dá para buscar entre {MediaApps.FormatTime(TimeSpan.FromSeconds(range.Start))} e {MediaApps.FormatTime(TimeSpan.FromSeconds(range.End))}.";
        BarSeekStatus.Text = status;
        BarSeekStatus.ToolTip = note;
        BarSeekStatus.SetResourceReference(TextBlock.ForegroundProperty, _seek.Phase == SeekPhase.Failed ? "Warning" : "AccentText");
        var partyNote = note ?? why;
        PartySeekNote.Text = partyNote ?? string.Empty;
        PartySeekNote.Visibility = partyNote is null ? Visibility.Collapsed : Visibility.Visible;

        if (_seeking) return;
        var position = pending ? _seek.Target : _demo ? media.PositionSeconds : Session.MediaPosition;
        double min = 0, max = Math.Max(1, duration);
        if (seekable) (min, max) = (range.Start, range.End);
        foreach (var slider in new[] { PartySeek, BarSeek })
        {
            slider.Minimum = min;
            slider.Maximum = max;
            slider.Value = Math.Clamp(position, min, max);
        }
        PartyPosition.Text = BarPosition.Text = MediaApps.FormatTime(TimeSpan.FromSeconds(position));
    }

    private void ShowCover(string? cover)
    {
        if (cover == _coverShown) return;
        _coverShown = cover;
        var image = DecodeCover(cover);
        PartyCover.Background = image is null ? null : new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        PartyCover.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>A capa chega em JPEG pequeno (base64). Uma imagem grande demais ou quebrada fica sem capa.</summary>
    private static ImageSource? DecodeCover(string? base64)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > RemoteControl.MaxCoverBytes * 4 / 3 + 4) return null;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            // Confere o tamanho pelo cabeçalho antes de abrir: uma capa de verdade tem até umas centenas de pixels.
            var frame = BitmapDecoder.Create(new System.IO.MemoryStream(bytes), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if (frame.PixelWidth is <= 0 or > 1024 || frame.PixelHeight is <= 0 or > 1024) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new System.IO.MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception exception) when (exception is FormatException or NotSupportedException or InvalidOperationException or ArgumentException
                                              or System.IO.IOException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // (1.8.3) Volume do app que toca no PC de quem transmite. Arrastando, o pedido vai a cada 150 ms (não a cada pixel);
    // o valor que o host manda de volta só mexe no controle quando a pessoa não está com ele na mão.
    private bool _applyingAppVolume;
    private double? _pendingAppVolume;
    private DispatcherTimer? _appVolumeTimer;

    private void ShowAppVolume(double? volume)
    {
        BarAppVolumeBox.Visibility = volume is null || !_barMediaShown ? Visibility.Collapsed : Visibility.Visible;
        if (volume is not { } level || BarAppVolume.IsMouseCaptureWithin || _pendingAppVolume is not null) return;
        _applyingAppVolume = true;
        try { BarAppVolume.Value = level; }
        finally { _applyingAppVolume = false; }
    }

    private void AppVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_applyingAppVolume || _demo) return;
        _pendingAppVolume = e.NewValue;
        _appVolumeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _appVolumeTimer.Tick -= SendAppVolume;
        _appVolumeTimer.Tick += SendAppVolume;
        _appVolumeTimer.Stop();
        _appVolumeTimer.Start();
    }

    private async void SendAppVolume(object? sender, EventArgs e)
    {
        _appVolumeTimer?.Stop();
        if (_pendingAppVolume is not { } level) return;
        _pendingAppVolume = null;
        await SendMediaAsync(MediaCommandMessage.SetVolume, level);
    }

    private async void MediaPrevious_Click(object sender, RoutedEventArgs e) => await SendMediaAsync(MediaCommandMessage.Previous);
    private async void MediaNext_Click(object sender, RoutedEventArgs e) => await SendMediaAsync(MediaCommandMessage.Next);

    private async void MediaPlayPause_Click(object sender, RoutedEventArgs e)
    {
        // Troca o ícone na hora; o estado de verdade chega do host logo depois.
        var glyph = _media.Playing ? "\uE768" : "\uE769";
        BarPlayPause.Content = glyph;
        PartyPlayGlyph.Text = glyph;
        await SendMediaAsync(MediaCommandMessage.PlayPause);
    }

    private async Task SendMediaAsync(string command, double position = 0)
    {
        if (_demo) return;
        if (!await Session.SendMediaCommandAsync(command, position)) ShowRemote();
    }

    /// <summary>
    /// Pede ao host para ir a um ponto do vídeo de origem (todo mundo vê o vídeo no ponto novo). O mesmo ponto de uma busca
    /// ainda em andamento não vai de novo.
    /// </summary>
    private async Task SeekToAsync(double seconds)
    {
        if (_demo) return;
        var range = SeekRangeNow;
        if (range.IsEmpty) return;
        var target = range.Clamp(seconds);
        if (_seek.Begin(target, Environment.TickCount64) is not { } request) return;
        UpdateMediaPosition();
        if (!await Session.SendMediaCommandAsync(MediaCommandMessage.Seek, target, request))
        {
            _seek.Fail(MediaSeek.OutcomeUnavailable, Environment.TickCount64);
            ShowRemote();
        }
    }

    /// <summary>Avança ou volta alguns segundos. Com um host 1.4.0 ou mais novo, conta a partir da posição de lá.</summary>
    private async Task SkipAsync(double delta)
    {
        if (_demo) return;
        var range = SeekRangeNow;
        if (range.IsEmpty || _seek.Phase == SeekPhase.Pending) return;
        if (!Session.HostConfirmsSeek)
        {
            await SeekToAsync(Session.MediaPosition + delta);
            return;
        }
        var estimate = range.Clamp(Session.MediaPosition + delta);
        if (_seek.Begin(estimate, Environment.TickCount64) is not { } request) return;
        UpdateMediaPosition();
        if (!await Session.SendMediaCommandAsync(MediaCommandMessage.SkipBy, 0, request, delta))
        {
            _seek.Fail(MediaSeek.OutcomeUnavailable, Environment.TickCount64);
            ShowRemote();
        }
    }

    private async void SeekBack_Click(object sender, RoutedEventArgs e) => await SkipAsync(-MediaSeek.SkipSeconds);
    private async void SeekForward_Click(object sender, RoutedEventArgs e) => await SkipAsync(MediaSeek.SkipSeconds);

    private void Seek_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider { IsEnabled: true }) _seeking = true;
    }

    /// <summary>Arrastando, só a prévia muda aqui; o ponto vai para o host uma vez, ao soltar.</summary>
    private async void Seek_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking || sender is not Slider slider) return;
        _seeking = false;
        await SeekToAsync(slider.Value);
    }

    /// <summary>Pelo teclado (setas, Page Up e Page Down na barra), a busca vai quando a tecla é solta.</summary>
    private async void Seek_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (sender is not Slider { IsEnabled: true } slider || e.Key is not (Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Home or Key.End)) return;
        e.Handled = true;
        await SeekToAsync(slider.Value);
    }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider slider || !(_seeking || slider.IsKeyboardFocusWithin)) return;
        var text = MediaApps.FormatTime(TimeSpan.FromSeconds(e.NewValue));
        if (ReferenceEquals(slider, BarSeek)) BarPosition.Text = text;
        else PartyPosition.Text = text;
    }

    private void Quality_Click(object sender, RoutedEventArgs e)
    {
        FillQualityChoices();
        RemoteAppsPopup.IsOpen = false;
        RemoteQualityPopup.IsOpen = true;
    }

    /// <summary>As escolhas são as que o host ofereceu, com a de agora marcada.</summary>
    private void FillQualityChoices()
    {
        var state = _remote;
        var camera = state.CameraQualities.Length > 0;
        ScreenQualityPanel.Visibility = camera ? Visibility.Collapsed : Visibility.Visible;
        CameraQualityPanel.Visibility = camera ? Visibility.Visible : Visibility.Collapsed;
        FillChoices(ResolutionChoices, "remote-resolution", state.Resolutions.Select(r => ((object)r, r)), state.Resolution);
        FillChoices(FpsChoices, "remote-fps", state.FrameRates.Select(f => ((object)f, $"{f}")), state.Fps);
        FillChoices(CameraChoices, "remote-camera", state.CameraQualities.Select(q => ((object)q, $"{q.Resolution} · {q.Fps} FPS")),
            new RemoteQuality(state.Resolution, state.Fps));
        FixedQualityChoice.IsChecked = !state.Adaptive;
        QualityNote.Text = string.Empty;
    }

    private void FillChoices(Panel panel, string group, IEnumerable<(object Value, string Label)> choices, object current)
    {
        panel.Children.Clear();
        var style = (Style)FindResource("PlayerChip");
        foreach (var (value, label) in choices)
            panel.Children.Add(new RadioButton { Style = style, GroupName = group, Content = label, Tag = value, IsChecked = Equals(value, current) });
    }

    private static object? Chosen(Panel panel) => panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag;

    private async void ApplyQuality_Click(object sender, RoutedEventArgs e)
    {
        string? resolution;
        int fps;
        if (_remote.CameraQualities.Length > 0)
        {
            var quality = Chosen(CameraChoices) as RemoteQuality;
            (resolution, fps) = (quality?.Resolution, quality?.Fps ?? 0);
        }
        else
        {
            resolution = Chosen(ResolutionChoices) as string;
            fps = Chosen(FpsChoices) is int f ? f : 0;
        }
        if (resolution is null || fps <= 0)
        {
            QualityNote.Text = "Escolha a resolução e o FPS.";
            return;
        }
        var adaptive = FixedQualityChoice.IsChecked != true;
        if (_demo || await Session.RequestQualityAsync(resolution, fps, adaptive))
        {
            RemoteQualityPopup.IsOpen = false;
            QualityText.Text = "Trocando…";
        }
        else QualityNote.Text = "Não deu para pedir agora. A conexão caiu?";
    }

    private void Apps_Click(object sender, RoutedEventArgs e)
    {
        FillAppsChoices();
        RemoteQualityPopup.IsOpen = false;
        RemoteAppsPopup.IsOpen = true;
    }

    /// <summary>Os apps com som no PC de quem transmite, com os que já estão fora marcados.</summary>
    private void FillAppsChoices()
    {
        AppsChoices.Children.Clear();
        var caption = (Style)FindResource("Caption");
        foreach (var app in _apps.Apps)
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = app.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 });
            text.Children.Add(new TextBlock
            {
                Text = app.Excluded ? "Fora do som agora" : app.Playing ? "Tocando som agora" : "Com som aberto",
                Style = caption,
                FontWeight = FontWeights.Normal,
            });
            AppsChoices.Children.Add(new CheckBox { Content = text, IsChecked = app.Excluded, Tag = app.Exe, ToolTip = app.Exe, Margin = new Thickness(0, 5, 0, 5) });
        }
        AppsEmpty.Visibility = _apps.Apps.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AppsNote.Text = string.Empty;
    }

    private async void ApplyApps_Click(object sender, RoutedEventArgs e)
    {
        var excluded = AppsChoices.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (string)box.Tag).ToList();
        if (_demo || await Session.RequestAudioAppsAsync(excluded)) RemoteAppsPopup.IsOpen = false;
        else AppsNote.Text = "Não deu para pedir agora. A conexão caiu?";
    }

    private void RemotePopup_Closed(object? sender, EventArgs e) => ShowControls();

    // ───────────────────────── Fechar ─────────────────────────

    private void Close_Click(object sender, RoutedEventArgs e) => _ = ShutdownAsync();

    /// <summary>Fecha o player e espera a sessão, o áudio e o decoder pararem.</summary>
    public Task ShutdownAsync()
    {
        if (!_cleaned && !_shuttingDown) _ = CleanupAsync();
        return _closed.Task;
    }

    private async Task CleanupAsync()
    {
        StopControl();
        _capture = null;
        _shuttingDown = true;
        ShuttingDown?.Invoke();
        CompositionTarget.Rendering -= OnRendering;
        _hideControls.Stop();
        _cameraWatch.Stop();
        _mediaClock.Stop();
        _mediaGone.Stop();
        _systemMedia?.Dispose();
        _systemMedia = null;
        RemoteQualityPopup.IsOpen = RemoteAppsPopup.IsOpen = false;
        _controlsOverlay?.Close();
        _statsOverlay?.Close();
        _cameraOverlay?.Close();
        _badgesOverlay?.Close();
        _nameOverlay?.Close();
        _controlsOverlay = _statsOverlay = _cameraOverlay = _badgesOverlay = _nameOverlay = null;
        DetachFromWindow();
        Visibility = Visibility.Collapsed;
        AppServices.Settings.Save();
        try { await Session.DisposeAsync(); }
        catch (Exception exception) { Log.Warn($"Falha ao encerrar a sessão: {exception.Message}"); }
        Session.Presenter = null;
        _presenter?.Dispose();
        _presenter = null;
        _cleaned = true;
        _closed.TrySetResult();
        Closed?.Invoke();
    }

    // ───────────────────────── Capturas de tela (CI) ─────────────────────────

    /// <summary>Mostra o player com dados de exemplo (sem rede): a festa de música, a tela com a câmera junto ou o aviso de conexão.</summary>
    internal void ShowDemo(StreamMode mode, ConnectionState state, bool withCamera = false)
    {
        _demo = true;
        _mode = mode;
        if (withCamera && mode == StreamMode.Screen)
        {
            BarTitle.Text = "Ana Lu";
            CameraLabel.Text = "Câmera · Ana Lu";
            VideoImage.Source = DemoData.ScreenFrame();
            CameraBrush.ImageSource = DemoData.CameraFrame();
            _cameraExpected = _cameraDemo = true;
            ResizeCameraPip();
            ShowStatistics(DemoData.ViewerStats(StreamMode.Screen) with { CameraFps = 30, CameraWidth = 1280, CameraHeight = 720 });
        }
        if (mode == StreamMode.AudioOnly)
        {
            var meter = DemoData.LiveMeter(64);
            PartySpectrum.Source = () => meter;
            PartyHost.Text = BarTitle.Text = "Festa da Mari";
            ShowStatistics(DemoData.ViewerStats(StreamMode.AudioOnly));
        }
        if (state == ConnectionState.Connected)
        {
            StateOverlay.Visibility = Visibility.Collapsed;
            UpdateLayers();
            ShowRemoteDemo();
        }
        else
        {
            ShowState(state, state == ConnectionState.WaitingApproval
                ? "Quem está transmitindo precisa aceitar a sua entrada. Assim que aceitar, a imagem aparece aqui."
                : $"Conectando em {_host}…");
        }
    }

    /// <summary>Os controles de quem assiste com um host 1.2.0 de exemplo: a música tocando, a qualidade e os apps do som.</summary>
    private void ShowRemoteDemo()
    {
        _remoteOn = true;
        _remote = new RemoteStateMessage(true, true, true, ["720p", "1080p", "1440p", "4K"], [30, 60, 120, 144, 165], [], "1440p", 165, true);
        _media = new MediaStateMessage("Spotify", "Noite de Neon", "Os Pixels", true, 83, 214, true, true, true, true, DemoData.AlbumCover(), "demo");
        _apps = new AudioAppsMessage(
        [
            new RemoteAudioApp("spotify.exe", "Spotify", false, true),
            new RemoteAudioApp("chrome.exe", "Google Chrome", false, true),
            new RemoteAudioApp("discord.exe", "Discord", true, false),
        ]);
        ShowRemote();
        // (1.6.3) O botão do controle remoto, com o host já tendo liberado (aparece nas capturas do CI).
        ControlButton.Visibility = ControlLabel.Visibility = Visibility.Visible;
        ControlButton.SetResourceReference(ForegroundProperty, "AccentText");
        ControlLabel.Text = "Liberado: mouse, teclado. Clique no botão para controlar";
        FitControlBar();
    }

    internal void ShowQualityDemo()
    {
        FillQualityChoices();
        RemoteQualityPopup.IsOpen = true;
    }

    internal void ShowAppsDemo()
    {
        FillAppsChoices();
        RemoteAppsPopup.IsOpen = true;
    }
}
