using System.IO;
using System.Windows.Threading;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

/// <summary>(1.5.0) Onde está o arquivo de uma mensagem de voz.</summary>
public enum VoiceNoteState
{
    /// <summary>Ainda não chegou neste PC (vindo de quem mandou ou de quem já tem).</summary>
    Waiting,
    Ready,
    /// <summary>Não chegou (quem mandou saiu da sala, ou a rede falhou): dá para pedir de novo.</summary>
    Failed,
    /// <summary>Chegou, mas não abre (estragado, ou não bate com o que a mensagem diz).</summary>
    Broken,
}

/// <summary>
/// (1.5.0) O player de uma mensagem de voz na conversa, o mesmo para todas as linhas com a mesma gravação: tocar e
/// pausar, a onda (clique ou arraste para pular), o tempo, a velocidade e a bolinha de "ainda não ouvida".
/// </summary>
public sealed class VoiceNoteItem : RoomRowBase
{
    private VoiceNoteState _state;
    private bool _playing;
    private bool _loading;
    private bool _unplayed;
    private TimeSpan _position;

    internal VoiceNoteItem(ChatVoice voice, Guid author, bool mine, Guid? directPeer, Guid? serverId, byte[]? localData = null)
    {
        Voice = voice;
        Author = author;
        IsMine = mine;
        DirectPeer = directPeer;
        ServerId = serverId;
        LocalData = localData;
    }

    public ChatVoice Voice { get; }
    public Guid Author { get; }
    public bool IsMine { get; }

    /// <summary>A conversa privada de onde veio (null: de um canal).</summary>
    internal Guid? DirectPeer { get; }

    /// <summary>O servidor por rede de onde veio (null: a sala da rede ou uma conversa privada).</summary>
    internal Guid? ServerId { get; }

    /// <summary>A gravação que você acabou de fazer e ainda não mandou (a prévia): os bytes ficam só aqui.</summary>
    internal byte[]? LocalData { get; }

    public IReadOnlyList<byte> Levels => Voice.Waveform;
    public TimeSpan Duration => TimeSpan.FromMilliseconds(Voice.DurationMs);

    public VoiceNoteState State
    {
        get => _state;
        internal set => Set(ref _state, value, nameof(State), nameof(IsReady), nameof(CanPlay), nameof(Glyph), nameof(ButtonHint),
            nameof(StatusText), nameof(HasStatus), nameof(IsProblem));
    }

    public bool IsReady => _state == VoiceNoteState.Ready;

    /// <summary>O botão faz alguma coisa: tocar, pausar ou pedir o arquivo de novo.</summary>
    public bool CanPlay => _state != VoiceNoteState.Broken;

    public bool IsPlaying
    {
        get => _playing;
        internal set => Set(ref _playing, value, nameof(IsPlaying), nameof(Glyph), nameof(ButtonHint), nameof(TimeText));
    }

    /// <summary>Abrindo o áudio para tocar (uma gravação longa leva um instante).</summary>
    public bool IsLoading
    {
        get => _loading;
        internal set => Set(ref _loading, value, nameof(IsLoading), nameof(ShowGlyph));
    }

    public bool ShowGlyph => !_loading;

    /// <summary>De outra pessoa e você ainda não ouviu (guardado cifrado neste PC).</summary>
    public bool IsUnplayed
    {
        get => _unplayed;
        internal set => Set(ref _unplayed, value, nameof(IsUnplayed));
    }

    /// <summary>Onde está (continua daqui; volta para o começo quando termina).</summary>
    public TimeSpan Position
    {
        get => _position;
        internal set => Set(ref _position, value, nameof(Position), nameof(Progress), nameof(TimeText));
    }

    /// <summary>Quanto já tocou, de 0 a 1 (a parte colorida da onda).</summary>
    public double Progress => Voice.DurationMs > 0 ? Math.Clamp(_position.TotalMilliseconds / Voice.DurationMs, 0, 1) : 0;

