using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ScreenFlow.Core;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Control;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Security;
using ScreenFlow.Core.Settings;
using ScreenFlow.Infrastructure.Capture;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Network;

namespace ScreenFlow.Infrastructure.Session;

public sealed record HostOptions(
    string DeviceName,
    IPAddress BindAddress,
    IPAddress BroadcastAddress,
    int MediaPort,
    int ControlPort,
    int DiscoveryPort,
    string? Pin,
    bool ApproveEachViewer,
    int MaxViewers,
    CaptureTarget Target,
    DisplayMonitor? Monitor,
    Resolution Resolution,
    int Fps,
    int BitrateKbps,
    VideoCodec? PreferredCodec,
    string? PreferredEncoder,
    IReadOnlyList<EncoderInfo> Encoders,
    bool AudioEnabled,
    int AudioBitrateKbps,
    bool Adaptive,
    int FecGroupSize,
    double UploadMbps,
    StreamMode Mode = StreamMode.Screen,
    int MusicBitrateKbps = 256,
    Func<AudioProfile, IAudioSource>? AudioSourceFactory = null,
    CameraOverlay? OverlayCamera = null,
    SystemAudioOptions? AudioSeparation = null,
    CaptureArea? Area = null,
    ServerPublish? Server = null,
    Func<IReadOnlyList<IPAddress>>? AnnounceTo = null,
    IReadOnlyList<IPAddress>? ExtraBindAddresses = null,
    string? ServerAccess = null,
    Func<Guid, byte[], string?>? MemberGate = null);

// (1.6.0) ExtraBindAddresses: os outros IPs deste PC em que a transmissão também atende (Radmin, Tailscale, rede local),
// para quem assiste conectar pela rede que tiver; com eles, a mídia sai por um socket em todas as redes.
// ServerAccess: a transmissão é só para quem está num servidor (StreamAccess.ServerAccess); entra na prova do PIN.
// MemberGate: confere quem assiste (id e chave de assinatura, já conferida): null se pode, senão o motivo da recusa.

/// <summary>
/// Transmitir também pelo servidor ScreenFlow (1.4.1): uma cópia só vai para o servidor e ele manda para quem assiste por
/// ele. O id é o da pessoa na sala (quem assiste pelo servidor acha a transmissão por ele). A senha do servidor vale no
/// lugar do PIN e da aprovação para quem entra pelo servidor.
/// </summary>
public sealed record ServerPublish(string Host, int Port, string? Password, Guid StreamId);

/// <summary>Como está a transmissão pelo servidor.</summary>
public enum ServerLinkState { Off, Connecting, Live, NeedsPassword, Refused }

/// <summary>Câmera junto com a tela: vai numa segunda faixa de vídeo e aparece num quadrinho por cima da tela.</summary>
public sealed record CameraOverlay(string DeviceId, string Name, int Width, int Height, int Fps);

public enum ViewerState { Authenticating, WaitingApproval, Streaming }

/// <param name="IsServer">É o servidor ScreenFlow (1.4.1): <paramref name="Audience"/> pessoas assistem por ele.</param>
public sealed record ViewerInfo(Guid Id, string Name, string Address, ViewerState State, double RoundTripMs, double LossRate, double ReceivedMbps, double LatencyMs,
    bool IsServer = false, int Audience = 0, IReadOnlyList<string>? AudienceNames = null, Guid? Member = null)
{
    // Member (1.6.0): quem é a pessoa no servidor, com a assinatura conferida (só nas transmissões só para membros).

    /// <summary>Quantas pessoas esta linha representa (o servidor conta quem assiste por ele).</summary>
    public int People => IsServer ? Audience : 1;
}

/// <param name="Camera">A câmera que vai junto com a tela ("1280×720 · 30 FPS · 2,1 Mbps"), o problema dela, ou vazio.</param>
public sealed record HostStatistics(int Viewers, double EncodeFps, double BitrateMbps, double UploadMbps, string Encoder, string Capture, StreamTarget Target, string Reason,
    StreamMode Mode = StreamMode.Screen, double AudioKbps = 0, string Camera = "");

public sealed record ApprovalRequest(Guid Id, string Name, string Address);

/// <summary>
/// Um pedido de quem assiste (1.2.0): <see cref="QualityRequestMessage"/>, <see cref="MediaCommandMessage"/> ou
/// <see cref="AudioAppsRequestMessage"/>. Pelo servidor (1.4.1), o nome é o de quem pediu, e não o do servidor.
/// </summary>
public sealed record RemoteRequest(Guid ViewerId, string ViewerName, ControlMessage Message);

/// <summary>
/// Sessão de transmissão: aceita viewers no canal TCP, captura e codifica a tela (ou a câmera) uma vez só e envia o
/// mesmo vídeo (criptografado por viewer) para todos via UDP. Suporta dezenas de viewers; o limite prático é o upload.
/// No modo festa de música não há vídeo: só o áudio do PC em qualidade de música, com redundância.
/// Com "câmera junto", a câmera vai numa segunda faixa de vídeo (pacotes próprios, encoder próprio) e quem assiste vê
/// num quadrinho por cima da tela.
/// </summary>
public sealed partial class HostSession : IAsyncDisposable
{
    // Trocado inteiro (é imutável) quando quem transmite muda a qualidade ao vivo.
    private volatile HostOptions _options;
    private volatile CaptureArea _captureArea = CaptureArea.Default;
    private readonly ConcurrentDictionary<Guid, RemoteViewer> _viewers = new();
    private readonly FailureThrottle _failures = new();
    private readonly CancellationTokenSource _cancellation = new();
    // ~1,5 s a 165 FPS e mais de 4 s a 60 FPS: cobre o prazo de remontagem do viewer com folga.
    private readonly RetransmitCache _retransmit = new(256);
    private readonly RetransmitCache _cameraRetransmit = new(96, MediaPacketType.CameraVideo);
    private readonly AutoResetEvent _wake = new(false);
    private readonly AutoResetEvent _cameraWake = new(false);
    private readonly RateMeter _cameraFrames = new();
    private readonly RateMeter _cameraBytes = new();
    private readonly RateMeter _encodedFrames = new();
    private readonly RateMeter _encodedBytes = new();
    private readonly RateMeter _audioBytes = new();
    private readonly AudioProfile _audioProfile;
    private TcpListener? _listener;
    private readonly List<TcpListener> _extraListeners = [];
    private readonly List<Task> _extraAcceptLoops = [];
    private Socket? _udp;
    private MediaSender? _sender;
    private Pacer? _pacer;
    private IDisposable? _performance;
    private DiscoveryAnnouncer? _announcer;
    private Thread? _pipeline;
    private Thread? _cameraPipeline;
    private Task? _acceptLoop;
    private Task? _udpDrain;
    private IAudioSource? _audio;
    private uint _audioSequence;
    private byte[] _previousAudio = [];
    private volatile bool _keyframeRequested;
    private volatile bool _cameraKeyframeRequested;
    private volatile string? _cameraProblem;
    private volatile string _cameraFormat = "";
    private int _cameraKbps;
    private StreamTarget _profile;
    private volatile StreamTarget _target;
    private VideoCodec _codec;
    private string _encoderName = "";
    private AdaptiveBitrateController? _adaptive;
    private readonly LinkAggregator _links = new();
    private string _reason = "perfil escolhido";
    private string _captureBackend = "";
    private long _lastKeyframeUs;
    private (int Width, int Height) _sourceSize;
    // Transmissão pelo servidor (1.4.1).
    private Task? _publishLoop;
    private Socket? _serverSocket;
    private MediaSender? _serverSender;
    private volatile ServerLinkState _serverState = ServerLinkState.Off;
    private volatile string _serverStatus = string.Empty;
    private volatile string? _serverName;

    public HostSession(HostOptions options)
    {
        _options = options;
        _captureArea = options.Area ?? CaptureArea.Default;
        var bitrate = options.BitrateKbps > 0 ? options.BitrateKbps : Quality.TargetBitrateKbps(options.Resolution, options.Fps, options.PreferredCodec ?? VideoCodec.Hevc);
        _profile = new StreamTarget(bitrate, options.Fps, options.Resolution);
        _target = _profile;
        _audioProfile = AudioProfile.ForMode(options.Mode, options.AudioBitrateKbps, options.MusicBitrateKbps);
        _sourceSize = (options.Target.Width, options.Target.Height);
        if (HasCameraOverlay)
        {
            var camera = options.OverlayCamera!;
            _cameraKbps = Quality.CameraOverlayBitrateKbps(camera.Width, camera.Height, camera.Fps, options.PreferredCodec ?? VideoCodec.Hevc);
        }
    }

    public StreamMode Mode => _options.Mode;
    public bool HasVideo => StreamModes.HasVideo(_options.Mode);
    public bool AudioEnabled => _options.AudioEnabled || _options.Mode == StreamMode.AudioOnly;

    /// <summary>A câmera vai junto com a tela (modo tela com "câmera junto" ligado).</summary>
    public bool HasCameraOverlay => _options.Mode == StreamMode.Screen && _options.OverlayCamera is not null;

    /// <summary>O que vai para quem assiste, em poucas palavras: "tela, câmera e áudio".</summary>
    public string Summary => StreamModes.Summary(_options.Mode, AudioEnabled, HasCameraOverlay);
    public AudioProfile AudioProfile => _audioProfile;

    /// <summary>Nível e espectro do áudio capturado (null sem áudio).</summary>
    public AudioMeter? AudioMeter => _audio?.Meter;
    public string? AudioDescription => _audio?.Description;

    /// <summary>O que vai no som: "todo o som do PC", "sem a voz da rede" ou "sem Spotify e a voz da rede". Null sem som.</summary>
    public string? AudioSeparation => (_audio as SystemAudioCapture)?.Separation;

    /// <summary>O som do PC está separado por app (a voz da rede fica fora). Null sem som do PC.</summary>
    public bool? AudioSeparated => (_audio as SystemAudioCapture)?.Separated;

    /// <summary>O app que vai sozinho na festa de música ("só o Spotify"). Null: vai o som do PC.</summary>
    public string? AudioOnlyApp => (_audio as SystemAudioCapture)?.OnlyApp;

    /// <summary>Troca os apps que ficam fora do som (vale na hora, durante a transmissão).</summary>
    public void ConfigureAudio(SystemAudioOptions options) => (_audio as SystemAudioCapture)?.Configure(options);

    public event Action<string>? StatusChanged;

    /// <summary>
    /// A captura da tela se perdeu de vez (janela fechada, monitor desligado): quem assiste já foi avisado e o pipeline parou.
    /// Quem transmite pode encerrar ou escolher outra fonte. Chamado fora da thread da interface.
    /// </summary>
    public event Action<string>? CaptureLost;
    public event Action? ViewersChanged;
    public event Action<HostStatistics>? StatisticsUpdated;
    public event Action<string, double>? BandwidthMeasured;

