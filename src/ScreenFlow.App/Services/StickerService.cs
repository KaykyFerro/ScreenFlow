using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

/// <summary>Em que pé está uma figurinha do chat.</summary>
public enum StickerState
{
    /// <summary>O arquivo está vindo de quem mandou.</summary>
    Waiting,

    Ready,

    /// <summary>Ninguém mandou o arquivo (dá para pedir de novo).</summary>
    Failed,

    /// <summary>O arquivo chegou mas não abre.</summary>
    Broken,
}

/// <summary>Os quadros de uma figurinha já abertos para mostrar (divididos entre todas as linhas com a mesma figurinha).</summary>
public sealed class StickerFrames(IReadOnlyList<BitmapSource> images, int[] delays, int loops, int side)
{
    public IReadOnlyList<BitmapSource> Images { get; } = images;
    public int[] Delays { get; } = delays;
    public int Loops { get; } = loops;
    public int Side { get; } = side;
    public bool IsAnimated => Images.Count > 1;
    public long Bytes => Images.Sum(i => (long)i.PixelWidth * i.PixelHeight * 4);
}

/// <summary>
/// (1.5.0) Uma figurinha numa mensagem (ou na prévia do campo de mensagem, ou no painel): o estado do arquivo, os quadros
/// para mostrar e o som (tocar, pausar, repetir, progresso).
/// </summary>
public sealed class StickerItem : RoomRowBase
{
    public const double ChatBox = 160;

    private StickerState _state;
    private StickerFrames? _frames;
    private bool _playing;
    private bool _repeat;
    private double _progress;
    private bool _favorite;
    private string? _soundProblem;
    private bool _hasSound;

    internal StickerItem(ChatSticker sticker, Guid author, bool mine, Guid? directPeer, Guid? serverId, Func<byte[]?>? local = null)
    {
        Sticker = sticker;
        Author = author;
        IsMine = mine;
        DirectPeer = directPeer;
        ServerId = serverId;
        Local = local;
        _hasSound = sticker.HasAudio;
        var scale = Math.Min(ChatBox / Math.Max(1, sticker.Width), ChatBox / Math.Max(1, sticker.Height));
        DisplayWidth = Math.Max(48, Math.Round(sticker.Width * scale));
        DisplayHeight = Math.Max(48, Math.Round(sticker.Height * scale));
        Epoch = Stopwatch.GetTimestamp();
    }

    public ChatSticker Sticker { get; }
    public Guid Author { get; }
    public bool IsMine { get; }
    internal Guid? DirectPeer { get; }
    public Guid? ServerId { get; }

    /// <summary>De onde vem o arquivo quando não é da sala (a biblioteca, ou a figurinha que você está preparando).</summary>
    internal Func<byte[]?>? Local { get; }

    public string Name => Sticker.Name;
    public bool HasName => Sticker.Name.Length > 0;
    public double DisplayWidth { get; }
    public double DisplayHeight { get; }

    /// <summary>Quando a animação começou a contar (o som reinicia isso para ficar junto).</summary>
    public long Epoch { get; internal set; }

    public StickerState State
    {
        get => _state;
        internal set => Set(ref _state, value, nameof(State), nameof(IsReady), nameof(StatusText), nameof(HasStatus), nameof(IsProblem), nameof(CanRetry));
    }

    public bool IsReady => _state == StickerState.Ready;
    public bool IsProblem => _state is StickerState.Failed or StickerState.Broken;
    public bool CanRetry => _state == StickerState.Failed;

    public string StatusText => _state switch
    {
        StickerState.Waiting => "chegando…",
        StickerState.Failed => "não chegou",
        StickerState.Broken => "não abriu",
        _ => string.Empty,
    };

    public bool HasStatus => _state != StickerState.Ready;

    public StickerFrames? Frames
    {
        get => _frames;
        internal set => Set(ref _frames, value, nameof(Frames));
    }

    /// <summary>Tem som de verdade (depois de abrir, só se o som abriu inteiro; antes, o que a mensagem diz).</summary>
    public bool HasSound
    {
        get => _hasSound;
        internal set => Set(ref _hasSound, value, nameof(HasSound), nameof(SoundText), nameof(Hint));
    }

