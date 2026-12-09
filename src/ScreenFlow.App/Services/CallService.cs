using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App.Services;

/// <summary>Uma chamada que está tocando aqui (para o aviso na tela e a central de notificações).</summary>
public sealed record IncomingCallInfo(Guid CallId, Guid Peer, string Name, bool IsRoom, string? Title, ImageSource? Photo, DateTimeOffset At);

/// <summary>Uma chamada que acabou, como fica no histórico (só metadados: quem, quando, quanto tempo e como terminou).</summary>
public sealed record CallRecord(Guid CallId, Guid Peer, string Name, bool IsRoom, string? Title, bool Outgoing, DateTimeOffset Started, TimeSpan Duration, CallResult Result)
{
    /// <summary>"Chamada perdida de Ana", "Chamada para Ana · 03:21"...</summary>
    public string Summary => Result switch
    {
        CallResult.Completed => $"{(Outgoing ? "Chamada para" : "Chamada de")} {Label} · {CallService.FormatDuration(Duration)}",
        CallResult.Missed => $"Chamada perdida de {Label}",
        CallResult.Declined => Outgoing ? $"{Label} recusou a chamada" : $"Você recusou a chamada de {Label}",
        CallResult.Busy => $"{Label} estava ocupado(a)",
        CallResult.NoAnswer => $"{Label} não atendeu",
        CallResult.Canceled => $"Você cancelou a chamada para {Label}",
        _ => $"A chamada com {Label} falhou",
    };

    private string Label => IsRoom ? $"a sala {(string.IsNullOrEmpty(Title) ? "privada" : Title)}" : Name;
}

/// <summary>Uma pessoa da chamada, para a janela mostrar.</summary>
public sealed record CallPersonInfo(Guid Id, string Name, string State, bool Speaking, bool Muted, bool IsMe, bool CanRemove);

/// <summary>
/// (1.8.0) As chamadas privadas 1:1 e as salas privadas de voz com convite. A lógica (estados, sinais, convites) está em
/// <see cref="CallController"/> (Core, testada); aqui ela é ligada ao chat privado (sinais cifrados por par, só entre
/// contatos), à voz das salas e servidores (um canal efêmero "call-xxxxxxxx", com áudio cifrado pelo segredo da chamada),
/// aos sons, ao histórico e à interface. Só funciona entre quem está numa sala ou servidor em comum: não existe servidor
/// de sinalização global (docs/CHAMADAS.md). Tudo na thread da interface.
/// </summary>
public sealed class CallService
{
    private const int MaxHistory = 200;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _ringTimer;
    private CallController? _controller;
    private EncryptedHistory<CallRecord>? _history;
    private List<CallRecord> _records = [];
    private bool _shellReady;
    private bool _ringSilenced;
    private (RoomServer Server, string Channel)? _before;
    private RoomServer? _mediaServer;
    private CallSession? _lastSession;