    /// <summary>
    /// Alguém que assiste pediu outra qualidade, um comando de mídia ou outros apps no som (1.2.0). O pedido já foi
    /// conferido contra o que foi oferecido em <see cref="PublishRemoteState"/>; quem transmite decide e aplica.
    /// Chamado fora da thread da interface.
    /// </summary>
    public event Action<RemoteRequest>? RemoteRequested;
    public Func<ApprovalRequest, CancellationToken, Task<bool>>? ApprovalHandler { get; set; }

    /// <summary>
    /// (1.7.2) A chave para quem transmite assistir a própria tela: só vale numa conexão do próprio PC e só fica na memória
    /// deste processo. Quem chega com ela não passa por PIN, aprovação nem limite, e não conta como alguém assistindo.
    /// Quem cria a sessão pode passar a mesma chave para as próximas (a troca de modo não derruba quem vê a própria tela).
    /// </summary>
    public string SelfViewToken { get; init; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public IReadOnlyList<ViewerInfo> Viewers => _viewers.Values.Where(v => !v.IsSelf).Select(v => v.Info).OrderBy(v => v.IsServer ? 0 : 1).ThenBy(v => v.Name).ToArray();
    public HostOptions Options => _options;

    /// <summary>Quantas pessoas estão assistindo: as diretas e as que assistem pelo servidor.</summary>
    public int WatchingCount => _viewers.Values.Where(v => v.State == ViewerState.Streaming && !v.IsSelf).Sum(v => v.IsServer ? v.Audience : 1);

    // ───────────────────────── Pelo servidor (1.4.1) ─────────────────────────

    /// <summary>Como está a transmissão pelo servidor (<see cref="ServerLinkState.Off"/> sem servidor).</summary>
    public ServerLinkState ServerState => _serverState;

    /// <summary>Uma frase sobre a transmissão pelo servidor ("No servidor X: 3 assistindo"), ou vazio sem servidor.</summary>
    public string ServerStatus => _serverStatus;

    /// <summary>O nome do servidor (depois que ele aceitou a transmissão).</summary>
    public string? ServerName => _serverName;

    /// <summary>A transmissão pelo servidor mudou de estado. Chamado fora da thread da interface.</summary>
    public event Action? ServerChanged;

    private void SetServerState(ServerLinkState state, string status)
    {
        if (_serverState == state && _serverStatus == status) return;
        _serverState = state;
        _serverStatus = status;
        Log.Info($"Servidor: {status}");
        ServerChanged?.Invoke();
    }

    /// <summary>
    /// Recebe a tela agora: está assistindo e, se for o servidor, tem alguém assistindo por ele (sem ninguém lá, a
    /// captura e o envio para o servidor param, como sem ninguém assistindo direto).
    /// </summary>
    private static bool IsWatching(RemoteViewer viewer) => viewer.State == ViewerState.Streaming && (!viewer.IsServer || viewer.Audience > 0);

    private MediaSender SenderFor(RemoteViewer viewer) => viewer.Sender ?? _sender!;

    /// <summary>O cursor, a região e as áreas tapadas da captura da tela (1.4.0).</summary>
    public CaptureArea CaptureArea => _captureArea;

    /// <summary>Troca o cursor, a região ou as áreas tapadas ao vivo: a captura é refeita no próximo frame.</summary>
    public void SetCaptureArea(CaptureArea area)
    {
        _captureArea = area;
        _wake.Set();
    }

    /// <summary>Alguém assistindo tem os controles de quem assiste (1.2.0 ou mais nova).</summary>
    public bool HasRemoteViewers => _viewers.Values.Any(v => v.State == ViewerState.Streaming && v.Remote);

    // ───────────────────────── Controle remoto do PC (1.6.0) ─────────────────────────

    /// <summary>
    /// O controle remoto de quem transmite (null: o app não liga o recurso). Só ele executa entrada no PC. (Segurança) Nada é
    /// liberado ao ligar: nem o controle de jogo (que de 1.7.5 a 1.7.8 valia sem pedir).
    /// </summary>
    public RemoteControlHost? RemoteInput
    {
        get => _remoteInput;
        set => _remoteInput = value;
    }

    private volatile RemoteControlHost? _remoteInput;

    /// <summary>
    /// Uma pessoa pediu para controlar o PC (o que ela quer, quem é e de onde). É só um pedido: nada é liberado até o host
    /// aceitar. Chamado fora da thread da interface.
    /// </summary>
    public event Action<RemoteControlRequest>? ControlRequested;

    /// <summary>
    /// O host libera (ou muda) o controle de uma pessoa: vale exatamente <paramref name="scope"/>. Só vale para quem está
    /// assistindo de verdade, direto (não pelo servidor, onde a chave da sessão é outra) e com um app que entende o recurso.
    /// <paramref name="expiresAtMs"/>: prazo da liberação no relógio <see cref="Environment.TickCount64"/> (null: sem prazo).
    /// </summary>
    public GrantOutcome? GrantControl(Guid viewerId, RemoteControlScope scope, long? expiresAtMs = null)
    {
        // (1.7.6) Quem vê a própria tela não controla: o ponteiro dele andaria dentro do vídeo da própria tela, que mostra o ponteiro...
        if (RemoteInput is not { } control || !_viewers.TryGetValue(viewerId, out var viewer)
            || viewer.State != ViewerState.Streaming || viewer.IsServer || viewer.IsSelf || !viewer.RemoteInput) return null;
        var outcome = control.Grant(viewerId, viewer.Name, scope, viewer.Member, expiresAtMs);
        if (outcome != GrantOutcome.NotAllowed)
            SendQuietly(viewer, new ControlGrantMessage((int)control.ScopeOf(viewerId), outcome == GrantOutcome.GrantedWithoutGamepad ? ControlGrantMessage.NoteNoGamepadDriver : null));
        return outcome;
    }

    /// <summary>(1.7.7) Liga ou desliga só o controle de jogo de uma pessoa (mouse e teclado ficam como estão). Mesmas regras do <see cref="GrantControl"/>.</summary>
    public GrantOutcome? SetGamepadControl(Guid viewerId, bool enabled)
    {
        if (RemoteInput is not { } control || !_viewers.TryGetValue(viewerId, out var viewer)
            || viewer.State != ViewerState.Streaming || viewer.IsServer || viewer.IsSelf || !viewer.RemoteInput) return null;
        var outcome = control.SetGamepad(viewerId, viewer.Name, enabled, viewer.Member);
        if (outcome != GrantOutcome.NotAllowed)
            SendQuietly(viewer, new ControlGrantMessage((int)control.ScopeOf(viewerId), outcome == GrantOutcome.GrantedWithoutGamepad ? ControlGrantMessage.NoteNoGamepadDriver : null));
        return outcome;
    }

    /// <summary>
    /// Corta o mouse e o teclado de uma pessoa. Com <paramref name="includeGamepad"/> (botão "Cortar" de quem transmite), o
    /// controle de jogo também sai, até o host liberar de novo.
    /// </summary>
    public void RevokeControl(Guid viewerId, bool includeGamepad = false)
    {
        RemoteInput?.Revoke(viewerId, includeGamepad);
        // Mouse e teclado cortados; o controle de jogo que o host liberou continua (a não ser que o host o tenha cortado também).
        if (_viewers.TryGetValue(viewerId, out var viewer) && viewer.RemoteInput) SendQuietly(viewer, new ControlGrantMessage((int)(RemoteInput?.ScopeOf(viewerId) ?? RemoteControlScope.None)));
    }

    /// <summary>(Segurança) Quem transmite recusou o pedido desta pessoa: ela fica sabendo (o que já estava liberado não muda).</summary>
    public void DenyControl(Guid viewerId)
    {
        if (_viewers.TryGetValue(viewerId, out var viewer) && viewer.RemoteInput && !viewer.IsServer && !viewer.IsSelf)
            SendQuietly(viewer, new ControlGrantMessage((int)(RemoteInput?.ScopeOf(viewerId) ?? RemoteControlScope.None), ControlGrantMessage.NoteDenied));
    }

    /// <summary>Corta o controle de todo mundo (tecla de pânico), até o controle de jogo.</summary>
    public void RevokeAllControl()
    {
        RemoteInput?.RevokeAll();
        foreach (var viewer in _viewers.Values)
            if (viewer.RemoteInput) SendQuietly(viewer, new ControlGrantMessage((int)(RemoteInput?.ScopeOf(viewer.Id) ?? RemoteControlScope.None)));
    }

    private void HandleControlInput(RemoteViewer viewer, ControlInputMessage message)
    {
        // Sem liberação, o pacote nem é aberto. A chave da sessão garante que veio de quem passou pela senha.
        if (RemoteInput is not { } control || control.ScopeOf(viewer.Id) == RemoteControlScope.None) return;
        if (!viewer.TryOpenInput(message, out var events)) { Log.Debug($"Entrada de {viewer.Name} recusada (selo ou ordem)."); return; }
        control.Apply(viewer.Id, events, Environment.TickCount64, viewer.Member);
        // (Segurança) A pessoa perdeu a permissão do cargo no meio do controle: o host cortou, e ela fica sabendo.
        if (control.ScopeOf(viewer.Id) == RemoteControlScope.None) SendQuietly(viewer, new ControlGrantMessage(0));
    }

    /// <summary>
    /// (1.6.0, segurança) Onde o mouse do controle remoto pode andar agora: a área transmitida (monitor, janela e
    /// recorte). Null fora da transmissão de tela ou com a janela minimizada (o mouse não anda).
    /// </summary>
    public RemoteInputArea? InputArea
    {
        get
        {
            if (_options.Mode != StreamMode.Screen) return null;
            try { return ScreenAreas.For(_options.Target, _options.Monitor, _captureArea); }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return null; }
        }
    }

    // ───────────────────────── Controles de quem assiste (1.2.0) ─────────────────────────

    private volatile RemoteStateMessage _remoteState = RemoteStateMessage.Disabled;
    private volatile MediaStateMessage _mediaState = MediaStateMessage.None;
    private long _mediaStateAt;
    private volatile AudioAppsMessage _audioApps = new([]);

    /// <summary>O que quem assiste pode fazer e as qualidades que pode pedir. Vai na hora para quem está assistindo.</summary>
    public void PublishRemoteState(RemoteStateMessage state)
    {
        _remoteState = state;
        SendToRemoteViewers(state);
    }

    /// <summary>O que está tocando agora (ou <see cref="MediaStateMessage.None"/>).</summary>
    public void PublishMedia(MediaStateMessage media)
    {
        var trimmed = RemoteControl.Trim(media);
        Interlocked.Exchange(ref _mediaStateAt, Environment.TickCount64);
        _mediaState = trimmed;
        SendToRemoteViewers(trimmed);
    }