    public string SoundText => VoiceNote.Clock(Sticker.AudioMs);

    public bool IsPlaying
    {
        get => _playing;
        internal set => Set(ref _playing, value, nameof(IsPlaying), nameof(SoundGlyph), nameof(SoundHint));
    }

    public bool Repeat
    {
        get => _repeat;
        set => Set(ref _repeat, value, nameof(Repeat));
    }

    /// <summary>De 0 a 1, enquanto o som toca.</summary>
    public double Progress
    {
        get => _progress;
        internal set => Set(ref _progress, value, nameof(Progress));
    }

    public bool IsFavorite
    {
        get => _favorite;
        internal set => Set(ref _favorite, value, nameof(IsFavorite), nameof(FavoriteText));
    }

    public string FavoriteText => _favorite ? "Tirar das favoritas" : "Favoritar";

    /// <summary>Por que o som não toca neste PC (null: toca).</summary>
    public string? SoundProblem
    {
        get => _soundProblem;
        internal set => Set(ref _soundProblem, value, nameof(SoundProblem), nameof(SoundHint), nameof(HasSoundProblem), nameof(SoundGlyph));
    }

    public bool HasSoundProblem => _soundProblem is not null;

    /// <summary>Pausar, tocar ou, quando o som não abre neste PC, o aviso.</summary>
    public string SoundGlyph => _playing ? "\uE769" : _soundProblem is not null ? "\uE7BA" : "\uE768";
    public string SoundHint => _soundProblem ?? (_playing ? "Pausar o som" : $"Tocar o som ({SoundText})");

    /// <summary>"Gato dançando · Animada · com som (0:04)".</summary>
    public string Hint
    {
        get
        {
            var description = Core.Media.Sticker.Describe(Sticker.Animated, _hasSound ? Sticker.AudioMs : 0);
            return Name.Length > 0 ? $"{Name} · {description}" : $"Figurinha · {description}";
        }
    }

    internal void Restart() => Epoch = Stopwatch.GetTimestamp();
}

/// <summary>
/// (1.5.0) As figurinhas: a biblioteca deste PC (pacotes, favoritas, recentes), as figurinhas que chegam no chat (pede o
/// arquivo, abre os quadros uma vez só e divide entre as mensagens), o som delas (um de cada vez, nos "Sons do
/// aplicativo" do mixer, junto com a animação) e o envio pela sala ou pelo privado.
/// </summary>
public sealed class StickerService
{
    /// <summary>Quanto de quadros abertos fica na memória (as menos usadas saem primeiro e abrem de novo se precisar).</summary>
    private const long CacheBytes = 160L * 1024 * 1024;

    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, List<WeakReference<StickerItem>>> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StickerFrames> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recent = new();
    private readonly Dictionary<string, Task<StickerFrames?>> _loading = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BitmapSource> _thumbnails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<BitmapSource?>>> _thumbnailWaiters = new(StringComparer.Ordinal);
    /// <summary>De uma figurinha do privado (o arquivo cifrado) para o id dela na biblioteca, depois de guardada.</summary>
    private readonly Dictionary<string, string> _plainIds = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _clock;
    private int _favoritesQueued;
    private StickerLibrary? _library;
    private StickerItem? _current;
    private ClipPlayback? _playback;
    private float[]? _pcm;
    private long _soundStart;
    private int _playVersion;

    public StickerService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _clock = new DispatcherTimer(DispatcherPriority.Render, dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        _clock.Tick += (_, _) => UpdateProgress();
        // "Animar as figurinhas" vale na hora para as que estão na tela.
        AppServices.Settings.Saved += _ => _dispatcher.BeginInvoke(Controls.StickerView.SettingsChanged);
    }

    /// <summary>Um problema para avisar.</summary>
    public event Action<string>? Problem;

    /// <summary>A biblioteca de figurinhas deste PC (no modo de demonstração, numa pasta temporária).</summary>
    public StickerLibrary Library => _library ??= CreateLibrary();