    /// <summary>"0:32" parada no começo; "0:07 / 0:32" tocando ou parada no meio.</summary>
    public string TimeText => _playing || _position > TimeSpan.Zero ? $"{VoiceNote.Clock(_position)} / {Voice.DurationText}" : Voice.DurationText;

    public string Glyph => _state switch
    {
        VoiceNoteState.Waiting => "",
        VoiceNoteState.Failed => "",
        VoiceNoteState.Broken => "",
        _ => _playing ? "" : "",
    };

    public string ButtonHint => _state switch
    {
        VoiceNoteState.Waiting => "Ainda chegando (clique para pedir de novo)",
        VoiceNoteState.Failed => "Pedir de novo",
        VoiceNoteState.Broken => "Esta mensagem de voz não abre",
        _ => _playing ? "Pausar" : _position > TimeSpan.Zero ? "Continuar de onde parou" : "Ouvir",
    };

    public string StatusText => _state switch
    {
        VoiceNoteState.Waiting => "chegando…",
        VoiceNoteState.Failed => "não chegou: peça de novo",
        VoiceNoteState.Broken => "não abriu",
        _ => string.Empty,
    };

    public bool HasStatus => _state != VoiceNoteState.Ready;
    public bool IsProblem => _state is VoiceNoteState.Failed or VoiceNoteState.Broken;

    /// <summary>"1×", "1,5×", "2×" (a mesma para todas as mensagens de voz).</summary>
    public string SpeedText => VoiceNote.SpeedText(AppServices.Settings.Current.VoiceNoteSpeed);

    public string SpeedHint => "Velocidade (sem mudar o tom da voz)";

    internal void NotifySpeed() => Notify(nameof(SpeedText));
}

/// <summary>
/// (1.5.0) As mensagens de voz, como no WhatsApp: grava do microfone escolhido nas Configurações (com o mesmo
/// tratamento da voz da sala), toca uma de cada vez nos "Sons do aplicativo" do mixer (sem mexer no volume da voz nem no
/// do Windows), na velocidade escolhida, e lembra quais você já ouviu. O áudio de uma mensagem só fica aberto na
/// memória enquanto ela toca (ou fica pausada por pouco tempo).
/// </summary>
public sealed class VoiceNoteService
{
    /// <summary>Pausada por mais que isso, a gravação aberta sai da memória (abre de novo se continuar).</summary>
    private static readonly TimeSpan ReleaseAfter = TimeSpan.FromMinutes(1);

    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, VoiceNoteItem> _items = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _release;
    private PlayedVoiceNotes? _played;
    private VoiceNoteItem? _current;
    private float[]? _pcm;
    private ClipPlayback? _playback;
    private int _loadVersion;
    private VoiceNoteItem? _preview;
    private bool _opening;