    /// <summary>Os apps com som e quais ficam fora da transmissão.</summary>
    public void PublishAudioApps(AudioAppsMessage apps)
    {
        _audioApps = apps.Apps.Length <= RemoteControl.MaxApps ? apps : new AudioAppsMessage(apps.Apps[..RemoteControl.MaxApps]);
        SendToRemoteViewers(_audioApps);
    }

    public AudioAppsMessage PublishedAudioApps => _audioApps;

    private void SendToRemoteViewers(ControlMessage message)
    {
        foreach (var viewer in _viewers.Values)
            if (viewer.State == ViewerState.Streaming && viewer.Remote) SendQuietly(viewer, message);
    }

    /// <summary>Quem acabou de entrar recebe o estado atual dos controles.</summary>
    private void SendRemoteSnapshot(RemoteViewer viewer)
    {
        if (!viewer.Remote) return;
        SendQuietly(viewer, _remoteState);
        // A posição andou desde que a música foi publicada: quem entra recebe a de agora.
        var media = _mediaState;
        var elapsed = (Environment.TickCount64 - Interlocked.Read(ref _mediaStateAt)) / 1000.0;
        SendQuietly(viewer, media.Playing ? media with { PositionSeconds = RemoteControl.PositionAt(media, elapsed) } : media);
        SendQuietly(viewer, _audioApps);
    }

    private void SendQuietly(RemoteViewer viewer, ControlMessage message)
        => _ = viewer.SendAsync(message, _cancellation.Token).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>Confere um pedido de quem assiste contra o que foi oferecido e passa adiante.</summary>
    private void HandleRemoteRequest(RemoteViewer viewer, ControlMessage message)
    {
        if (!viewer.Remote) return;
        // O servidor já limita os pedidos de cada pessoa que assiste por ele (e junta os de todo mundo).
        if (!viewer.IsServer && !viewer.Limiter.TryTake(Environment.TickCount64))
        {
            Log.Debug($"Pedido de {viewer.Name} ignorado: pedidos demais seguidos.");
            return;
        }
        if (message is MediaCommandMessage repeated && !viewer.Requests.IsNew(repeated.RequestId))
        {
            Log.Debug($"Pedido repetido de {viewer.Name} ignorado ({repeated.Command} #{repeated.RequestId}).");
            return;
        }
        var state = _remoteState;
        var ok = message switch
        {
            QualityRequestMessage quality => HasVideo && RemoteControl.Accepts(state, quality),
            MediaCommandMessage command => RemoteControl.Accepts(state, _mediaState, command),
            AudioAppsRequestMessage apps => RemoteControl.Accepts(state, apps),
            _ => false,
        };
        if (!ok)
        {
            Log.Info($"Pedido de {viewer.Name} recusado: {message.GetType().Name}.");
            if (message is MediaCommandMessage refused)
            {
                var outcome = MediaSeek.SameSession(_mediaState, refused) ? MediaSeek.OutcomeUnavailable : MediaSeek.OutcomeStale;
                SendMediaResult(viewer.Id, new MediaCommandResultMessage(refused.RequestId, refused.Command, outcome));
            }
            return;
        }
        var from = message switch
        {
            QualityRequestMessage quality => quality.From,
            MediaCommandMessage command => command.From,
            AudioAppsRequestMessage apps => apps.From,
            _ => null,
        };
        var who = viewer.IsServer && Core.Room.RoomPacket.CleanName(from) is { Length: > 0 } person ? person : viewer.Name;
        RemoteRequested?.Invoke(new RemoteRequest(viewer.Id, who, message));
    }

    /// <summary>Conta a quem pediu como o comando de mídia terminou (só para quem entende, 1.4.0).</summary>
    public void SendMediaResult(Guid viewerId, MediaCommandResultMessage result)
    {
        if (result.RequestId == 0) return;
        if (_viewers.TryGetValue(viewerId, out var viewer) && viewer.State == ViewerState.Streaming && viewer.SupportsMediaSeek) SendQuietly(viewer, result);
    }