    private StickerLibrary CreateLibrary()
    {
        var folder = AppServices.DemoMode
            ? Path.Combine(Path.GetTempPath(), "ScreenFlow-demo-figurinhas-" + Environment.ProcessId)
            : Path.Combine(AppInfo.DataDirectory, "figurinhas");
        var library = new StickerLibrary(folder);
        library.Changed += OnLibraryChanged;
        return library;
    }

    /// <summary>A biblioteca mudou (de qualquer thread): a estrela das figurinhas da conversa acompanha as favoritas.</summary>
    private void OnLibraryChanged()
    {
        if (Interlocked.Exchange(ref _favoritesQueued, 1) == 1) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Volatile.Write(ref _favoritesQueued, 0);
            foreach (var (id, list) in _items)
            {
                // Do privado, só depois de guardada dá para saber qual é na biblioteca.
                var plain = _plainIds.GetValueOrDefault(id);
                var favorite = Library.IsFavorite(plain ?? id);
                foreach (var reference in list)
                    if (reference.TryGetTarget(out var item) && (item.Sticker.Key is null || plain is not null)) item.IsFavorite = favorite;
            }
        });
    }

    public bool Animate => AppServices.Settings.Current.StickerAnimate;

    // ───────────────────────── Itens ─────────────────────────

    /// <summary>A figurinha de uma mensagem. Pede o arquivo se faltar (a não ser que já esteja na sua biblioteca).</summary>
    public StickerItem ItemFor(ChatSticker sticker, Guid author, bool mine, Guid? directPeer, Guid? serverId, bool live = false)
    {
        var item = new StickerItem(sticker, author, mine, directPeer, serverId);
        item.State = AppServices.DemoMode || HasData(item) ? StickerState.Ready : StickerState.Waiting;
        item.IsFavorite = (sticker.Key is null ? sticker.Id : _plainIds.GetValueOrDefault(sticker.Id)) is { } plain && Library.IsFavorite(plain);
        Track(item);
        if (item.State == StickerState.Waiting) Request(item);
        else if (live && item.HasSound && !mine && AppServices.Settings.Current.StickerAutoPlaySound && _current is null) _ = AutoPlay(item);
        return item;
    }

    /// <summary>Uma figurinha da biblioteca (o painel e a prévia do que você vai mandar).</summary>
    public StickerItem LibraryItem(StickerInfo info)
    {
        var sticker = new ChatSticker(info.Id, Math.Max(1, info.Size), Math.Clamp(info.Width, Sticker.MinSide, Sticker.MaxSide),
            Math.Clamp(info.Height, Sticker.MinSide, Sticker.MaxSide), info.Animated, Math.Clamp(info.AudioMs, 0, Sticker.MaxAudioMs), info.Name);
        var item = new StickerItem(sticker, Guid.Empty, true, null, null, () => Library.Read(info.Id))
        {
            State = StickerState.Ready,
            IsFavorite = Library.IsFavorite(info.Id),
        };
        Track(item);
        return item;
    }

    /// <summary>Uma figurinha que ainda não foi guardada (a prévia do criador).</summary>
    public StickerItem PreviewItem(byte[] data, string name)
    {
        var sticker = Core.Media.Sticker.TryRead(data) ?? throw new InvalidDataException("A figurinha não abriu.");
        var id = RoomBlob.IdOf(data);
        var item = new StickerItem(ChatStickers.Describe(id, data.Length, sticker, name), Guid.Empty, true, null, null, () => data) { State = StickerState.Ready };
        return item;
    }

    private void Track(StickerItem item)
    {
        if (!_items.TryGetValue(item.Sticker.Id, out var list)) _items[item.Sticker.Id] = list = [];
        list.RemoveAll(r => !r.TryGetTarget(out _));
        list.Add(new WeakReference<StickerItem>(item));
    }

    private IEnumerable<StickerItem> Items(string id)
    {
        if (!_items.TryGetValue(id, out var list)) yield break;
        foreach (var reference in list)
            if (reference.TryGetTarget(out var item)) yield return item;
    }

    private bool HasData(StickerItem item)
        => item.Local is not null || AppServices.Blobs.Has(item.Sticker.Id) || (item.Sticker.Key is null && Library.Has(item.Sticker.Id));

    /// <summary>Um arquivo chegou (por qualquer servidor ou conversa): pode ser o de uma figurinha.</summary>
    internal void OnBlobArrived(string id)
    {
        foreach (var item in Items(id))
            if (item.State is StickerState.Waiting or StickerState.Failed) item.State = StickerState.Ready;
    }

    internal void OnBlobFailed(string id)
    {
        foreach (var item in Items(id))
            if (item.State == StickerState.Waiting) item.State = StickerState.Failed;
    }

    /// <summary>Pede o arquivo de novo.</summary>
    public void Retry(StickerItem item)
    {
        if (item.State is StickerState.Failed or StickerState.Waiting) Request(item);
    }

    private void Request(StickerItem item)
    {
        if (AppServices.DemoMode || item.Local is not null) return;
        if (HasData(item))
        {
            item.State = StickerState.Ready;
            return;
        }
        bool asked;
        try
        {
            asked = item.DirectPeer is { } peer
                ? AppServices.Direct.FetchSticker(peer, item.Sticker)
                : AppServices.Room.FetchSticker(item.Sticker, item.Author, item.ServerId);
        }
        catch (Exception exception)
        {
            Log.Debug($"Figurinha não foi pedida: {exception.Message}");
            asked = false;
        }
        item.State = asked ? StickerState.Waiting : StickerState.Failed;
    }

    /// <summary>
    /// O arquivo da figurinha, aberto e conferido (null se não tiver ou não abrir). Numa conversa privada o arquivo
    /// circula cifrado e só a chave que veio dentro da mensagem abre. Chame fora da thread da interface.
    /// </summary>
    public byte[]? Data(StickerItem item)
    {
        byte[]? data;
        if (item.Local is { } local) data = local();
        else
        {
            data = AppServices.Blobs.Get(item.Sticker.Id);
            if (data is null && item.Sticker.Key is null) data = Library.Read(item.Sticker.Id);
            if (data is not null && item.Sticker.Key is { } key) data = DirectCrypto.OpenBlob(data, key);
        }
        return data is not null && Core.Media.Sticker.TryRead(data) is not null ? data : null;
    }

    // ───────────────────────── Quadros ─────────────────────────

    /// <summary>
    /// A primeira imagem de uma figurinha da biblioteca, pequena (a grade do painel e a capa dos pacotes). Já aberta, volta
    /// na hora; senão abre fora da thread da interface, volta null e <paramref name="ready"/> recebe a imagem depois.
    /// </summary>
    public BitmapSource? LibraryThumbnail(string id, int side, Action<BitmapSource?> ready)
    {
        // O id é o SHA-256 do arquivo: o mesmo id é sempre a mesma imagem.
        var key = id + ":" + side;
        if (_thumbnails.TryGetValue(key, out var cached)) return cached;
        if (_thumbnailWaiters.TryGetValue(key, out var waiting))
        {
            waiting.Add(ready);
            return null;
        }
        _thumbnailWaiters[key] = [ready];
        _ = Task.Run(() => Library.Read(id) is { } data ? StickerImaging.Thumbnail(data, side) : null).ContinueWith(task =>
        {
            var image = task.IsCompletedSuccessfully ? task.Result : null;
            if (image is not null)
            {
                if (_thumbnails.Count >= 360) _thumbnails.Remove(_thumbnails.Keys.First());
                _thumbnails[key] = image;
            }
            if (_thumbnailWaiters.Remove(key, out var callbacks))
                foreach (var callback in callbacks) callback(image);
        }, TaskScheduler.FromCurrentSynchronizationContext());
        return null;
    }

    /// <summary>Abre os quadros (uma vez para todas as mensagens com a mesma figurinha) no tamanho pedido.</summary>
    public async Task<StickerFrames?> LoadAsync(StickerItem item, int side)
    {
        if (item.State != StickerState.Ready) return null;
        if (item.Frames is { } done && done.Side >= side) return done;
        var key = $"{item.Sticker.Id}:{(item.Sticker.Key is null ? "" : "k")}:{side}";
        if (_cache.TryGetValue(key, out var cached))
        {
            Touch(key);
            item.Frames = cached;
            ApplySound(item, cached);
            return cached;
        }
        if (!_loading.TryGetValue(key, out var task))
        {
            _loading[key] = task = Task.Run(() =>
            {
                if (Data(item) is not { } data || Core.Media.Sticker.TryRead(data) is not { } sticker) return null;
                var images = StickerImaging.Render(sticker, side);
                return new StickerFrames(images, sticker.Frames.Select(f => f.DelayMs).ToArray(), sticker.Loops, side);
            });
        }
        StickerFrames? frames = null;
        try { frames = await task; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Log.Warn($"Figurinha não abriu: {exception.Message}"); }
        finally { _loading.Remove(key); }
        if (frames is null)
        {
            if (item.Local is null && !HasData(item)) Request(item);
            else item.State = StickerState.Broken;
            return null;
        }
        _cache[key] = frames;
        Touch(key);
        Trim();
        foreach (var same in Items(item.Sticker.Id).Append(item).Distinct())
        {
            if (same.Frames is null || same.Frames.Side < side) same.Frames = frames;
            ApplySound(same, frames);
        }
        return frames;
    }

    /// <summary>Depois de abrir: só mostra o som se o arquivo tiver um som que abre (nunca finge que tem).</summary>
    private void ApplySound(StickerItem item, StickerFrames frames)
    {
        _ = frames;
        if (!item.Sticker.HasAudio) return;
        _ = Task.Run(() => Data(item) is { } data && Core.Media.Sticker.TryRead(data) is { HasAudio: true })
            .ContinueWith(task => item.HasSound = task.IsCompletedSuccessfully && task.Result, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Touch(string key)
    {
        _recent.Remove(key);
        _recent.AddFirst(key);
    }

    private void Trim()
    {
        var total = _cache.Values.Sum(f => f.Bytes);
        while (total > CacheBytes && _recent.Last is { } oldest && _cache.Count > 1)
        {
            _recent.RemoveLast();
            if (_cache.Remove(oldest.Value, out var removed)) total -= removed.Bytes;
        }
    }

    // ───────────────────────── Som ─────────────────────────

    /// <summary>Toca ou pausa o som da figurinha (a animação volta para o começo junto com o som).</summary>
    public void ToggleSound(StickerItem item)
    {
        if (item == _current && item.IsPlaying)
        {
            StopSound();
            return;
        }
        _ = PlaySound(item);
    }

    private async Task AutoPlay(StickerItem item)
    {
        await Task.Delay(400);
        if (_current is null && item.State == StickerState.Ready) await PlaySound(item);
    }

    private async Task PlaySound(StickerItem item)
    {
        StopSound();
        AppServices.VoiceNotes.Stop(); // uma coisa tocando de cada vez
        if (!item.HasSound || item.State != StickerState.Ready) return;
        var version = ++_playVersion;
        int delay = 0;
        float[]? pcm = null;
        string? problem = null;
        try
        {
            (pcm, delay) = await Task.Run(() =>
            {
                if (Data(item) is not { } data || Core.Media.Sticker.TryRead(data) is not { Audio: { } audio } sticker) return ((float[]?)null, 0);
                return (VoiceNoteAudio.Decode(audio), sticker.AudioDelayMs);
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            problem = "O som desta figurinha não abriu neste PC (o decodificador Opus do FFmpeg não carregou).";
            Log.Warn($"Som da figurinha não abriu: {exception.Message}");
        }
        if (version != _playVersion) return;
        if (pcm is null)
        {
            item.SoundProblem = problem ?? "Esta figurinha diz ter som, mas o som não abre.";
            item.HasSound = problem is not null && item.HasSound;
            return;
        }
        _pcm = pcm;
        _current = item;
        item.Restart();
        item.IsPlaying = true;
        item.Progress = 0;
        if (delay > 0) await Task.Delay(delay);
        if (version != _playVersion) return;
        StartPlayback(item);
    }

    private void StartPlayback(StickerItem item)
    {
        if (_pcm is null) return;
        var playback = AppSoundPlayer.Shared.PlayClip(_pcm, channels: 1);
        if (playback is null)
        {
            item.IsPlaying = false;
            item.SoundProblem = "O som não abriu. Confira a saída de som em Configurações › Voz e sala.";
            Problem?.Invoke(item.SoundProblem);
            _current = null;
            return;
        }
        item.SoundProblem = null;
        playback.Ended += ended => _dispatcher.BeginInvoke(() => OnEnded(ended));
        _playback = playback;
        _soundStart = Stopwatch.GetTimestamp();
        _clock.Start();
    }

    private void OnEnded(ClipPlayback ended)
    {
        if (ended != _playback || _current is not { } item) return;
        _playback = null;
        if (item.Repeat)
        {
            item.Restart();
            StartPlayback(item);
            return;
        }
        _clock.Stop();
        item.IsPlaying = false;
        item.Progress = 0;
        _current = null;
        _pcm = null;
    }

    /// <summary>Para o som que estiver tocando.</summary>
    public void StopSound()
    {
        _playVersion++;
        _clock.Stop();
        if (_playback is { } playback)
        {
            _playback = null;
            playback.Stop();
        }
        if (_current is { } item)
        {
            item.IsPlaying = false;
            item.Progress = 0;
        }
        _current = null;
        _pcm = null;
    }

    private void UpdateProgress()
    {
        if (_current is not { } item || _playback is null)
        {
            _clock.Stop();
            return;
        }
        var elapsed = Stopwatch.GetElapsedTime(_soundStart).TotalMilliseconds;
        item.Progress = Math.Clamp(elapsed / Math.Max(1, item.Sticker.AudioMs), 0, 1);
    }

    internal void Shutdown() => StopSound();

    // ───────────────────────── Pacotes ─────────────────────────

    /// <summary>Cria um pacote seu (você aparece como quem criou). Null se já tem pacotes demais.</summary>
    public StickerPack? CreatePack(string name)
    {
        var pack = Library.CreatePack(name, AppServices.Room.SelfName, AppServices.Room.SelfId);
        if (pack is null) Problem?.Invoke($"Dá para ter até {StickerLimits.MaxPacks} pacotes. Apague um para criar outro.");
        return pack;
    }

    /// <summary>O seu primeiro pacote ("Minhas figurinhas", criado na primeira vez que precisa).</summary>
    public StickerPack? DefaultPack()
    {
        var self = AppServices.Room.SelfId;
        return Library.Packs.FirstOrDefault(p => !p.Imported && p.CreatorId == self) ?? CreatePack("Minhas figurinhas");
    }

    // ───────────────────────── Guardar e mandar ─────────────────────────

    /// <summary>Guarda a figurinha (de uma mensagem) nas suas favoritas, ou tira de lá (o que o menu mostrava).</summary>
    public async Task<bool> ToggleFavorite(StickerItem item)
    {
        var favorite = !item.IsFavorite;
        var id = await SaveAsync(item);
        if (id is null) return false;
        Library.SetFavorite(id, favorite);
        foreach (var same in Items(id)) same.IsFavorite = favorite;
        item.IsFavorite = favorite;
        return true;
    }

    /// <summary>Guarda a figurinha (de uma mensagem) num pacote. Devolve o id dela na biblioteca (null se não abriu).</summary>
    public async Task<string?> SaveAsync(StickerItem item, Guid? packId = null)
    {
        var data = await Task.Run(() => Data(item));
        if (data is null)
        {
            Problem?.Invoke("A figurinha ainda não chegou (ou não abre), então não dá para guardar.");
            return null;
        }
        var info = Library.Add(data, item.Name, null, packId);
        if (info is null)
        {
            Problem?.Invoke("Não deu para guardar a figurinha (o pacote pode estar cheio).");
            return null;
        }
        if (item.Sticker.Key is not null) _plainIds[item.Sticker.Id] = info.Id;
        return info.Id;
    }

    /// <summary>
    /// Manda uma figurinha da biblioteca no canal ou na conversa aberta. Devolve o motivo em português quando não deu.
    /// </summary>
    public string? Send(StickerInfo info, Guid? directPeer)
    {
        var data = Library.Read(info.Id);
        if (data is null) return "O arquivo dessa figurinha sumiu deste PC.";
        var problem = directPeer is { } peer ? AppServices.Direct.SendSticker(peer, data, info.Name) : AppServices.Room.SendSticker(data, info.Name);
        if (problem is null) Library.MarkUsed(info.Id);
        return problem;
    }
}