    public VoiceNoteService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _clock = new DispatcherTimer(DispatcherPriority.Render, dispatcher) { Interval = TimeSpan.FromMilliseconds(60) };
        _clock.Tick += (_, _) => UpdatePosition();
        _release = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = ReleaseAfter };
        _release.Tick += (_, _) =>
        {
            _release.Stop();
            if (_playback is null) _pcm = null;
        };
    }

    /// <summary>Um problema para avisar (o som não abriu, a mensagem não abre).</summary>
    public event Action<string>? Problem;

    /// <summary>A gravação de agora (null: não está gravando).</summary>
    public VoiceNoteRecorder? Recorder { get; private set; }

    public bool IsRecording => Recorder is not null;

    private PlayedVoiceNotes Played => _played ??= AppServices.DemoMode
        ? new PlayedVoiceNotes(null, null)
        : new PlayedVoiceNotes(Path.Combine(AppInfo.DataDirectory, "mensagens de voz", "ouvidas.dat"), AppServices.FilesKey());

    // ───────────────────────── O player de cada mensagem ─────────────────────────

    /// <summary>O player da mensagem de voz (o mesmo para todas as linhas com a mesma gravação). Pede o arquivo se faltar.</summary>
    public VoiceNoteItem ItemFor(ChatVoice voice, Guid author, bool mine, Guid? directPeer, Guid? serverId)
    {
        if (_items.TryGetValue(voice.Id, out var item)) return item;
        item = new VoiceNoteItem(voice, author, mine, directPeer, serverId)
        {
            State = AppServices.DemoMode || AppServices.Blobs.Has(voice.Id) ? VoiceNoteState.Ready : VoiceNoteState.Waiting,
            IsUnplayed = !mine && !Played.Contains(voice.Id),
        };
        _items[voice.Id] = item;
        if (item.State == VoiceNoteState.Waiting) Request(item);
        return item;
    }

    /// <summary>Um arquivo chegou (por qualquer servidor): pode ser o de uma mensagem de voz.</summary>
    internal void OnBlobArrived(string id)
    {
        if (_items.TryGetValue(id, out var item) && item.State is VoiceNoteState.Waiting or VoiceNoteState.Failed) item.State = VoiceNoteState.Ready;
    }

    /// <summary>Ninguém mandou o arquivo (quem tinha saiu, ou a rede falhou).</summary>
    internal void OnBlobFailed(string id)
    {
        if (_items.TryGetValue(id, out var item) && item.State == VoiceNoteState.Waiting) item.State = VoiceNoteState.Failed;
    }

    /// <summary>O botão do player: tocar, pausar, continuar ou pedir o arquivo de novo.</summary>
    public void Toggle(VoiceNoteItem item)
    {
        switch (item.State)
        {
            case VoiceNoteState.Waiting or VoiceNoteState.Failed:
                Request(item);
                return;
            case VoiceNoteState.Broken:
                return;
        }
        if (item == _current && (item.IsLoading || _playback is not null))
        {
            Pause();
            return;
        }
        Play(item);
    }

    /// <summary>Pula para um ponto (0 a 1). Numa mensagem parada só muda de onde ela começa, como no WhatsApp.</summary>
    public void Seek(VoiceNoteItem item, double fraction)
    {
        if (item.State != VoiceNoteState.Ready) return;
        var position = TimeSpan.FromMilliseconds(item.Voice.DurationMs * Math.Clamp(fraction, 0, 1));
        item.Position = position;
        if (item == _current && _playback is { } playback) playback.Seek(position);
    }

    /// <summary>Avança ou volta alguns segundos (as setas do teclado no player).</summary>
    public void Skip(VoiceNoteItem item, TimeSpan delta)
    {
        if (item.State != VoiceNoteState.Ready || item.Voice.DurationMs <= 0) return;
        var current = item == _current && _playback is { } playback ? playback.Position : item.Position;
        Seek(item, (current + delta).TotalMilliseconds / item.Voice.DurationMs);
    }

    /// <summary>A velocidade de todas as mensagens de voz: 1×, 1,5×, 2× (vale na hora na que está tocando).</summary>
    public void CycleSpeed()
    {
        var settings = AppServices.Settings.Current;
        settings.VoiceNoteSpeed = VoiceNote.NextSpeed(settings.VoiceNoteSpeed);
        if (!AppServices.DemoMode) AppServices.Settings.Save();
        if (_playback is { } playback) playback.Speed = settings.VoiceNoteSpeed;
        foreach (var item in _items.Values) item.NotifySpeed();
        _preview?.NotifySpeed();
    }

    /// <summary>Para o que estiver tocando (a mensagem fica parada onde estava).</summary>
    public void Pause()
    {
        if (_current is not { } item) return;
        _loadVersion++; // um áudio que ainda estava abrindo não toca mais
        item.IsLoading = false;
        if (_playback is { } playback)
        {
            item.Position = playback.Position;
            _playback = null;
            playback.Stop();
        }
        item.IsPlaying = false;
        _clock.Stop();
        if (_pcm is not null) _release.Start();
    }

    /// <summary>Para tudo e solta a memória (o ScreenFlow fechando, ou a gravação começando).</summary>
    public void Stop()
    {
        Pause();
        _release.Stop();
        _pcm = null;
        _current = null;
    }

    private async void Play(VoiceNoteItem item)
    {
        if (_current != item)
        {
            Pause();
            _pcm = null;
            _current = item;
        }
        _release.Stop();
        if (_pcm is null)
        {
            var version = ++_loadVersion;
            item.IsLoading = true;
            float[]? pcm = null;
            try { pcm = await Task.Run(() => Decode(item)); }
            catch (Exception exception) { Log.Warn($"A mensagem de voz não abriu: {exception.Message}"); }
            if (version != _loadVersion) return; // pausada, ou outra começou a tocar enquanto esta abria
            item.IsLoading = false;
            if (pcm is null)
            {
                // Sem o arquivo (apagado do PC desde que chegou): pede de novo. Com ele, é o arquivo que não abre.
                if (item.LocalData is null && !AppServices.Blobs.Has(item.Voice.Id)) Request(item);
                else item.State = VoiceNoteState.Broken;
                _current = null;
                return;
            }
            _pcm = pcm;
        }
        var start = item.Position >= item.Duration - TimeSpan.FromMilliseconds(150) ? TimeSpan.Zero : item.Position;
        var playback = AppSoundPlayer.Shared.PlayClip(_pcm, channels: 1, AppServices.Settings.Current.VoiceNoteSpeed, start);
        if (playback is null)
        {
            Problem?.Invoke("O som não abriu. Confira a saída de som em Configurações › Voz e sala.");
            _release.Start();
            return;
        }
        playback.Ended += ended => _dispatcher.BeginInvoke(() => OnEnded(ended));
        _playback = playback;
        item.Position = start;
        item.IsPlaying = true;
        MarkPlayed(item);
        _clock.Start();
    }

    /// <summary>
    /// Abre a mensagem inteira em mono (fora da thread da interface): confere o contêiner e se a duração bate com a da
    /// mensagem. Null se não abrir.
    /// </summary>
    private static float[]? Decode(VoiceNoteItem item)
    {
        var data = item.LocalData ?? AppServices.Blobs.Get(item.Voice.Id);
        // Numa conversa privada, o arquivo circula cifrado: só a chave que veio dentro da mensagem abre.
        if (data is not null && item.Voice.Key is { } key) data = DirectCrypto.OpenBlob(data, key);
        if (data is null) return null;
        if (VoiceNote.TryDecode(data) is not { } note || Math.Abs(note.DurationMs - item.Voice.DurationMs) > VoiceNote.FrameMs) return null;
        return VoiceNoteAudio.Decode(note);
    }

    private void OnEnded(ClipPlayback ended)
    {
        if (ended != _playback || _current is not { } item) return; // parada de propósito (pausa ou outra mensagem)
        _playback = null;
        _clock.Stop();
        item.IsPlaying = false;
        item.Position = TimeSpan.Zero; // como no WhatsApp: terminou, volta para o começo
        _pcm = null;
        _current = null;
    }

    private void UpdatePosition()
    {
        if (_current is { } item && _playback is { } playback) item.Position = playback.Position;
        else _clock.Stop();
    }

    private void MarkPlayed(VoiceNoteItem item)
    {
        if (!item.IsUnplayed) return;
        item.IsUnplayed = false;
        if (item.LocalData is null) Played.Add(item.Voice.Id);
    }

    /// <summary>Pede o arquivo de novo a quem mandou (e, num canal, a quem mais está na sala e já tem).</summary>
    private void Request(VoiceNoteItem item)
    {
        if (AppServices.DemoMode || item.LocalData is not null) return;
        if (AppServices.Blobs.Has(item.Voice.Id))
        {
            item.State = VoiceNoteState.Ready;
            return;
        }
        bool asked;
        try
        {
            asked = item.DirectPeer is { } peer
                ? AppServices.Direct.FetchVoice(peer, item.Voice)
                : AppServices.Room.FetchVoice(item.Voice, item.Author, item.ServerId);
        }
        catch (Exception exception)
        {
            Log.Debug($"Mensagem de voz não foi pedida: {exception.Message}");
            asked = false;
        }
        item.State = asked ? VoiceNoteState.Waiting : VoiceNoteState.Failed;
    }

    // ───────────────────────── Gravar ─────────────────────────

    /// <summary>
    /// Abre o microfone das Configurações (com o volume e o ajuste automático da voz) e começa a gravar, fora da thread
    /// da interface. Devolve o motivo em português quando não deu (sem microfone, bloqueado pelo Windows...) e se foi a
    /// privacidade do Windows que bloqueou (aí dá para abrir a página certa das configurações do Windows).
    /// </summary>
    public async Task<(string? Problem, bool Blocked)> StartRecordingAsync()
    {
        if (Recorder is not null || _opening) return (null, false);
        _opening = true;
        Stop(); // nada tocando enquanto grava (o microfone pegaria o som)
        var settings = AppServices.Settings.Current;
        var (microphone, gain, autoGain) = (settings.MicrophoneId, settings.MicGainDb, settings.VoiceAutoGain);
        try
        {
            Recorder = await Task.Run(() =>
            {
                var recorder = new VoiceNoteRecorder(microphone, gain, autoGain);
                try { recorder.Start(); }
                catch
                {
                    recorder.Dispose();
                    throw;
                }
                return recorder;
            });
            Log.Info($"Gravando mensagem de voz: {Recorder.Description}");
            return (null, false);
        }
        catch (Exception exception)
        {
            Log.Warn($"A gravação da mensagem de voz não começou: {exception.Message}");
            var code = (exception as System.Runtime.InteropServices.COMException)?.HResult ?? exception.HResult;
            return (RoomServer.MicrophoneProblem(exception), code == unchecked((int)0x80070005));
        }
        finally { _opening = false; }
    }

    /// <summary>Para de gravar e devolve a gravação (null se ficou curta demais para mandar).</summary>
    public RecordedVoiceNote? FinishRecording()
    {
        if (Recorder is not { } recorder) return null;
        Recorder = null;
        try { return recorder.Finish(); }
        catch (Exception exception)
        {
            Log.Warn($"A mensagem de voz não fechou: {exception.Message}");
            recorder.Dispose();
            return null;
        }
    }

    /// <summary>Joga fora a gravação de agora.</summary>
    public void DiscardRecording()
    {
        var recorder = Recorder;
        Recorder = null;
        recorder?.Dispose();
    }

    /// <summary>O player da prévia (a gravação antes de mandar), que toca daqui mesmo.</summary>
    public VoiceNoteItem PreviewFor(RecordedVoiceNote note)
    {
        if (_preview?.LocalData == note.Data) return _preview;
        ClosePreview();
        var voice = new ChatVoice(RoomBlob.IdOf(note.Data), note.Data.Length, note.DurationMs, note.Waveform);
        _preview = new VoiceNoteItem(voice, AppServices.Room.SelfId, true, null, null, note.Data) { State = VoiceNoteState.Ready };
        return _preview;
    }

    /// <summary>A prévia saiu da tela (mandou ou descartou): para de tocar se era ela.</summary>
    public void ClosePreview()
    {
        if (_preview is not null && _current == _preview) Stop();
        _preview = null;
    }

    /// <summary>O ScreenFlow está fechando: para de tocar e fecha o microfone.</summary>
    internal void Shutdown()
    {
        DiscardRecording();
        Stop();
    }

    // ───────────────────────── Capturas de tela ─────────────────────────

    /// <summary>Capturas do CI: uma mensagem no meio, "tocando" (só a aparência; nada toca).</summary>
    internal static void DemoState(VoiceNoteItem item, double progress, bool playing)
    {
        item.Position = TimeSpan.FromMilliseconds(item.Voice.DurationMs * Math.Clamp(progress, 0, 1));
        item.IsPlaying = playing;
        item.IsUnplayed = false;
    }
}