    public void Start()
    {
        var extras = (_options.ExtraBindAddresses ?? []).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(_options.BindAddress)
            && !a.Equals(IPAddress.Any)).Distinct().ToList();
        // (1.6.0) Atendendo em mais de uma rede, a mídia sai por um socket em todas: o Windows escolhe a rede de cada viewer.
        _udp = MediaSender.CreateUdp(extras.Count > 0 ? IPAddress.Any : _options.BindAddress, _options.MediaPort);
        _sender = new MediaSender(_udp);
        _performance = SessionPerformance.Request();
        _pacer = new Pacer(_sender, PacingRate());
        _listener = new TcpListener(_options.BindAddress, _options.ControlPort);
        _listener.Start(32);
        foreach (var extra in extras)
        {
            try
            {
                var listener = new TcpListener(extra, _options.ControlPort);
                listener.Start(32);
                _extraListeners.Add(listener);
                _extraAcceptLoops.Add(Task.Run(() => AcceptLoopAsync(listener)));
            }
            catch (SocketException exception) { Log.Warn($"Não deu para atender também em {extra}: {exception.Message}"); }
        }
        // (1.6.0) Só para membros: nada de anúncio aberto na rede. Quem está no servidor vê a transmissão pela presença
        // cifrada do servidor (com todos os IPs), e quem não está nem fica sabendo que ela existe.
        if (_options.ServerAccess is null)
        {
            _announcer = new DiscoveryAnnouncer(_options.BindAddress, _options.BroadcastAddress, _options.DiscoveryPort, () =>
                new DiscoveryAnnouncement(AppInfo.Name, AppInfo.ProtocolVersion, _options.DeviceName, _options.BindAddress.ToString(), _options.ControlPort, AppInfo.DisplayVersion,
                    !string.IsNullOrEmpty(_options.Pin), WatchingCount, _options.Mode, HasCameraOverlay,
                    Addresses: _extraListeners.Count == 0 ? null : _extraListeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Address.ToString()).ToArray()),
                _options.AnnounceTo);
            _announcer.Start();
        }
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_listener));
        _udpDrain = Task.Run(DrainUdpAsync);
        if (HasVideo)
        {
            _pipeline = new Thread(PipelineLoop) { IsBackground = true, Name = "ScreenFlow pipeline", Priority = ThreadPriority.AboveNormal };
            _pipeline.Start();
        }
        if (HasCameraOverlay)
        {
            _cameraPipeline = new Thread(CameraLoop) { IsBackground = true, Name = "ScreenFlow câmera junto", Priority = ThreadPriority.AboveNormal };
            _cameraPipeline.Start();
        }
        StartAudio();
        _ = Task.Run(StatsLoopAsync);
        if (_options.Server is not null) _publishLoop = Task.Run(PublishLoopAsync);
        Log.Info($"Host iniciado em {_options.BindAddress} (controle TCP {_options.ControlPort}, mídia UDP {_options.MediaPort}), modo {_options.Mode}, "
                 + (HasVideo ? $"perfil {_profile}" : $"áudio {_audioProfile.BitrateKbps} kbps")
                 + (HasCameraOverlay ? $", câmera junto ({_options.OverlayCamera!.Name})" : string.Empty));
        StatusChanged?.Invoke($"Transmitindo em {_options.BindAddress}. Aguardando viewers.");
    }

    // ───────────────────────── Canal de controle ─────────────────────────

    /// <summary>(1.6.0) Todos os IPs em que a transmissão atende (o principal primeiro).</summary>
    public IReadOnlyList<IPAddress> ListeningAddresses => [_options.BindAddress, .. _extraListeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Address)];

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        var token = _cancellation.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException exception) { Log.Warn($"accept: {exception.Message}"); continue; }
            // (Segurança) Handshakes demais ao mesmo tempo (no total ou do mesmo IP): a conexão fecha na hora, sem tarefa nem leitura.
            if (TryEnterHandshake(client) is not { } lease) continue;
            _ = Task.Run(() => HandleViewerAsync(client, lease, token));
        }
    }

    private async Task HandleViewerAsync(TcpClient client, ConnectionGate.Lease lease, CancellationToken token)
    {
        client.NoDelay = true;
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        var ip = remote.Address.ToString();
        // (Segurança) Um prazo só para o handshake inteiro (leituras e escritas), contado desde a conexão.
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(HandshakeTimeout);
        try
        {
            if (IsThrottled(ip))
            {
                await ControlFraming.WriteAsync(client.GetStream(), new RejectedMessage(RejectedMessage.Throttled, "Muitas tentativas erradas. Aguarde um minuto."), handshake.Token);
                return;
            }

            var stream = client.GetStream();
            if (await ControlFraming.ReadAsync(stream, ControlFraming.HandshakeMaximumMessageBytes, handshake.Token) is not HelloMessage hello)
                return;
            await ServeViewerAsync(client, stream, remote, hello, null, null, token, handshake.Token, lease);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidDataException or System.Text.Json.JsonException)
        {
            Log.Info($"Conexão com {ip} encerrada: {exception.Message}");
        }
        catch (Exception exception)
        {
            Log.Error($"Erro com viewer {ip}", exception);
        }
        finally
        {
            lease.Dispose();
            client.Dispose();
        }
    }

    /// <summary>
    /// (1.7.2) A conexão vem deste PC (o endereço de origem é o mesmo de chegada, ou o loopback) e traz a chave de
    /// <see cref="SelfViewToken"/>, comparada em tempo constante.
    /// </summary>
    private bool IsSelfView(TcpClient client, IPEndPoint remote, HelloMessage hello)
    {
        var local = (client.Client.LocalEndPoint as IPEndPoint)?.Address;
        var samePc = IPAddress.IsLoopback(remote.Address) || (local is not null && local.Equals(remote.Address));
        if (!samePc || hello.Features is null) return false;
        var expected = System.Text.Encoding.ASCII.GetBytes(StreamModes.SelfViewPrefix + SelfViewToken);
        foreach (var feature in hello.Features)
            if (feature is not null && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(feature), expected)) return true;
        return false;
    }

    /// <summary>
    /// O handshake e a conversa com quem assiste. <paramref name="serverName"/> diferente de null: é o servidor ScreenFlow
    /// (1.4.1), que já provou a senha dele e assiste por todo mundo que está nele, então não tem PIN, aprovação nem limite
    /// de pessoas (o servidor cuida disso). A mídia para ele sai por <paramref name="serverSender"/>.
    /// (Segurança) <paramref name="handshake"/> é o prazo do handshake (leituras e escritas até a prova do PIN);
    /// <paramref name="lease"/>, a vaga no limite de handshakes, devolvida assim que a prova confere.
    /// </summary>
    private async Task ServeViewerAsync(TcpClient client, NetworkStream stream, IPEndPoint remote, HelloMessage hello, string? serverName, MediaSender? serverSender,
        CancellationToken token, CancellationToken handshake, IDisposable? lease = null)
    {
        var ip = remote.Address.ToString();
        var isServer = serverName is not null;
        RemoteViewer? viewer = null;
        try
        {
            if (hello.Protocol != AppInfo.ProtocolVersion)
            {
                await ControlFraming.WriteAsync(stream, new RejectedMessage(RejectedMessage.VersionMismatch, $"Versões diferentes do ScreenFlow (host {AppInfo.DisplayVersion}, viewer {hello.AppVersion}). Atualize os dois."), handshake);
                return;
            }
            if (_options.Mode == StreamMode.AudioOnly && !hello.Supports(StreamModes.FeatureAudioOnly))
            {
                await ControlFraming.WriteAsync(stream, new RejectedMessage(RejectedMessage.VersionMismatch,
                    $"{_options.DeviceName} está numa festa de música (só áudio). Atualize o ScreenFlow para a versão {AppInfo.DisplayVersion} para ouvir."), handshake);
                return;
            }
            // (1.7.2) Quem transmite assistindo a própria tela: do mesmo PC e com a chave deste processo.
            var isSelf = !isServer && IsSelfView(client, remote, hello);
            if (!isServer && !isSelf && _viewers.Values.Count(v => !v.IsServer && !v.IsSelf) >= _options.MaxViewers)
            {
                await ControlFraming.WriteAsync(stream, new RejectedMessage(RejectedMessage.Busy, $"O host já tem {_options.MaxViewers} pessoas assistindo."), handshake);
                return;
            }
            // (Segurança) Quem espera a aprovação ocupa uma vaga de MaxViewers por até 2 min: poucas por IP.
            if (!isServer && !isSelf && _options.ApproveEachViewer && TooManyWaitingFrom(ip))
            {
                await ControlFraming.WriteAsync(stream, new RejectedMessage(RejectedMessage.Busy, "Já tem pedidos de entrada deste endereço esperando o host. Aguarde a resposta."), handshake);
                return;
            }

            using var exchange = new KeyExchange();
            var nonce = SessionCrypto.CreateNonce();
            // O servidor já provou a senha dele quando a transmissão foi aceita: com ele não tem PIN.
            // (1.6.0) Só para membros: a chave do servidor entra na prova (junto com o PIN, se tiver) e quem assiste assina.
            var membersOnly = !isServer && !isSelf && _options.ServerAccess is not null;
            var pinRequired = !isServer && !isSelf && (!string.IsNullOrEmpty(_options.Pin) || membersOnly);
            // (Segurança) Para quem pediu ("host-auth-v1"), o Challenge vai assinado: quem assiste confere antes de mandar o PIN.
            var (hostKey, hostSignature) = isServer ? (null, null) : SignChallenge(hello, exchange.PublicKey, nonce, pinRequired, membersOnly);
            await ControlFraming.WriteAsync(stream, new ChallengeMessage(_options.DeviceName, exchange.PublicKey, nonce, pinRequired, membersOnly, hostKey, hostSignature), handshake);
            // (Revisão 1.8.0) Depois do Challenge quem assiste pode estar diante de uma pessoa: digitando o PIN ou lendo o aviso de
            // chave trocada. O resto do handshake ganha um prazo próprio, maior (contado a partir daqui), em vez de cair aos 20 s.
            using var authWindow = CancellationTokenSource.CreateLinkedTokenSource(token);
            authWindow.CancelAfter(AuthTimeout);
            handshake = authWindow.Token;
            if (await ControlFraming.ReadAsync(stream, ControlFraming.HandshakeMaximumMessageBytes, handshake) is not AuthMessage auth) return;

            var secret = exchange.DeriveSharedSecret(hello.PublicKey);
            var transcript = SessionCrypto.Transcript(hello.PublicKey, exchange.PublicKey, nonce);
            var expected = membersOnly ? Core.Room.StreamAccess.ProofSecret(_options.Pin, _options.ServerAccess) : pinRequired ? _options.Pin : null;
            if (!SessionCrypto.VerifyProof(secret, expected, transcript, auth.Proof))
            {
                RegisterFailure(ip);
                // Sem PIN, só a chave do servidor: quem errou não está no servidor (não adianta pedir PIN).
                var onlyServer = membersOnly && string.IsNullOrEmpty(_options.Pin);
                Log.Warn(onlyServer ? $"{ip} tentou assistir sem estar no servidor" : $"PIN incorreto de {ip}");
                await ControlFraming.WriteAsync(stream, onlyServer
                    ? new RejectedMessage(RejectedMessage.Denied, "Esta transmissão é só para quem está no servidor de quem transmite.")
                    : new RejectedMessage(RejectedMessage.WrongPin, "PIN incorreto."), handshake);
                return;
            }
            Guid? verifiedMember = null;
            byte[]? verifiedMemberKey = null;
            if (membersOnly)
            {
                // Quem é a pessoa: a assinatura precisa bater com a transcrição desta conexão, e os cargos dizem se ela pode.
                string? refusal;
                if (!Core.Room.StreamAccess.VerifyMemberProof(auth.Member, auth.MemberKey, auth.MemberSignature, transcript, out var member, out var memberKey))
                    refusal = "Atualize o ScreenFlow para a versão 1.6.0 ou mais nova para assistir neste servidor.";
                else
                {
                    refusal = _options.MemberGate?.Invoke(member, memberKey);
                    if (refusal is null) (verifiedMember, verifiedMemberKey) = (member, memberKey);
                }
                if (refusal is not null)
                {
                    Log.Warn($"Viewer {ip} recusado na transmissão só para membros: {refusal}");
                    await ControlFraming.WriteAsync(stream, new RejectedMessage(RejectedMessage.Denied, refusal), handshake);
                    return;
                }
            }
            _failures.Reset(ip);
            // A prova conferiu: a vaga do limite de handshakes fica livre (daqui em diante vale o limite de quem assiste).
            lease?.Dispose();

            var key = SessionCrypto.DeriveMediaKey(secret, transcript);
            CryptographicOperations.ZeroMemory(secret);
            var salt = RandomNumberGenerator.GetBytes(4);
            // (Segurança, 1.7.5) O nome aparece por cima da tela de quem transmite (na seta do controle remoto) e vai na transmissão:
            // sem caracteres de controle nem marcas invisíveis (as de direção viram o texto ao contrário), e sem cortar um emoji no meio.
            var name = isServer ? $"Servidor {serverName}"
                : Core.Room.RoomPacket.CleanName(hello.ViewerName) is { Length: > 0 } cleanName ? cleanName : ip;
            viewer = new RemoteViewer(Guid.NewGuid(), name, client, stream, new IPEndPoint(remote.Address, hello.UdpPort), key, salt, hello, ip)
            {
                Member = verifiedMember,
                MemberKey = verifiedMemberKey,
                IsServer = isServer,
                IsSelf = isSelf,
                Sender = serverSender,
            };
            CryptographicOperations.ZeroMemory(key);
            _viewers[viewer.Id] = viewer;
            ViewersChanged?.Invoke();

            if (_options.ApproveEachViewer && !isServer && !isSelf)
            {
                viewer.State = ViewerState.WaitingApproval;
                ViewersChanged?.Invoke();
                await viewer.SendAsync(new PendingApprovalMessage("Aguardando o host aprovar a sua entrada."), token);
                var approved = false;
                if (ApprovalHandler is not null)
                {
                    using var approvalTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    approvalTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                    try { approved = await ApprovalHandler(new ApprovalRequest(viewer.Id, name, ip), approvalTimeout.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { approved = false; }
                }
                if (!approved)
                {
                    await viewer.SendAsync(new RejectedMessage(RejectedMessage.Denied, "O host recusou a conexão."), token);
                    return;
                }
            }

            // Codec comum a todos que estão assistindo (inclui este).
            if (!Renegotiate(viewer))
            {
                await viewer.SendAsync(new RejectedMessage(RejectedMessage.NoCodec, "Este PC não decodifica nenhum codec que o host consegue gerar."), token);
                return;
            }

            // A mídia para o servidor sai pelo socket próprio dele (a porta que vai no Welcome é a desse socket).
            var mediaPort = serverSender is not null && _serverSocket?.LocalEndPoint is IPEndPoint serverLocal ? serverLocal.Port : _options.MediaPort;
            await viewer.SendAsync(new WelcomeMessage(_options.DeviceName, Convert.ToBase64String(salt), mediaPort, CurrentConfig("conexão"), [.. StreamModes.HostFeatures]), token);
            viewer.State = ViewerState.Streaming;
            SendRemoteSnapshot(viewer);
            _keyframeRequested = true;
            _cameraKeyframeRequested = true;
            _wake.Set();
            _cameraWake.Set();
            ViewersChanged?.Invoke();
            if (isServer) Log.Info($"Transmitindo pelo servidor {serverName} ({ip}).");
            else if (isSelf) Log.Info("Quem transmite está vendo a própria tela.");
            else
            {
                Log.Info($"Viewer {name} ({ip}) conectado. Total: {_viewers.Count}");
                StatusChanged?.Invoke(_options.Mode == StreamMode.AudioOnly ? $"{name} entrou na festa." : $"{name} começou a assistir.");
            }
            UpdateAudioPause();

            await ControlLoopAsync(viewer, token);
        }
        finally
        {
            if (viewer is not null && _viewers.TryRemove(viewer.Id, out _))
            {
                RemoteInput?.Forget(viewer.Id);
                _links.Remove(viewer.Id);
                viewer.Dispose();
                ViewersChanged?.Invoke();
                if (viewer.State == ViewerState.Streaming && !isServer) StatusChanged?.Invoke($"{viewer.Name} saiu.");
                Renegotiate(null);
                UpdateAudioPause();
            }
        }
    }

    private async Task ControlLoopAsync(RemoteViewer viewer, CancellationToken token)
    {
        while (!token.IsCancellationRequested && !viewer.Kicked.IsCancellationRequested)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, viewer.Kicked.Token);
            var message = await ControlFraming.ReadAsync(viewer.Stream, linked.Token);
            switch (message)
            {
                case PingMessage ping:
                    await viewer.SendAsync(new PongMessage(ping.ViewerTimeUs, MediaClock.NowUs), token);
                    break;
                case StatsMessage stats:
                    viewer.LastStats = stats;
                    // Quem vê a própria tela não passa pela rede: não conta no pior caso do controle adaptativo.
                    if (!viewer.IsSelf) _links.Report(viewer.Id, stats, MediaClock.Now);
                    break;
                case NackMessage nack:
                    // Sem índices: o viewer não recebeu nada do frame e pede ele inteiro (1.1.1).
                    var cache = nack.Track == VideoTrack.Camera ? _cameraRetransmit : _retransmit;
                    var resend = cache.Lookup(nack.FrameId, (nack.Missing ?? []).Take(512));
                    if (resend.Count > 512) resend = resend[..512];
                    if (resend.Count > 0) ThrottleRetransmission(viewer, resend);
                    break;
                case KeyframeRequestMessage request:
                    if (request.Track == VideoTrack.Camera) _cameraKeyframeRequested = true;
                    else _keyframeRequested = true;
                    break;
                case BandwidthTestResultMessage result:
                    Log.Info($"Teste de banda até {viewer.Name}: {result.ReceivedMbps:0.0} Mbps, perda {result.LossRate:P1}");
                    BandwidthMeasured?.Invoke(viewer.Name, result.ReceivedMbps);
                    break;
                case QualityRequestMessage or MediaCommandMessage or AudioAppsRequestMessage:
                    HandleRemoteRequest(viewer, message);
                    break;
                case ControlInputMessage input when viewer.RemoteInput && !viewer.IsServer && !viewer.IsSelf:
                    HandleControlInput(viewer, input);
                    break;
                case ControlRequestMessage ask when viewer.RemoteInput && !viewer.IsServer && !viewer.IsSelf && viewer.State == ViewerState.Streaming:
                    if (RemoteInput is not { } remote || !viewer.Limiter.TryTake(Environment.TickCount64)) break;
                    if (remote.MayRequest(viewer.Member))
                        ControlRequested?.Invoke(new RemoteControlRequest(viewer.Id, viewer.Name, (RemoteControlScope)ask.RequestedScope, DateTimeOffset.Now,
                            viewer.Address, viewer.Member is not null));
                    // (1.6.3) Antes o pedido sumia em silêncio e quem pediu ficava esperando para sempre.
                    else SendQuietly(viewer, new ControlGrantMessage(0, ControlGrantMessage.NoteNotAllowed));
                    break;
                case AudienceMessage audience when viewer.IsServer:
                    OnServerAudience(viewer, audience);
                    break;
                case UnknownControlMessage unknown:
                    Log.Debug($"Mensagem de tipo desconhecido de {viewer.Name}: {unknown.Type}");
                    break;
                case ByeMessage bye:
                    if (viewer.IsServer) Log.Info($"O servidor encerrou a conexão: {bye.Reason}");
                    return;
            }
        }
    }

    /// <summary>
    /// Passa a retransmissão pelo orçamento do viewer (25% do bitrate do stream): o que estoura é descartado, então quem
    /// manda NACK sem parar não tira a banda dos outros nem do vídeo novo.
    /// </summary>
    private void ThrottleRetransmission(RemoteViewer viewer, List<MediaChunk> resend)
    {
        var streamKbps = (HasVideo ? _target.BitrateKbps : 0) + (HasCameraOverlay ? Volatile.Read(ref _cameraKbps) : 0);
        var now = MediaClock.Now;
        // Cada pacote paga o seu tamanho; o que não cabe no saldo é descartado (e contado no orçamento).
        List<MediaChunk>? allowed = null;
        for (var i = 0; i < resend.Count; i++)
        {
            var chunk = resend[i];
            if (viewer.Retransmit.TryTake(chunk.Payload.Length + MediaHeader.Size + PacketCipher.TagSize, now, streamKbps)) allowed?.Add(chunk);
            else allowed ??= resend.GetRange(0, i);
        }
        if (allowed is not null && Environment.TickCount64 - viewer.LastRetransmitLogMs > 5000)
        {
            viewer.LastRetransmitLogMs = Environment.TickCount64;
            Log.Warn($"{viewer.Name} pediu mais retransmissão que o orçamento ({viewer.Retransmit.DroppedPackets} pacotes descartados até agora).");
        }
        var toSend = allowed ?? resend;
        if (toSend.Count > 0) _pacer?.EnqueueRetransmission(viewer, toSend);
    }

    public int RecheckMembers()
    {
        if (_options.MemberGate is not { } gate) return 0;
        var removed = 0;
        foreach (var viewer in _viewers.Values)
        {
            if (viewer.Member is not { } member || viewer.MemberKey is not { } key) continue;
            string? refusal;
            try { refusal = gate(member, key); }
            catch (Exception exception) { refusal = null; Log.Warn($"Conferir quem assiste: {exception.Message}"); }
            if (refusal is null) continue;
            Log.Warn($"{viewer.Name} saiu da transmissão só para membros: {refusal}");
            _ = viewer.SendAsync(new ByeMessage(refusal, ByeMessage.Removed), CancellationToken.None);
            viewer.Kicked.Cancel();
            removed++;
        }
        return removed;
    }

    public void Kick(Guid id)
    {
        if (_viewers.TryGetValue(id, out var viewer))
        {
            _ = viewer.SendAsync(new ByeMessage("O host removeu você da transmissão.", ByeMessage.Removed), CancellationToken.None);
            viewer.Kicked.Cancel();
        }
    }

    /// <summary>Envia tráfego de teste para um viewer por alguns segundos e espera o resultado.</summary>
    public async Task RunBandwidthTestAsync(Guid id, int seconds = 3, int targetMbps = 400)
    {
        if (!_viewers.TryGetValue(id, out var viewer) || _sender is null) return;
        // (Revisão 1.8.0) O teste satura o link de propósito: enquanto ele roda (e um pouco depois, para as estatísticas
        // voltarem ao normal) o controle adaptativo não decide nada, senão um teste derrubaria a qualidade de todos.
        Interlocked.Exchange(ref _adaptivePausedUntilMs, Environment.TickCount64 + (seconds + 3) * 1000L);
        await viewer.SendAsync(new BandwidthTestRequestMessage(seconds, targetMbps), CancellationToken.None);
        await Task.Run(() =>
        {
            var payload = RandomNumberGenerator.GetBytes(Packetizer.DefaultPayloadSize);
            var bytesPerMs = targetMbps * 1_000_000 / 8.0 / 1000.0;
            var watch = Stopwatch.StartNew();
            double sent = 0;
            uint index = 0;
            while (watch.Elapsed.TotalSeconds < seconds && !viewer.Kicked.IsCancellationRequested)
            {
                while (sent < watch.Elapsed.TotalMilliseconds * bytesPerMs)
                {
                    var chunk = new MediaChunk { Header = new MediaHeader { Type = MediaPacketType.Probe, FrameId = index++, Count = 1 }, Payload = payload };
                    SenderFor(viewer).Send(viewer.Cipher, ref viewer.PacketCounter, chunk, viewer.MediaAddress);
                    sent += payload.Length + MediaHeader.Size;
                }
                Thread.Sleep(1);
            }
        });
    }

    private async Task DrainUdpAsync()
    {
        // Lê os "keepalive" dos viewers (abrem o firewall deles para o nosso tráfego) e descarta.
        var buffer = new byte[2048];
        EndPoint any = MediaEndpoints.AnyEndPoint(_udp!);
        while (!_cancellation.IsCancellationRequested)
        {
            try { await _udp!.ReceiveFromAsync(buffer, SocketFlags.None, any, _cancellation.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { }
        }
    }

    private bool IsThrottled(string ip) => _failures.IsThrottled(ip, DateTimeOffset.UtcNow);

    private void RegisterFailure(string ip) => _failures.RegisterFailure(ip, DateTimeOffset.UtcNow);

    // ───────────────────────── Negociação e configuração ─────────────────────────

    private readonly object _configGate = new();

    /// <summary>Escolhe o codec comum a todos os viewers (AV1 &gt; HEVC &gt; H.264) e o melhor encoder para ele.</summary>
    private bool Renegotiate(RemoteViewer? joining)
    {
        lock (_configGate)
        {
            var everyone = _viewers.Values.Where(v => IsWatching(v) || v == joining).ToList();
            if (everyone.Count == 0 || !HasVideo) return true;
            // (1.7.2) Quem transmite vendo a própria tela não escolhe codec nem limita a qualidade dos outros: só conta
            // quando está sozinho. Se ele não decodifica o codec dos outros, só ele fica de fora.
            var others = everyone.Where(v => !v.IsSelf).ToList();
            var audience = others.Count > 0 ? others : everyone;
            IEnumerable<VideoCodec> common = [VideoCodec.Av1, VideoCodec.Hevc, VideoCodec.H264];
            foreach (var v in audience) common = common.Intersect(v.Hello.Decoders);
            var hostCodecs = _options.Encoders.Select(e => e.Codec).Distinct().ToList();
            var codec = CodecNegotiation.Choose(hostCodecs, common, _options.PreferredCodec);
            if (codec is null) return false;
            if (joining is { IsSelf: true } self && !self.Hello.Decoders.Contains(codec.Value)) return false;

            var encoder = _options.Encoders.FirstOrDefault(e => e.FfmpegName == _options.PreferredEncoder && e.Codec == codec)
                ?? _options.Encoders.Where(e => e.Codec == codec).OrderByDescending(e => e.Hardware).First();

            // Limites do viewer mais fraco.
            var maxFps = audience.Min(v => v.Hello.MaxFps);
            var maxW = audience.Min(v => v.Hello.MaxWidth);
            var maxH = audience.Min(v => v.Hello.MaxHeight);
            var resolution = _options.Resolution;
            while (resolution != Resolution.P720 && (resolution.Width > Math.Max(1280, maxW) || resolution.Height > Math.Max(720, maxH)))
                resolution = Resolution.All[Resolution.All.ToList().IndexOf(resolution) - 1];
            var fps = Math.Min(_options.Fps, Math.Max(30, maxFps));
            var bitrate = _options.BitrateKbps > 0 ? _options.BitrateKbps : Quality.TargetBitrateKbps(resolution, fps, codec.Value);
            var profile = new StreamTarget(bitrate, fps, resolution);

            var changed = codec != _codec || encoder.FfmpegName != _encoderName || profile != _profile;
            _codec = codec.Value;
            _encoderName = encoder.FfmpegName;
            if (changed || _adaptive is null)
            {
                _profile = profile;
                _adaptive = _options.Adaptive ? new AdaptiveBitrateController(profile, _codec) : null;
                SetTarget(ApplyUploadBudget(profile), "negociação com os viewers");
            }
            return true;
        }
    }

    private StreamTarget ApplyUploadBudget(StreamTarget target)
    {
        // Qualidade fixa: nada muda sozinho, nem a divisão do upload entre quem assiste.
        if (!_options.Adaptive) return target;
        // O servidor conta como uma pessoa: vai uma cópia só para ele, não importa quantos assistem por ele.
        // (1.7.2) Ver a própria tela não usa o upload: não entra na divisão.
        var watching = Math.Max(1, _viewers.Values.Count(v => IsWatching(v) && !v.IsSelf));
        // A câmera junto usa um pedaço do upload de cada pessoa: a tela fica com o resto.
        var camera = HasCameraOverlay ? Volatile.Read(ref _cameraKbps) : 0;
        var limit = Math.Max(1_000, Quality.PerViewerBitrateKbps(target.BitrateKbps + camera, _options.UploadMbps, watching) - camera);
        return limit < target.BitrateKbps ? target with { BitrateKbps = limit } : target;
    }

    /// <summary>
    /// Troca a qualidade durante a transmissão: resolução, FPS e se ela se adapta à rede (ou fica fixa). Vale na hora:
    /// o encoder é refeito com um keyframe e quem assiste recebe a configuração nova. O limite do viewer mais fraco
    /// (resolução e FPS que ele aguenta) continua valendo. No modo câmera, a câmera passa para o formato novo.
    /// </summary>
    public bool ChangeQuality(Resolution resolution, int fps, bool adaptive)
    {
        if (!HasVideo || fps <= 0) return false;
        lock (_configGate)
        {
            var options = _options;
            if (options.Resolution == resolution && options.Fps == fps && options.Adaptive == adaptive) return false;
            var target = options.Target.Kind == CaptureKind.Camera
                ? options.Target with { Width = resolution.Width, Height = resolution.Height, RefreshRateHz = fps }
                : options.Target;
            _options = options with { Resolution = resolution, Fps = fps, Adaptive = adaptive, Target = target };
            _adaptive = null;
            var reason = adaptive ? "qualidade escolhida por quem transmite" : "qualidade fixa escolhida por quem transmite";
            if (_viewers.Values.Any(v => v.State == ViewerState.Streaming)) Renegotiate(null);
            else
            {
                var bitrate = options.BitrateKbps > 0 ? options.BitrateKbps : Quality.TargetBitrateKbps(resolution, fps, _encoderName.Length > 0 ? _codec : options.PreferredCodec ?? VideoCodec.Hevc);
                _profile = new StreamTarget(bitrate, fps, resolution);
            }
            SetTarget(ApplyUploadBudget(_profile), reason);
            Log.Info($"Qualidade trocada ao vivo: {_profile} ({(adaptive ? "adaptativa" : "fixa")}).");
            return true;
        }
    }

    /// <summary>A qualidade se adapta à rede (false: fixa, do jeito que quem transmite escolheu).</summary>
    public bool AdaptiveQuality => _options.Adaptive;

    private void SetTarget(StreamTarget target, string reason)
    {
        _target = target;
        _reason = reason;
        _wake.Set();
    }

    /// <summary>O tamanho do vídeo enviado. Todos os monitores juntos (1.8.3) usam o orçamento de pixels da qualidade, não a caixa dela.</summary>
    private (int Width, int Height) FitOutput(Resolution resolution, int sourceWidth, int sourceHeight)
        => MonitorLayout.IsAll(_options.Monitor?.DeviceName) ? resolution.FitToPixels(sourceWidth, sourceHeight) : resolution.FitTo(sourceWidth, sourceHeight);

    private StreamConfigMessage CurrentConfig(string reason)
    {
        if (!HasVideo)
            return new StreamConfigMessage(VideoCodec.H264, 0, 0, 0, 0, true, AudioProfile.SampleRate, AudioProfile.Channels, string.Empty, reason,
                VideoEnabled: false, Mode: _options.Mode);
        var (w, h) = FitOutput(_target.Resolution, _sourceSize.Width, _sourceSize.Height);
        return new StreamConfigMessage(_codec, w, h, _target.Fps, _target.BitrateKbps, AudioEnabled, AudioProfile.SampleRate, AudioProfile.Channels, _encoderName, reason,
            VideoEnabled: true, Mode: _options.Mode, CameraOverlay: HasCameraOverlay);
    }

    /// <summary>Até quando (Environment.TickCount64) o controle adaptativo fica parado por causa de um teste de banda.</summary>
    private long _adaptivePausedUntilMs;

    private async Task StatsLoopAsync()
    {
        var token = _cancellation.Token;
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(1000, token); } catch (OperationCanceledException) { break; }
            var streaming = _viewers.Values.Where(IsWatching).ToList();
            var now = MediaClock.NowUs;

            // O que saiu pelo socket no último segundo (o do servidor, se houver, soma): repartido entre quem recebe, é o que
            // cada viewer devia ter recebido, e o controle adaptativo compara com o que o viewer diz que recebeu.
            var sentMbps = 0.0;
            if (_sender is not null)
            {
                var total = Interlocked.Exchange(ref _sender.BytesSent, 0);
                if (_serverSender is { } serverSender) total += Interlocked.Exchange(ref serverSender.BytesSent, 0);
                sentMbps = total * 8 / 1_000_000.0;
            }

            // Controle adaptativo pela pior rede entre os viewers. O FPS que o viewer decodifica é comparado com o que
            // saiu daqui: com a tela parada ou um vídeo de 30 FPS saem menos frames, e isso não é o viewer lento.
            // Amostras com mais de 3 s ficam de fora e quem vê a própria tela não entra (ver LinkAggregator).
            if (_adaptive is not null && streaming.Count > 0 && Environment.TickCount64 >= Interlocked.Read(ref _adaptivePausedUntilMs))
            {
                var sentKbpsPerViewer = sentMbps * 1000 / streaming.Count;
                if (_links.Worst(MediaClock.Now, streaming.Where(v => !v.IsSelf).Select(v => v.Id), _encodedFrames.PerSecond(now), sentKbpsPerViewer) is { } worst)
                {
                    if (_adaptive.Update(worst) is { } next) SetTarget(ApplyUploadBudget(next), _adaptive.LastReason);
                    else if (ApplyUploadBudget(_adaptive.Current) is var budget && budget != _target) SetTarget(budget, $"upload dividido entre {streaming.Count} viewers");
                }
            }
            if (_pacer is { } pacer) pacer.BytesPerSecond = PacingRate();

            var encoder = !HasVideo ? $"Opus {_audioProfile.BitrateKbps} kbps" : string.IsNullOrEmpty(_encoderName) ? "—" : $"{Quality.CodecLabel(_codec)} · {_encoderName}";
            StatisticsUpdated?.Invoke(new HostStatistics(streaming.Sum(v => v.IsServer ? v.Audience : 1), _encodedFrames.PerSecond(now), _encodedBytes.PerSecond(now) * 8 / 1_000_000.0, sentMbps,
                encoder, HasVideo ? _captureBackend : "WASAPI loopback", _target, HasVideo ? _reason : "festa de música", _options.Mode, _audioBytes.PerSecond(now) * 8 / 1000.0,
                CameraSummary(streaming, now)));
            ViewersChanged?.Invoke();
        }
    }

    // ───────────────────────── Pipeline de mídia ─────────────────────────

    private void PipelineLoop()
    {
        GpuDevice? gpu = null;
        ICaptureSource? capture = null;
        GpuColorConverter? converter = null;
        VideoEncoder? encoder = null;
        StreamTarget? active = null;
        string? activeEncoder = null;
        CaptureTarget? captureTarget = null;
        var captureFps = 0;
        uint frameId = 0;
        var packets = new List<EncodedPacket>(4);
        long lastEncodeUs = 0;
        CaptureArea? captureArea = null;
        CaptureRecoveryPolicy? recovery = null;
        var gaveUp = false;

        // Solta tudo menos o device da GPU: quando só a origem da captura sumiu (janela fechada), o device continua bom
        // e não precisa ser criado de novo a cada tentativa.
        void TearDownKeepingGpu()
        {
            encoder?.Dispose(); encoder = null;
            converter?.Dispose(); converter = null;
            capture?.Dispose(); capture = null;
            active = null;
        }

        void TearDown()
        {
            TearDownKeepingGpu();
            gpu?.Dispose(); gpu = null;
        }

        // Uma falha da captura. Devolve true se desistiu (viewers avisados, captura parada); senão já esperou o backoff.
        bool CaptureFailed(string reason, bool keepGpu)
        {
            var step = (recovery ??= CaptureRecoveryPolicy.For(_options.Target.Kind == CaptureKind.Window)).Failed(Environment.TickCount64);
            if (keepGpu) TearDownKeepingGpu(); else TearDown();
            if (step.GiveUp)
            {
                TearDown();
                recovery = null;
                gaveUp = true;
                GiveUpCapture(reason);
                return true;
            }
            StatusChanged?.Invoke($"{reason} Tentando de novo ({step.Failures} de {recovery.MaxFailures - 1})…");
            _cancellation.Token.WaitHandle.WaitOne(step.Wait);
            return false;
        }

        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                var audience = _viewers.Values.Where(IsWatching).ToArray();
                if (audience.Length == 0)
                {
                    if (gpu is not null) { TearDown(); Log.Info("Ninguém assistindo: captura e encoder pausados."); }
                    // Quem estava aqui foi embora (avisado da captura perdida): quem entrar agora começa do zero.
                    gaveUp = false;
                    recovery = null;
                    _wake.WaitOne(250);
                    continue;
                }
                if (gaveUp)
                {
                    // Desistiu e os viewers ainda estão saindo: não recria a captura para eles.
                    _wake.WaitOne(100);
                    continue;
                }

                try
                {
                    var target = _target;
                    if (capture is null)
                    {
                        captureTarget = _options.Target;
                        captureFps = target.Fps;
                        gpu ??= GpuDevice.Create(_options.Monitor?.DeviceName);
                        captureArea = _captureArea;
                        capture = CaptureFactory.Create(gpu, captureTarget, _options.Monitor, captureFps, captureArea);
                        _captureBackend = capture.Backend;
                        _sourceSize = (capture.Width, capture.Height);
                        (recovery ??= CaptureRecoveryPolicy.For(captureTarget.Kind == CaptureKind.Window)).Started(Environment.TickCount64);
                    }
                    if (capture.Lost)
                    {
                        // Janela fechada ou monitor desligado (Item.Closed): recriar de imediato só repete a falha.
                        Log.Warn("A origem da captura foi fechada (Item.Closed).");
                        CaptureFailed(captureTarget?.Kind == CaptureKind.Window ? "A janela capturada foi fechada." : "A tela capturada ficou indisponível.", keepGpu: true);
                        continue;
                    }
                    if (capture.SizeChanged)
                    {
                        Log.Info("Tamanho da origem mudou: recriando captura.");
                        TearDownKeepingGpu();
                        continue;
                    }
                    // Qualidade trocada ao vivo: a câmera muda de formato, e a captura da tela foi aberta com um limite
                    // de FPS (ela entrega no máximo isso), então um FPS maior precisa de uma captura nova.
                    if (_options.Target != captureTarget || target.Fps > captureFps || !ReferenceEquals(_captureArea, captureArea))
                    {
                        Log.Info("Qualidade nova pede outra captura: recriando.");
                        if (_options.Target != captureTarget) recovery = null;
                        TearDownKeepingGpu();
                        continue;
                    }

                    if (active != target || activeEncoder != _encoderName)
                    {
                        var onlyBitrate = active is not null && encoder is not null && activeEncoder == _encoderName
                                          && active.Fps == target.Fps && active.Resolution == target.Resolution
                                          && encoder.TryUpdateBitrate(target.BitrateKbps);
                        if (!onlyBitrate)
                        {
                            encoder?.Dispose();
                            converter?.Dispose();
                            var (w, h) = FitOutput(target.Resolution, capture.Width, capture.Height);
                            converter = new GpuColorConverter(gpu!, capture.Texture, capture.Width, capture.Height, w, h, target.Fps);
                            encoder = OpenEncoder(gpu!, w, h, target);
                            _keyframeRequested = true;
                        }
                        active = target;
                        activeEncoder = _encoderName;
                        BroadcastConfig(onlyBitrate ? "bitrate" : _reason);
                    }

                    var interval = 1_000_000 / target.Fps;
                    var got = capture.WaitForFrame(TimeSpan.FromMilliseconds(Math.Max(1, interval / 1000)), out var timestamp);
                    var now = MediaClock.NowUs;
                    var since = now - lastEncodeUs;
                    // Tela parada: reenvia a cada 100 ms para manter o intra-refresh e os viewers vivos.
                    if (!got && since < 100_000 && !_keyframeRequested) continue;
                    if (got && since < interval * 0.85 && !_keyframeRequested) continue;
                    if (!got) timestamp = now;
                    lastEncodeUs = now;

                    if (_keyframeRequested && now - _lastKeyframeUs > 200_000)
                    {
                        encoder!.RequestKeyframe();
                        _lastKeyframeUs = now;
                        _keyframeRequested = false;
                    }

                    converter!.Convert();
                    packets.Clear();
                    encoder!.Encode(converter.Output, timestamp, packets);
                    foreach (var packet in packets)
                    {
                        _encodedFrames.Add(1, now);
                        _encodedBytes.Add(packet.Data.Length, now);
                        SendFrame(MediaPacketType.Video, frameId++, packet, audience, _retransmit);
                    }
                }
                catch (Exception exception) when (!_cancellation.IsCancellationRequested)
                {
                    Log.Error("Falha no pipeline de vídeo", exception);
                    // Falhou ao criar a captura (janela que não existe mais, por exemplo): o device da GPU está bom e é reaproveitado.
                    // Falhou com a captura rodando (encoder, device perdido): recria tudo.
                    CaptureFailed($"Erro na captura ou no encoder: {exception.Message}.", keepGpu: capture is null && gpu is not null);
                }
            }
        }
        finally
        {
            TearDown();
        }
    }

    /// <summary>
    /// A captura da tela falhou vezes demais seguidas (janela fechada, monitor desligado). Em vez de recriar para sempre
    /// com a imagem congelada nos viewers, avisa todos (despedida sem volta), avisa a interface e deixa o pipeline parado.
    /// </summary>
    private void GiveUpCapture(string reason)
    {
        var message = _options.Target.Kind == CaptureKind.Window
            ? $"{reason} A transmissão da janela foi encerrada."
            : $"{reason} A transmissão foi encerrada porque a captura não voltou.";
        Log.Warn($"Captura perdida, encerrando para os viewers: {message}");
        var farewell = new ByeMessage(message, ByeMessage.Ended);
        var sends = new List<Task>();
        foreach (var viewer in _viewers.Values) sends.Add(viewer.SendAsync(farewell, CancellationToken.None));
        try { Task.WaitAll([.. sends], TimeSpan.FromMilliseconds(500)); } catch { }
        foreach (var viewer in _viewers.Values) viewer.Kicked.Cancel();
        StatusChanged?.Invoke(message);
        CaptureLost?.Invoke(message);
    }

    // ───────────────────────── Câmera junto com a tela ─────────────────────────

    /// <summary>Quem recebe a câmera: está assistindo e tem uma versão que mostra o quadrinho (1.1.0 ou mais nova).</summary>
    private RemoteViewer[] CameraAudience()
        => _viewers.Values.Where(v => IsWatching(v) && v.Hello.Supports(StreamModes.FeatureCameraOverlay)).ToArray();

    /// <summary>
    /// A segunda faixa de vídeo: a câmera, no mesmo codec da tela e num tamanho de quadrinho (até 720p). Tem device,
    /// captura e encoder próprios, então a tela não espera a câmera. Se a câmera falhar (em uso, desligada, bloqueada
    /// pela privacidade do Windows), a tela continua e a câmera tenta de novo com espera crescente.
    /// </summary>
    private void CameraLoop()
    {
        var camera = _options.OverlayCamera!;
        var fps = Math.Clamp(camera.Fps, 5, 60);
        var interval = 1_000_000 / fps;
        GpuDevice? gpu = null;
        CameraCapture? capture = null;
        GpuColorConverter? converter = null;
        VideoEncoder? encoder = null;
        string? activeEncoder = null;
        uint frameId = 0;
        var packets = new List<EncodedPacket>(4);
        long lastEncodeUs = 0;
        long lastKeyframeUs = 0;
        var failures = 0;

        void TearDown()
        {
            encoder?.Dispose(); encoder = null;
            converter?.Dispose(); converter = null;
            capture?.Dispose(); capture = null;
            gpu?.Dispose(); gpu = null;
            activeEncoder = null;
            _cameraFormat = string.Empty;
        }

        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                var audience = CameraAudience();
                string encoderName;
                VideoCodec codec;
                lock (_configGate) (encoderName, codec) = (_encoderName, _codec);
                if (audience.Length == 0 || encoderName.Length == 0)
                {
                    if (gpu is not null) { TearDown(); Log.Info("Ninguém recebendo a câmera: câmera desligada."); }
                    _cameraWake.WaitOne(250);
                    continue;
                }

                try
                {
                    if (gpu is null)
                    {
                        gpu = GpuDevice.Create(_options.Monitor?.DeviceName);
                        capture = new CameraCapture(gpu, camera.DeviceId, camera.Width, camera.Height, fps);
                    }
                    if (capture!.SizeChanged)
                    {
                        Log.Info("A câmera mudou de formato: recriando.");
                        TearDown();
                        continue;
                    }

                    // Mesmo codec da tela: quando a tela troca de encoder (alguém entrou ou saiu), a câmera acompanha.
                    if (encoder is null || activeEncoder != encoderName)
                    {
                        encoder?.Dispose();
                        converter?.Dispose();
                        var (w, h) = Quality.FitWithin(capture.Width, capture.Height, camera.Width, camera.Height);
                        var kbps = Quality.CameraOverlayBitrateKbps(w, h, fps, codec);
                        converter = new GpuColorConverter(gpu, capture.Texture, capture.Width, capture.Height, w, h, fps);
                        encoder = OpenCameraEncoder(gpu, new EncoderSettings(encoderName, codec, w, h, fps, kbps));
                        activeEncoder = encoderName;
                        _cameraFormat = $"{w}×{h}";
                        if (Interlocked.Exchange(ref _cameraKbps, kbps) != kbps && _options.UploadMbps > 0)
                            SetTarget(ApplyUploadBudget(_adaptive?.Current ?? _profile), _reason);
                        _cameraKeyframeRequested = true;
                        if (_cameraProblem is not null) StatusChanged?.Invoke("A câmera voltou e está indo junto com a tela.");
                        _cameraProblem = null;
                        failures = 0;
                    }

                    var got = capture.WaitForFrame(TimeSpan.FromMilliseconds(Math.Max(1, interval / 1000)), out var timestamp);
                    var now = MediaClock.NowUs;
                    var since = now - lastEncodeUs;
                    // Sem frame novo (câmera travou ou foi tampada): reenvia de vez em quando para quem acabou de entrar.
                    if (!got && since < 500_000 && !_cameraKeyframeRequested) continue;
                    if (got && since < interval * 0.85 && !_cameraKeyframeRequested) continue;
                    if (!got) timestamp = now;
                    lastEncodeUs = now;

                    if (_cameraKeyframeRequested && now - lastKeyframeUs > 200_000)
                    {
                        encoder!.RequestKeyframe();
                        lastKeyframeUs = now;
                        _cameraKeyframeRequested = false;
                    }

                    converter!.Convert();
                    packets.Clear();
                    encoder!.Encode(converter.Output, timestamp, packets);
                    foreach (var packet in packets)
                    {
                        _cameraFrames.Add(1, now);
                        _cameraBytes.Add(packet.Data.Length, now);
                        SendFrame(MediaPacketType.CameraVideo, frameId++, packet, audience, _cameraRetransmit);
                    }
                }
                catch (Exception exception) when (!_cancellation.IsCancellationRequested)
                {
                    failures++;
                    TearDown();
                    var problem = exception.Message;
                    if (_cameraProblem != problem)
                    {
                        Log.Error("A câmera junto com a tela falhou", exception);
                        StatusChanged?.Invoke($"A câmera não foi junto: {problem} A tela continua normal; a câmera tenta de novo sozinha.");
                    }
                    _cameraProblem = problem;
                    // 2 s, 4 s, 8 s, 16 s e depois a cada 30 s; alguém entrando tenta na hora.
                    var wait = TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(failures - 1, 4)));
                    WaitHandle.WaitAny([_cancellation.Token.WaitHandle, _cameraWake], wait);
                }
            }
        }
        finally
        {
            TearDown();
        }
    }

    /// <summary>Abre o encoder da câmera: o mesmo da tela e, se ele recusar uma segunda sessão, outro do mesmo codec.</summary>
    private VideoEncoder OpenCameraEncoder(GpuDevice gpu, EncoderSettings settings)
    {
        try
        {
            return new VideoEncoder(gpu, settings);
        }
        catch (Exception exception)
        {
            Log.Warn($"Encoder {settings.EncoderName} recusou a câmera: {exception.Message}");
            foreach (var fallback in _options.Encoders.Where(e => e.Codec == settings.Codec && e.FfmpegName != settings.EncoderName).OrderByDescending(e => e.Hardware))
            {
                try { return new VideoEncoder(gpu, settings with { EncoderName = fallback.FfmpegName }); }
                catch (Exception inner) { Log.Warn($"Encoder {fallback.FfmpegName} também recusou a câmera: {inner.Message}"); }
            }
            throw new InvalidOperationException($"Nenhum encoder {Quality.CodecLabel(settings.Codec)} aceitou a câmera junto com a tela.", exception);
        }
    }

    /// <summary>Uma linha sobre a câmera junto para a tela Transmissão (vazio sem câmera).</summary>
    private string CameraSummary(List<RemoteViewer> streaming, long now)
    {
        if (!HasCameraOverlay) return string.Empty;
        if (_cameraProblem is { } problem) return $"Câmera com problema: {problem}";
        if (streaming.Count == 0) return "Câmera junto: liga quando alguém entrar.";
        if (!streaming.Any(v => v.Hello.Supports(StreamModes.FeatureCameraOverlay)))
            return "Câmera junto: quem está assistindo usa uma versão antiga do ScreenFlow, que não mostra a câmera.";
        var frames = _cameraFrames.PerSecond(now);
        if (frames == 0) return "Câmera junto: ligando…";
        return $"Câmera junto: {_cameraFormat} · {frames:0} FPS · {_cameraBytes.PerSecond(now) * 8 / 1_000_000.0:0.0} Mbps";
    }

    private VideoEncoder OpenEncoder(GpuDevice gpu, int width, int height, StreamTarget target)
    {
        var settings = new EncoderSettings(_encoderName, _codec, width, height, target.Fps, target.BitrateKbps);
        try
        {
            return new VideoEncoder(gpu, settings);
        }
        catch (Exception exception)
        {
            // Encoder escolhido falhou (driver, sessão NVENC esgotada...). Tenta os outros do mesmo codec e depois H.264.
            Log.Warn($"Encoder {_encoderName} falhou: {exception.Message}");
            foreach (var fallback in _options.Encoders.Where(e => e.FfmpegName != _encoderName && _viewers.Values.All(v => v.Hello.Decoders.Contains(e.Codec)))
                         .OrderByDescending(e => e.Codec == _codec).ThenByDescending(e => e.Hardware))
            {
                try
                {
                    var encoder = new VideoEncoder(gpu, settings with { EncoderName = fallback.FfmpegName, Codec = fallback.Codec });
                    _encoderName = fallback.FfmpegName;
                    _codec = fallback.Codec;
                    if (!fallback.Hardware) StatusChanged?.Invoke($"Usando encoder por software ({fallback.FfmpegName}). 4K a 165 FPS não vai rodar assim.");
                    return encoder;
                }
                catch (Exception inner) { Log.Warn($"Encoder {fallback.FfmpegName} também falhou: {inner.Message}"); }
            }
            throw;
        }
    }

    private void BroadcastConfig(string reason)
    {
        var config = CurrentConfig(reason);
        foreach (var viewer in _viewers.Values.Where(v => v.State == ViewerState.Streaming))
            _ = viewer.SendAsync(config, CancellationToken.None);
    }

    /// <summary>
    /// Liga a captura de áudio já no início (pausada até alguém entrar): o medidor do host funciona antes de
    /// ter viewers e não há atraso para começar quando a primeira pessoa chega.
    /// </summary>
    private void StartAudio()
    {
        if (!AudioEnabled || _audio is not null) return;
        try
        {
            _audio = _options.AudioSourceFactory?.Invoke(_audioProfile) ?? new SystemAudioCapture(_audioProfile, _options.AudioSeparation);
            if (_audio is SystemAudioCapture system)
            {
                system.Notice += message => StatusChanged?.Invoke(message);
                if (system.LastNotice is { } notice) StatusChanged?.Invoke(notice);
            }
            _audio.Paused = true;
            _audio.PacketReady += OnAudioPacket;
            _audio.Start();
        }
        catch (Exception exception)
        {
            Log.Error("Áudio do sistema indisponível", exception);
            StatusChanged?.Invoke($"Áudio do sistema indisponível: {exception.Message}");
        }
    }

    private void UpdateAudioPause()
    {
        if (_audio is not null) _audio.Paused = !_viewers.Values.Any(IsWatching);
    }

    private void OnAudioPacket(AudioPacket packet)
    {
        if (_sender is null) return;
        MediaChunk chunk;
        if (_audioProfile.Redundant)
        {
            // Festa de música: cada datagrama leva o quadro atual e o anterior.
            chunk = new MediaChunk
            {
                Header = new MediaHeader { Type = MediaPacketType.AudioPair, FrameId = _audioSequence++, Count = 1, TimestampUs = packet.TimestampUs },
                Payload = AudioPair.Pack(packet.Data, _previousAudio),
            };
            _previousAudio = packet.Data;
        }
        else
        {
            chunk = new MediaChunk
            {
                Header = new MediaHeader { Type = MediaPacketType.Audio, FrameId = _audioSequence++, Count = 1, TimestampUs = packet.TimestampUs },
                Payload = packet.Data,
            };
        }
        var now = MediaClock.NowUs;
        foreach (var viewer in _viewers.Values)
        {
            if (!IsWatching(viewer)) continue;
            SenderFor(viewer).Send(viewer.Cipher, ref viewer.PacketCounter, chunk, viewer.MediaAddress);
            _audioBytes.Add(chunk.Payload.Length + MediaHeader.Size + PacketCipher.TagSize, now);
        }
    }

    /// <summary>
    /// (1.5.0) A despedida que vai para quem assiste quando a transmissão acaba. Por padrão diz que o host encerrou e pode
    /// começar outra: quem assiste com a 1.5.0 espera alguns minutos e entra sozinho na próxima (outro modo, por exemplo).
    /// Para trocar de modo, use <see cref="ByeMessage.Switching"/>; para fechar o app, uma despedida sem volta.
    /// </summary>
    public ByeMessage Farewell { get; set; } = new("O host encerrou a transmissão.", ByeMessage.Ended, ByeMessage.EndedResumeSeconds);

    public async ValueTask DisposeAsync()
    {
        if (_cancellation.IsCancellationRequested) return;
        var farewell = Farewell;
        foreach (var viewer in _viewers.Values)
        {
            try { await viewer.SendAsync(farewell, CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(300)); } catch { }
        }
        RemoteInput?.RevokeAll();
        _cancellation.Cancel();
        _wake.Set();
        _cameraWake.Set();
        _listener?.Stop();
        foreach (var listener in _extraListeners) listener.Stop();
        if (_publishLoop is not null) try { await _publishLoop.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        if (_announcer is not null) await _announcer.DisposeAsync();
        _audio?.Dispose();
        foreach (var viewer in _viewers.Values) viewer.Dispose();
        _viewers.Clear();
        _pipeline?.Join(TimeSpan.FromSeconds(3));
        _cameraPipeline?.Join(TimeSpan.FromSeconds(3));
        _pacer?.Dispose();
        _udp?.Dispose();
        _performance?.Dispose();
        if (_acceptLoop is not null) try { await _acceptLoop; } catch { }
        foreach (var loop in _extraAcceptLoops) try { await loop; } catch { }
        if (_udpDrain is not null) try { await _udpDrain; } catch { }
        Log.Info("Host encerrado e recursos liberados.");
        StatusChanged?.Invoke("Transmissão encerrada.");
    }

    private sealed class RemoteViewer : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public RemoteViewer(Guid id, string name, TcpClient client, NetworkStream stream, IPEndPoint mediaEndpoint, byte[] key, byte[] salt, HelloMessage hello, string address)
        {
            Id = id;
            Name = name;
            Client = client;
            Stream = stream;
            MediaEndpoint = mediaEndpoint;
            MediaAddress = MediaEndpoints.Serialize(mediaEndpoint); // na família do socket de mídia (IPv6 dual-mode quando há)
            Address = address;
            Cipher = new PacketCipher(key, salt);
            _hello = hello;
            SpreadFec = hello.Supports(StreamModes.FeatureSpreadFec);
            Remote = hello.Supports(StreamModes.FeatureRemoteControl);
            RemoteInput = hello.Supports(StreamModes.FeatureRemoteInput);
            _input = new InputSealer(key);
            SupportsMediaSeek = Remote && hello.Supports(StreamModes.FeatureMediaSeek);
        }

        public Guid Id { get; }
        public string Name { get; }
        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public IPEndPoint MediaEndpoint { get; }
        public SocketAddress MediaAddress { get; }
        public string Address { get; }
        public PacketCipher Cipher { get; }

        /// <summary>O Hello de quem assiste. Do servidor, muda quando muda quem assiste por ele (<see cref="AudienceMessage"/>).</summary>
        public HelloMessage Hello
        {
            get => _hello;
            set => _hello = value;
        }

        private volatile HelloMessage _hello;

        /// <summary>É o servidor ScreenFlow (1.4.1).</summary>
        public bool IsServer { get; init; }

        /// <summary>(1.7.2) É quem transmite, vendo a própria tela neste PC.</summary>
        public bool IsSelf { get; init; }

        /// <summary>(1.6.0) Quem é a pessoa no servidor, quando a transmissão é só para membros (assinatura já conferida).</summary>
        public Guid? Member { get; init; }

        /// <summary>(1.6.0) A chave de assinatura com que a pessoa provou quem é (para conferir de novo quando os cargos mudam).</summary>
        public byte[]? MemberKey { get; init; }

        /// <summary>O socket do servidor (null: o socket de mídia da transmissão).</summary>
        public MediaSender? Sender { get; init; }

        /// <summary>Quantas pessoas assistem pelo servidor, e quem.</summary>
        public volatile int Audience;
        public volatile string[] AudienceNames = [];

        /// <summary>Entende a paridade espalhada (1.1.1). Versões antigas recebem a paridade de pacotes seguidos.</summary>
        public bool SpreadFec { get; }

        /// <summary>Tem os controles de quem assiste (1.2.0): recebe e manda as mensagens novas. As versões antigas não entendem.</summary>
        public bool Remote { get; }

        /// <summary>Entende a minutagem da 1.4.0: recebe a resposta de cada comando de mídia.</summary>
        public bool SupportsMediaSeek { get; }

        /// <summary>Entende o controle remoto do PC (1.6.0).</summary>
        public bool RemoteInput { get; }

        private readonly InputSealer _input;

        public bool TryOpenInput(ControlInputMessage message, out List<RemoteInputEvent> events)
        {
            events = [];
            byte[] sealedData;
            try { sealedData = Convert.FromBase64String(message.Data ?? string.Empty); }
            catch (FormatException) { return false; }
            return message.Sequence > 0 && _input.TryOpen((ulong)message.Sequence, sealedData, out var plain) && RemoteInputCodec.TryRead(plain, out events);
        }

        public RequestLimiter Limiter { get; } = new();

        /// <summary>Quanto este viewer pode gastar do upload em retransmissão (NACK).</summary>
        public RetransmitBudget Retransmit { get; } = new();
        public long LastRetransmitLogMs;
        public RequestDeduper Requests { get; } = new();
        public ulong PacketCounter;
        public volatile ViewerState State = ViewerState.Authenticating;
        public StatsMessage? LastStats { get; set; }
        public CancellationTokenSource Kicked { get; } = new();

        public ViewerInfo Info => new(Id, Name, Address, State,
            LastStats?.RoundTripMs ?? 0, LastStats?.LossRate ?? 0, (LastStats?.ReceivedKbps ?? 0) / 1000, LastStats?.LatencyMs ?? 0,
            IsServer, Audience, AudienceNames, Member);

        public async Task SendAsync(ControlMessage message, CancellationToken token)
        {
            await _writeLock.WaitAsync(token);
            try { await ControlFraming.WriteAsync(Stream, message, token); }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
            finally { _writeLock.Release(); }
        }

        public void Dispose()
        {
            Kicked.Cancel();
            _input.Dispose();
            Cipher.Dispose();
            Client.Dispose();
        }
    }
}