    public CallService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        _ringTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(3.2) };
        _ringTimer.Tick += (_, _) => Ring();
    }

    // ───────────────────────── Eventos públicos (a central de notificações liga nestes) ─────────────────────────

    /// <summary>Alguém está ligando e tocou aqui (uma chamada 1:1 ou o convite de uma sala privada).</summary>
    public event Action<IncomingCallInfo>? IncomingCall;

    /// <summary>Uma chamada recebida acabou sem ser atendida aqui (quem ligou desistiu, ou ninguém atendeu a tempo).</summary>
    public event Action<CallRecord>? CallMissed;

    /// <summary>Qualquer mudança: estado, participantes, mudo, o fim da chamada.</summary>
    public event Action? CallStateChanged;

    /// <summary>Uma chamada acabou (qualquer resultado; já está no histórico).</summary>
    public event Action<CallRecord>? CallEnded;

    /// <summary>Uma chamada começou a tocar (para a janela abrir).</summary>
    public event Action? ShellRequested;

    // ───────────────────────── Estado ─────────────────────────

    /// <summary>As chamadas estão funcionando (o chat privado abriu).</summary>
    public bool IsAvailable => _controller is not null;

    /// <summary>A chamada em andamento (null: nenhuma).</summary>
    public CallSession? Current => _controller?.Current;

    /// <summary>A última chamada que acabou (a janela a mostra por alguns segundos).</summary>
    public CallRecord? LastEnded { get; private set; }

    /// <summary>O histórico, da mais recente para a mais antiga.</summary>
    public IReadOnlyList<CallRecord> History => _records;

    /// <summary>Você está numa chamada (tocando ou falando).</summary>
    public bool InCall => Current is { Machine.IsLive: true };

    /// <summary>O toque desta chamada foi silenciado.</summary>
    public bool RingtoneSilenced => _ringSilenced;

    public string? Problem { get; private set; }

    public static string FormatDuration(TimeSpan span)
        => span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{span.Minutes:00}:{span.Seconds:00}";

    // ───────────────────────── Ciclo de vida ─────────────────────────

    /// <summary>Liga as chamadas ao chat privado (chamado quando ele abre). Não faz nada duas vezes nem no modo de demonstração.</summary>
    public void Start()
    {
        if (_controller is not null || AppServices.DemoMode) return;
        if (AppServices.Direct.Chat is not { } chat) return;
        try
        {
            var signaling = new DirectCallSignaling(chat, Locate);
            _controller = new CallController(chat.Self, signaling);
            _controller.Incoming += OnIncoming;
            _controller.Changed += OnChanged;
            _controller.Finished += OnFinished;
            _controller.MediaJoinRequested += OnMediaJoin;
            _controller.MediaLeaveRequested += OnMediaLeave;
            _controller.SecretChanged += OnSecretChanged;
            OpenHistory();
            _timer.Start();
        }
        catch (Exception exception)
        {
            Problem = "As chamadas não abriram neste PC.";
            Log.Warn($"As chamadas não abriram: {exception}");
            _controller = null;
        }
        AttachShell();
    }

    public void Stop()
    {
        _timer.Stop();
        _ringTimer.Stop();
        if (_controller?.Current is { Machine.IsLive: true }) _controller.Hangup(DateTimeOffset.UtcNow);
    }

    private void AttachShell()
    {
        if (_shellReady || System.Windows.Application.Current?.MainWindow is not MainWindow shell) return;
        shell.InitCalls();
        _shellReady = true;
    }

    private void OpenHistory()
    {
        try
        {
            var source = AppServices.Settings.Current.DirectHistoryKey;
            if (source is not { Length: 32 }) return;
            // Uma chave só do histórico de chamadas, derivada da chave das conversas (que já fica cifrada pelo Windows).
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, source, 32, "ScreenFlow chamadas v1"u8.ToArray(), "historico"u8.ToArray());
            var folder = System.IO.Path.Combine(AppInfo.DataDirectory, "mensagens-diretas");
            System.IO.Directory.CreateDirectory(folder);
            _history = new EncryptedHistory<CallRecord>(System.IO.Path.Combine(folder, "chamadas.history"), key, keep: MaxHistory);
            _records = _history.Load(MaxHistory).OrderByDescending(r => r.Started).ToList();
        }
        catch (Exception exception)
        {
            Log.Warn($"O histórico de chamadas não abriu: {exception.Message}");
        }
    }

    // ───────────────────────── Sinalização ─────────────────────────

    /// <summary>Em que servidor (ou na sala da rede) os dois estão agora, para a chamada acontecer lá.</summary>
    private static CallLocation? Locate(Guid peer)
    {
        if (AppServices.Direct.Chat?.Store.Find(peer)?.IdentityKey is not { } key) return null;
        var server = DirectService.Route(peer, key);
        if (server is null) return null;
        return new CallLocation(server.Space is { } space && space.Tag.Length > 0 ? CallLocation.SpaceId(space.Tag) : null);
    }

    private static RoomServer? ServerOf(Guid? location)
    {
        if (location is null) return AppServices.Room.Open;
        return AppServices.Room.AllServers.FirstOrDefault(s => s.Space is { } space && space.Tag.Length > 0 && CallLocation.SpaceId(space.Tag) == location);
    }

    // ───────────────────────── Ações da interface ─────────────────────────

    /// <summary>Liga para alguém. Devolve o motivo quando não deu (null: está chamando).</summary>
    public string? Dial(Guid peer, string name)
    {
        if (_controller is not { } controller) return Problem ?? "As chamadas não estão funcionando neste PC.";
        if (AppServices.Direct.Chat is { } chat && !chat.AllowsCalls(peer)) return "Só dá para ligar para amigos ou para quem você já conversou.";
        var result = controller.Dial(peer, DateTimeOffset.UtcNow);
        return Describe(result, name);
    }

    /// <summary>Cria uma sala privada de voz no servidor aberto (você é o criador). Devolve o motivo quando não deu.</summary>
    public string? StartRoom(string? title, Guid? withPeer = null)
    {
        if (_controller is not { } controller) return Problem ?? "As chamadas não estão funcionando neste PC.";
        // Com uma pessoa em mente, a sala nasce no servidor que vocês têm em comum; senão, no servidor aberto.
        var server = AppServices.Room.Active;
        Guid? space;
        if (withPeer is { } peer && Locate(peer) is { } where) space = where.Space;
        else if (withPeer is not null) return "A pessoa não está numa sala ou servidor em comum com você.";
        else space = server.Space is { } s && s.Tag.Length > 0 ? CallLocation.SpaceId(s.Tag) : null;
        if (withPeer is null && server.Space is not null && space is null) return "Este servidor ainda não tem chave: não dá para criar a sala privada nele.";
        return Describe(controller.StartRoom(title, space, DateTimeOffset.UtcNow), "");
    }

    /// <summary>Convida um amigo para a sala privada (só o criador).</summary>
    public string? Invite(Guid peer, string name)
    {
        if (_controller is not { } controller) return Problem ?? "As chamadas não estão funcionando neste PC.";
        return Describe(controller.Invite(peer, DateTimeOffset.UtcNow), name);
    }

    public bool Accept() => _controller?.Accept(DateTimeOffset.UtcNow) == true;

    public bool Decline() => _controller?.Decline(DateTimeOffset.UtcNow) == true;

    /// <summary>Desliga (desiste, encerra, sai da sala, ou — sendo o criador — encerra a sala para todos).</summary>
    public bool Hangup() => _controller?.Hangup(DateTimeOffset.UtcNow) == true;

    public bool RemoveParticipant(Guid peer) => _controller?.Remove(peer, DateTimeOffset.UtcNow) == true;

    /// <summary>Para o toque desta chamada (o aviso na tela continua).</summary>
    public void SilenceRingtone()
    {
        _ringSilenced = true;
        _ringTimer.Stop();
        CallStateChanged?.Invoke();
    }

    /// <summary>Liga ou desliga o seu microfone na chamada (o mesmo mudo da voz).</summary>
    public void ToggleMute() => AppServices.Room.ToggleMute();

    private static string? Describe(CallStartResult result, string name) => result switch
    {
        CallStartResult.Started => null,
        CallStartResult.AlreadyInCall => "Você já está numa chamada.",
        CallStartResult.NotReachable => name.Length == 0 ? "A pessoa não está numa sala ou servidor em comum com você." : $"{name} não está numa sala ou servidor em comum com você. As chamadas só funcionam entre quem está na mesma sala ou servidor.",
        CallStartResult.TooManyParticipants => $"A sala privada comporta até {CallController.MaxRoomPeople} pessoas.",
        CallStartResult.NotTheHost => "Só quem criou a sala privada pode convidar.",
        CallStartResult.AlreadyInvited => $"{name} já está na sala ou foi convidado(a).",
        _ => "Não deu para começar a chamada.",
    };

    /// <summary>Amigos online (nos servidores em que você está) que ainda não estão na chamada: para o menu "Convidar".</summary>
    public IReadOnlyList<(Guid Id, string Name)> InvitableFriends()
    {
        if (Current is not { Kind: CallKind.Room, IsHost: true, Machine.IsLive: true } session) return [];
        return AppServices.Direct.Friends
            .Where(f => f.IsFriend && f.IsOnline && !session.Participants.Any(p => p.Id == f.Id && p.IsActive))
            .Select(f => (f.Id, f.Name)).ToList();
    }

    // ───────────────────────── O que a janela mostra ─────────────────────────

    /// <summary>A linha de estado da chamada ("Chamando Ana…", "Em chamada · 03:21"...).</summary>
    public string StateText(CallSession session)
    {
        var who = session.Kind == CallKind.Room ? (string.IsNullOrEmpty(session.Title) ? "sala privada" : session.Title) : session.PeerName;
        var now = DateTimeOffset.UtcNow;
        return session.State switch
        {
            CallState.Initializing => "Iniciando…",
            CallState.Calling => $"Chamando {who}…",
            CallState.Ringing when session.Machine.Direction == CallDirection.Incoming
                => session.Kind == CallKind.Room ? $"{session.PeerName} convidou você para a sala {who}" : $"{session.PeerName} está ligando",
            CallState.Ringing => $"Tocando em {who}…",
            CallState.Accepted or CallState.Connecting => "Conectando a voz…",
            CallState.Connected => $"Em chamada · {FormatDuration(session.Machine.Duration(now))}",
            CallState.Reconnecting => "Reconectando… a outra pessoa saiu da sala",
            _ => "Chamada encerrada",
        };
    }

    /// <summary>Quem está na chamada, com a voz e o estado dos convites.</summary>
    public IReadOnlyList<CallPersonInfo> People()
    {
        if (Current is not { } session) return [];
        var list = new List<CallPersonInfo>();
        var inVoice = _mediaServer is { } server && server.VoiceChannel is { } channel && RoomChannels.SameName(channel, session.Channel)
            ? server.VoiceMembers.ToList() : [];
        var self = AppServices.Room.SelfId;
        foreach (var member in inVoice)
            list.Add(new CallPersonInfo(member.Id, member.IsMe ? "Você" : member.Name, "Na chamada", member.Speaking, member.ShowMuted || member.Deafened, member.IsMe,
                session.IsHost && session.Kind == CallKind.Room && !member.IsMe));
        if (!list.Any(p => p.IsMe)) list.Insert(0, new CallPersonInfo(self, "Você", "Entrando…", false, AppServices.Room.MicrophoneOff, true, false));
        if (session.Kind == CallKind.Direct && !list.Any(p => p.Id == session.Peer)) list.Add(new CallPersonInfo(session.Peer, session.PeerName, session.State is CallState.Connected or CallState.Reconnecting ? "Fora da sala" : "Chamando…", false, false, false, false));
        foreach (var person in session.Participants)
        {
            if (list.Any(p => p.Id == person.Id)) continue;
            var state = person.State switch
            {
                CallParticipantState.Invited => "Convite enviado",
                CallParticipantState.Ringing => "Tocando…",
                CallParticipantState.Joined => "Entrando…",
                CallParticipantState.Declined => "Recusou",
                CallParticipantState.Busy => "Ocupado(a)",
                CallParticipantState.NoAnswer => "Não atendeu",
                CallParticipantState.Left => "Saiu",
                _ => "Removido(a)",
            };
            if (person.State is CallParticipantState.Left or CallParticipantState.Removed) continue;
            list.Add(new CallPersonInfo(person.Id, person.Name, state, false, false, false, person.IsActive));
        }
        return list;
    }

    // ───────────────────────── Controlador → voz, sons e histórico ─────────────────────────

    private void OnIncoming(CallSession session)
    {
        _ringSilenced = false;
        var photo = AppServices.Direct.Find(session.Peer)?.Photo;
        var info = new IncomingCallInfo(session.Id, session.Peer, session.PeerName, session.Kind == CallKind.Room, session.Title, photo, DateTimeOffset.UtcNow);
        // O toque segue a mesma política da central: com Não perturbar (ou som de avisos críticos desligado) a chamada aparece
        // de forma discreta, sem tocar.
        var decision = AppServices.Presence.Decide(Core.Presence.NoticeSource.Call);
        StartRinging(muted: AppServices.Settings.Current.CallsRingtoneMuted || !decision.Sound || decision.Quiet);
        IncomingCall?.Invoke(info);
        ShellRequested?.Invoke();
    }

    private void OnChanged(CallSession session)
    {
        if (session.Machine.Direction == CallDirection.Outgoing && session.State is CallState.Calling or CallState.Ringing && !_ringTimer.IsEnabled && session.Kind == CallKind.Direct)
        {
            StartRinging(muted: false);
            ShellRequested?.Invoke();
        }
        else if (session.Kind == CallKind.Room && session.IsHost && session.State == CallState.Connecting) ShellRequested?.Invoke();
        if (session.State is not (CallState.Calling or CallState.Ringing)) _ringTimer.Stop();
        _lastSession = session;
        CallStateChanged?.Invoke();
    }

    private void StartRinging(bool muted)
    {
        if (muted) return;
        Ring();
        _ringTimer.Start();
    }

    private void Ring()
    {
        if (Current is not { Machine.IsLive: true } session || session.State is not (CallState.Calling or CallState.Ringing)) { _ringTimer.Stop(); return; }
        if (!_ringSilenced) AppSoundPlayer.Shared.Play(AppSound.Ringing);
    }

    private void OnFinished(CallSession session)
    {
        _ringTimer.Stop();
        var now = DateTimeOffset.UtcNow;
        var record = new CallRecord(session.Id, session.Peer, session.PeerName, session.Kind == CallKind.Room, session.Title, session.Machine.Direction == CallDirection.Outgoing,
            session.Machine.Started, session.Machine.Duration(now), session.Result);
        LastEnded = record;
        _records.Insert(0, record);
        if (_records.Count > MaxHistory) _records.RemoveRange(MaxHistory, _records.Count - MaxHistory);
        _history?.Append(record);
        AppSoundPlayer.Shared.Play(AppSound.CallEnded);
        if (session.Result == CallResult.Missed) CallMissed?.Invoke(record);
        CallEnded?.Invoke(record);
        CallStateChanged?.Invoke();
        _ringSilenced = false;
        if (_lastSession == session) _lastSession = null;
    }

    private async void OnMediaJoin(CallSession session)
    {
        try
        {
            var server = ServerOf(session.Space);
            if (server is null) throw new InvalidOperationException("O servidor da chamada não está aberto neste PC.");
            _mediaServer = server;
            server.SetCallKey(session.Id, session.Secret);
            var room = AppServices.Room;
            // Se você já estava numa voz pública, a chamada leva você para o canal dela e, no fim, você volta.
            if (room.VoiceServer is { } current && current.VoiceChannel is { } channel && !CallChannels.IsCall(channel)) _before = (current, channel);
            var error = await room.JoinVoiceAsync(server, session.Channel);
            if (error is not null) throw new InvalidOperationException(error);
            _controller?.MediaJoined(DateTimeOffset.UtcNow);
        }
        catch (Exception exception)
        {
            Log.Warn($"A voz da chamada não abriu: {exception.Message}");
            _mediaServer?.ClearCallKey(session.Id);
            LastFailure = exception.Message;
            _controller?.MediaFailed(DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Por que a voz da última chamada não abriu (microfone, servidor fechado...).</summary>
    public string? LastFailure { get; private set; }

    private async void OnMediaLeave(CallSession session)
    {
        var server = _mediaServer;
        _mediaServer = null;
        if (server is null) return;
        server.ClearCallKey(session.Id);
        try
        {
            if (server.VoiceChannel is { } channel && RoomChannels.SameName(channel, session.Channel))
            {
                var before = _before;
                _before = null;
                if (before is { } previous && AppServices.Room.AllServers.Contains(previous.Server)) await AppServices.Room.JoinVoiceAsync(previous.Server, previous.Channel);
                else await server.LeaveVoiceAsync();
            }
        }
        catch (Exception exception) { Log.Warn($"Não deu para sair da voz da chamada: {exception.Message}"); }
    }

    private void OnSecretChanged(CallSession session) => _mediaServer?.SetCallKey(session.Id, session.Secret);

    private void Tick()
    {
        if (_controller is not { } controller) return;
        AttachShell();
        controller.AcceptIncoming = AppServices.Settings.Current.CallsAcceptIncoming;
        var now = DateTimeOffset.UtcNow;
        controller.Tick(now);
        if (controller.Current is not { Machine.IsLive: true } session) return;
        if (_mediaServer is { } server && session.SelfInVoice && !server.Rejoining)
        {
            // Saiu da voz da chamada por outro caminho (botão da barra de voz, trocou de canal): é desligar.
            if (server.VoiceChannel is not { } channel || !RoomChannels.SameName(channel, session.Channel))
            {
                controller.Hangup(now);
                return;
            }
            controller.VoiceMembers(server.VoiceMembers.Where(m => !m.IsMe).Select(m => m.Id).ToHashSet(), now);
        }
        // O relógio e quem está falando mudam sem a chamada mudar: a janela se atualiza.
        CallStateChanged?.Invoke();
    }
}
