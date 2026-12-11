using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Media;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

/// <summary>Acha a pasta do Google Drive para computador neste PC (as unidades e a pasta do usuário).</summary>
public static class ChatArchiveFolders
{
    public static string? FindGoogleDrive()
    {
        var drives = new List<(string Root, string? Label)>();
        try
        {
            foreach (var drive in System.IO.DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == System.IO.DriveType.CDRom || !drive.IsReady) continue;
                    drives.Add((drive.RootDirectory.FullName, drive.VolumeLabel));
                }
                catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) { Log.Debug($"Unidades do PC: {exception.Message}"); }
        return CloudFolders.FindGoogleDrive(drives, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }
}

public interface IRoomRow
{
    Guid Id { get; }
}

/// <summary>Cor do avatar de alguém: sempre a mesma para o mesmo PC.</summary>
public sealed record AvatarColors(Brush Background, Brush Foreground)
{
    private static readonly AvatarColors[] Palette =
    [
        Make("#2EE6A6", "#22D3EE", "#03231A"),
        Make("#8B6CFF", "#FF4D8D", "#FFFFFF"),
        Make("#22D3EE", "#5B9BFF", "#04202A"),
        Make("#FFB547", "#FF4D8D", "#2A1204"),
        Make("#5B9BFF", "#8B6CFF", "#FFFFFF"),
        Make("#FF4D8D", "#FF7A59", "#FFFFFF"),
    ];

    public static AvatarColors For(Guid id)
    {
        var bytes = id.ToByteArray();
        var sum = 0;
        foreach (var b in bytes) sum += b;
        return Palette[sum % Palette.Length];
    }

    private static AvatarColors Make(string from, string to, string text)
    {
        var background = new LinearGradientBrush((Color)ColorConverter.ConvertFromString(from), (Color)ColorConverter.ConvertFromString(to), 45);
        background.Freeze();
        var foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(text));
        foreground.Freeze();
        return new AvatarColors(background, foreground);
    }

    /// <summary>Primeira letra (ou número) do nome, para o avatar.</summary>
    public static string Initial(string name)
    {
        foreach (var c in name)
            if (char.IsLetterOrDigit(c)) return char.ToUpperInvariant(c).ToString();
        return "?";
    }
}

public abstract class RoomRowBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, params string[] names)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(names);
    }

    protected void Notify(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>Uma pessoa da sala na lista do chat.</summary>
public sealed class RoomPersonRow(Guid id) : RoomRowBase, IRoomRow
{
    private string _name = string.Empty;
    private string _status = "Online";
    private bool _live;
    private bool _inVoice;
    private bool _muted;
    private StreamMode _mode;
    private string? _watchAddress;
    private bool _viaServer;
    private bool _canMessage;
    private ImageSource? _photo;
    private UserStatus _presence;
    private string? _activity;
    private string? _customStatus;

    public Guid Id { get; } = id;
    public AvatarColors Avatar { get; } = AvatarColors.For(id);
    /// <summary>(1.7.0) O status que a pessoa escolheu (Disponível, Ausente, Não perturbar ou Invisível).</summary>
    public UserStatus Presence { get => _presence; private set => Set(ref _presence, value, nameof(Presence)); }
    /// <summary>(1.7.0) O jogo ou programa que a pessoa está usando, se ela deixou (null: nada).</summary>
    public string? Activity { get => _activity; private set => Set(ref _activity, value, nameof(Activity)); }
    /// <summary>(1.7.0) O status personalizado que a pessoa escreveu (null: nenhum).</summary>
    public string? CustomStatus { get => _customStatus; private set => Set(ref _customStatus, value, nameof(CustomStatus)); }
    /// <summary>(1.7.0) Desde quando esta pessoa está na sala (a primeira vez que o app a viu nesta sessão).</summary>
    public DateTimeOffset Since { get; private set; }
    /// <summary>(1.7.0) O canal de voz em que está (null fora da voz).</summary>
    public string? VoiceChannel { get; private set; }
    /// <summary>(1.7.1) Quantas pessoas assistem a transmissão desta pessoa (0 fora do ar).</summary>
    public int Viewers { get; private set; }
    /// <summary>(1.7.0) O que está transmitindo, sem o "Ao vivo · " ("agora" se não está ao vivo).</summary>
    public string LiveDescription { get; private set; } = "agora";
    public string Name { get => _name; private set => Set(ref _name, value, nameof(Name), nameof(Initial)); }
    public string Initial => AvatarColors.Initial(_name);
    /// <summary>A foto do perfil (null: sem foto, ou ainda baixando).</summary>
    public ImageSource? Photo { get => _photo; set => Set(ref _photo, value, nameof(Photo)); }
    public string StatusText { get => _status; private set => Set(ref _status, value, nameof(StatusText)); }
    public bool IsLive { get => _live; private set => Set(ref _live, value, nameof(IsLive), nameof(ActionText)); }
    public bool InVoice { get => _inVoice; private set => Set(ref _inVoice, value, nameof(InVoice)); }
    public bool Muted { get => _muted; private set => Set(ref _muted, value, nameof(Muted)); }
    public StreamMode LiveMode { get => _mode; private set => Set(ref _mode, value, nameof(LiveMode), nameof(ActionText)); }
    public string? WatchAddress { get => _watchAddress; private set => Set(ref _watchAddress, value, nameof(WatchAddress)); }
    /// <summary>A porta de controle de quem transmite (a do servidor, quando a transmissão vai por ele).</summary>
    public int WatchPort { get; private set; } = AppInfo.DefaultControlPort;
    /// <summary>(1.4.1) A transmissão está no servidor ScreenFlow: assistir é pedir ao servidor a transmissão desta pessoa.</summary>
    public bool ViaServer { get => _viaServer; private set => Set(ref _viaServer, value, nameof(ViaServer)); }
    public string ActionText => LiveMode == StreamMode.AudioOnly ? "Ouvir" : "Assistir";
    /// <summary>(1.5.0) Dá para mandar mensagem direta (a pessoa está num ScreenFlow com chat privado).</summary>
    public bool CanMessage { get => _canMessage; private set => Set(ref _canMessage, value, nameof(CanMessage)); }

    public void Update(RoomPeer peer)
    {
        var presence = peer.Presence;
        Name = presence.Name;
        CanMessage = presence.IdentityKey is not null;
        IsLive = presence.Live;
        LiveMode = presence.LiveMode;
        InVoice = presence.InAnyVoice;
        Muted = presence.Muted;
        WatchAddress = presence.Live ? peer.WatchAddress.ToString() : null;
        WatchPort = presence.ControlPort;
        ViaServer = presence.LiveViaServer;
        var status = presence.Live
            ? (presence.LiveMode == StreamMode.AudioOnly ? "Ao vivo · festa de música" : $"Ao vivo · {presence.LiveSummary}")
              + (presence.LiveViaServer ? " · pelo servidor" : presence.Flags.HasFlag(PresenceFlags.PinRequired) ? " · com PIN" : string.Empty)
            : presence.Watching ? "Assistindo uma transmissão" : "Online";
        // (1.8.0) O canal efêmero de uma chamada privada não mostra o nome técnico.
        if (presence.CurrentVoiceChannel is { } rawChannel)
        {
            var channel = CallChannels.IsCall(rawChannel) ? "chamada privada" : rawChannel;
            status += presence.Deafened ? $" · na voz: {channel}, sem som" : presence.Muted ? $" · na voz: {channel}, mudo" : $" · na voz: {channel}";
        }
        if (!presence.SupportsChannels) status += " · versão antiga, só vê o #geral";
        LiveDescription = status.StartsWith("Ao vivo · ", StringComparison.Ordinal) ? status["Ao vivo · ".Length..] : "agora";
        Presence = presence.Status;
        Activity = presence.Activity;
        CustomStatus = presence.CustomStatus;
        Since = peer.FirstSeen;
        VoiceChannel = presence.CurrentVoiceChannel is { } voiceChannel && CallChannels.IsCall(voiceChannel) ? "chamada privada" : presence.CurrentVoiceChannel;
        Viewers = presence.Live ? presence.Viewers : 0;
        StatusText = Decorate(status, presence.Status, presence.CustomStatus ?? presence.Activity);
    }

    /// <summary>(1.7.0) O texto da lista: o status (se não é Disponível) e o que a pessoa faz; transmitir e voz têm prioridade.</summary>
    private static string Decorate(string core, UserStatus status, string? activity)
    {
        var parts = new List<string>(3);
        if (status == UserStatus.Idle) parts.Add("Ausente");
        else if (status == UserStatus.DoNotDisturb) parts.Add("Não perturbar");
        if (core != "Online") parts.Add(core);
        else if (!string.IsNullOrWhiteSpace(activity)) parts.Add(activity);
        return parts.Count == 0 ? "Online" : string.Join(" · ", parts);
    }

    internal static RoomPersonRow Demo(Guid id, string name, string status, bool live, StreamMode mode, string? address, bool inVoice, ImageSource? photo = null)
        => new(id) { Name = name, StatusText = status, IsLive = live, LiveMode = mode, WatchAddress = address, InVoice = inVoice, Photo = photo, CanMessage = true };
}

public readonly record struct VoiceMemberState(Guid Id, string Name, bool Muted, bool Deafened, bool IsMe);

/// <summary>Alguém na voz: no canal de voz da sala e no painel do menu lateral.</summary>
public sealed class VoiceMemberRow(Guid id) : RoomRowBase, IRoomRow
{
    private string _name = string.Empty;
    private bool _muted;
    private bool _deafened;
    private bool _speaking;
    private bool _isMe;
    private double _volume = 1;
    private ImageSource? _photo;

    public Guid Id { get; } = id;
    public AvatarColors Avatar { get; } = AvatarColors.For(id);
    public string Name { get => _name; private set => Set(ref _name, value, nameof(Name), nameof(Initial), nameof(DisplayName), nameof(Hint)); }
    public string Initial => AvatarColors.Initial(_name);
    public ImageSource? Photo { get => _photo; set => Set(ref _photo, value, nameof(Photo)); }
    // (1.7.1) Só o nome, como na prévia (a dica diz que é você).
    public string DisplayName => _name;
    public bool IsMe { get => _isMe; private set => Set(ref _isMe, value, nameof(IsMe), nameof(DisplayName), nameof(LocallyMuted), nameof(Hint)); }
    public bool Muted { get => _muted; private set => Set(ref _muted, value, nameof(Muted), nameof(ShowMuted)); }
    public bool Deafened { get => _deafened; private set => Set(ref _deafened, value, nameof(Deafened), nameof(ShowMuted)); }
    /// <summary>O ícone de microfone cortado aparece só quando não está com o fone cortado (que já inclui o mudo).</summary>
    public bool ShowMuted => _muted && !_deafened;
    public bool Speaking { get => _speaking; set => Set(ref _speaking, value, nameof(Speaking)); }

    /// <summary>O volume desta pessoa só para você (1 = normal).</summary>
    public double Volume { get => _volume; set => Set(ref _volume, value, nameof(Volume), nameof(LocallyMuted), nameof(VolumeChanged), nameof(Hint)); }

    /// <summary>Silenciada só para você.</summary>
    public bool LocallyMuted => !_isMe && _volume <= 0.001;

    /// <summary>Volume diferente do normal (aparece um ícone).</summary>
    public bool VolumeChanged => !_isMe && _volume > 0.001 && Math.Abs(_volume - 1) > 0.005;

    /// <summary>A dica ao passar o mouse.</summary>
    public string Hint => _isMe ? "Você" : LocallyMuted ? $"{_name} · silenciado só para você (botão direito para mudar)"
        : VolumeChanged ? $"{_name} · volume {_volume * 100:0}% para você (botão direito para mudar)"
        : $"{_name} · botão direito para mudar o volume só para você";

    private bool _live;
    private bool _party;
    private string _time = string.Empty;

    /// <summary>(1.7.1) Transmitindo tela ou câmera (a etiqueta AO VIVO no canal de voz).</summary>
    public bool IsLive => _live;
    /// <summary>(1.7.1) Numa festa de música (o 🎵 no canal de voz).</summary>
    public bool IsParty => _party;
    /// <summary>(1.7.1) Há quanto tempo você está no canal (só na sua linha).</summary>
    public string TimeText { get => _time; set => Set(ref _time, value, nameof(TimeText)); }

    public void SetLive(bool live, bool party)
    {
        Set(ref _live, live, nameof(IsLive));
        Set(ref _party, party, nameof(IsParty));
    }

    public void Update(VoiceMemberState state)
    {
        Name = state.Name;
        IsMe = state.IsMe;
        Muted = state.Muted;
        Deafened = state.Deafened;
        if (state.Muted || state.Deafened) Speaking = false;
    }
}

/// <summary>Um canal de texto da sala, com a conversa dele.</summary>
public sealed class TextChannelRow(RoomChannel channel) : RoomRowBase
{
    private int _unread;
    private bool _selected;
    private bool _mine;
    private bool _serverRoom;
    private bool _onServer;
    private string? _owner;
    private string? _displayName;
    private string? _spaceName;

    public RoomChannel Channel { get; } = channel;
    public string Key { get; } = channel.Key;
    /// <summary>O nome do canal nos pacotes (num servidor por rede, o id).</summary>
    public string Name => Channel.Name;

    /// <summary>(1.5.0) O nome que aparece (num servidor por rede, o nome guardado no servidor; nas outras salas, o próprio nome).</summary>
    public string DisplayName { get => _displayName ?? Name; set => Set(ref _displayName, value, nameof(DisplayName), nameof(IsAnnouncements)); }

    /// <summary>(1.5.0) O nome do servidor por rede deste canal (null na sala da rede).</summary>
    public string? SpaceName { get => _spaceName; set => Set(ref _spaceName, value, nameof(SpaceName), nameof(Topic), nameof(CanEdit), nameof(CanDelete)); }
    public bool IsDefaultText => RoomChannels.IsDefaultText(Channel.Name);

    /// <summary>(1.7.1) Canal de anúncios/avisos com o 📢 no lugar do #, como na prévia.</summary>
    public bool IsAnnouncements => VoiceChannelRow.ContainsAny(DisplayName, "anúncio", "anuncio", "aviso", "novidade");
    public ObservableCollection<ChatRow> Messages { get; } = [];

    /// <summary>Está na lista de canais agora.</summary>
    internal bool Listed { get; set; }

    public int Unread { get => _unread; set => Set(ref _unread, Math.Max(0, value), nameof(Unread), nameof(HasUnread), nameof(UnreadText)); }
    public bool HasUnread => _unread > 0;
    public string UnreadText => _unread > 99 ? "99+" : _unread.ToString(CultureInfo.InvariantCulture);

    private ChannelNotifyMode _notify;

    /// <summary>(1.7.0) Como este canal avisa neste PC (todas, só menções ou silenciado).</summary>
    public ChannelNotifyMode NotifyMode { get => _notify; set => Set(ref _notify, value, nameof(NotifyMode), nameof(NotifyBadge), nameof(HasNotifyBadge), nameof(NotifyHint)); }

    /// <summary>O sinal ao lado do canal quando ele não avisa tudo: "@" (só menções) ou o sino cortado (silenciado).</summary>
    public string NotifyBadge => _notify switch { ChannelNotifyMode.MentionsOnly => "@", ChannelNotifyMode.Muted => "🔕", _ => string.Empty };
    public bool HasNotifyBadge => _notify != ChannelNotifyMode.All;
    public string NotifyHint => ChannelNotifications.Label(_notify);
    public bool IsSelected { get => _selected; set => Set(ref _selected, value, nameof(IsSelected)); }
    public bool IsMine { get => _mine; set => Set(ref _mine, value, nameof(IsMine), nameof(Topic), nameof(CanEdit)); }
    /// <summary>(1.4.1) A sala está no servidor ScreenFlow.</summary>
    public bool ServerRoom { get => _serverRoom; set => Set(ref _serverRoom, value, nameof(ServerRoom), nameof(Topic)); }
    /// <summary>(1.4.1) É um canal do servidor (qualquer pessoa nele muda o nome ou apaga).</summary>
    public bool OnServer { get => _onServer; set => Set(ref _onServer, value, nameof(OnServer), nameof(Topic), nameof(CanEdit)); }
    public string? Owner { get => _owner; set => Set(ref _owner, value, nameof(Owner), nameof(Topic)); }

    /// <summary>Dá para mudar o nome: um canal seu, qualquer canal do servidor ScreenFlow, ou (1.5.0) qualquer canal de um servidor por rede (o #geral também).</summary>
    public bool CanEdit => SpaceName is not null || (!Channel.IsDefault && (IsMine || OnServer));

    /// <summary>Dá para apagar (o #geral nunca).</summary>
    public bool CanDelete => !Channel.IsDefault && CanEdit;

    /// <summary>O assunto do canal, embaixo do nome na conversa.</summary>
    public string Topic => SpaceName is { } space
        ? Channel.IsDefault
            ? $"Conversa de todo mundo do servidor {space}. Só quem está nesta rede (com a chave dela) vê."
            : $"Canal do servidor {space}: fica guardado com todo mundo dele, e qualquer pessoa do servidor muda o nome ou apaga (botão direito no canal)."
        : Key switch
    {
        "geral" => ServerRoom
            ? "Conversa de todo mundo do servidor. Fica guardada nele, e quem ainda está numa versão antiga do ScreenFlow também vê este canal."
            : "Conversa de todo mundo da rede. Quem ainda está numa versão antiga do ScreenFlow também vê este canal.",
        _ => OnServer ? "Canal do servidor: fica guardado nele, e qualquer pessoa no servidor pode mudar o nome ou apagar (botão direito no canal)."
            : IsMine ? "Canal criado por você. Aparece para todo mundo da sala enquanto você estiver nela (botão direito no canal para mudar o nome ou apagar)."
            : Owner is { } owner ? $"Canal criado por {owner}."
            : ServerRoom ? "Este canal não está mais no servidor. A conversa fica aqui até você fechar o ScreenFlow."
            : "Canal criado por alguém da sala.",
    };
}

/// <summary>Um canal de voz da sala e quem está nele.</summary>
public sealed class VoiceChannelRow : RoomRowBase
{
    private bool _current;
    private bool _mine;
    private bool _onServer;
    private string? _owner;
    private string? _displayName;
    private string? _spaceName;

    public VoiceChannelRow(RoomChannel channel)
    {
        Channel = channel;
        Key = channel.Key;
        Members.CollectionChanged += OnMembersChanged;
    }

    public RoomChannel Channel { get; }
    public string Key { get; }
    /// <summary>O nome do canal nos pacotes (num servidor por rede, o id).</summary>
    public string Name => Channel.Name;

    /// <summary>(1.5.0) O nome que aparece.</summary>
    public string DisplayName { get => _displayName ?? Name; set => Set(ref _displayName, value, nameof(DisplayName), nameof(Hint), nameof(Glyph), nameof(IsStage)); }

    /// <summary>(1.5.0) O nome do servidor por rede deste canal (null na sala da rede).</summary>
    public string? SpaceName { get => _spaceName; set => Set(ref _spaceName, value, nameof(SpaceName), nameof(Hint), nameof(CanEdit), nameof(CanDelete)); }

    public ObservableCollection<VoiceMemberRow> Members { get; } = [];

    /// <summary>(1.7.1) O Palco (um fala, todos ouvem) tem o microfone no lugar do alto-falante, como na prévia.</summary>
    public bool IsStage => StageRules.IsStage(Name) || StageRules.IsStage(DisplayName);

    /// <summary>(1.7.1) O ícone do canal: Palco 🎙, música 🎵, afk 💤, os outros 🔊.</summary>
    public string Glyph => IsStage ? "\uE720"
        : ContainsAny(DisplayName, "músic", "music", "rádio", "radio", "festa") ? "\uE8D6"
        : ContainsAny(DisplayName, "afk", "ausente") ? "\uE708" : "\uE767";

    internal static bool ContainsAny(string text, params string[] parts)
        => parts.Any(p => text.Contains(p, StringComparison.CurrentCultureIgnoreCase));

    public bool HasMembers => Members.Count > 0;
    public string CountText => Members.Count == 0 ? string.Empty : Members.Count.ToString(CultureInfo.InvariantCulture);

    /// <summary>Você está neste canal.</summary>
    public bool IsCurrent
    {
        get => _current;
        set
        {
            if (_current == value) return;
            Set(ref _current, value, nameof(IsCurrent), nameof(Hint));
            if (value) StartClock(); else StopClock();
        }
    }

    // (1.7.0) Tempo conectado neste canal (h:mm:ss), mostrado ao lado do nome enquanto você está nele.
    private DateTime _since;
    private System.Windows.Threading.DispatcherTimer? _clock;

    /// <summary>O tempo desde que você entrou no canal; vazio quando você não está nele.</summary>
    public string TimeText => _current ? FormatElapsed(DateTime.UtcNow - _since) : string.Empty;

    public static string FormatElapsed(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}");
    }

    private void StartClock()
    {
        _since = DateTime.UtcNow;
        _clock ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick -= OnClockTick;
        _clock.Tick += OnClockTick;
        _clock.Start();
        Notify(nameof(TimeText));
    }

    private void StopClock()
    {
        _clock?.Stop();
        Notify(nameof(TimeText));
        foreach (var member in Members) member.TimeText = string.Empty;
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        Notify(nameof(TimeText));
        // (1.7.1) O seu tempo também aparece na sua linha, como na prévia.
        foreach (var member in Members) member.TimeText = member.IsMe ? TimeText : string.Empty;
    }

    public bool IsMine { get => _mine; set => Set(ref _mine, value, nameof(IsMine), nameof(Hint), nameof(CanEdit)); }
    /// <summary>(1.4.1) É um canal do servidor (qualquer pessoa nele muda o nome ou apaga).</summary>
    public bool OnServer { get => _onServer; set => Set(ref _onServer, value, nameof(OnServer), nameof(Hint), nameof(CanEdit)); }
    public string? Owner { get => _owner; set => Set(ref _owner, value, nameof(Owner), nameof(Hint)); }

    /// <summary>Dá para mudar o nome: um canal seu, do servidor ScreenFlow ou (1.5.0) de um servidor por rede (a Geral também).</summary>
    public bool CanEdit => SpaceName is not null || (!Channel.IsDefault && (IsMine || OnServer));

    /// <summary>Dá para apagar (a Geral nunca).</summary>
    public bool CanDelete => !Channel.IsDefault && CanEdit;

    /// <summary>A dica ao passar o mouse: o que o clique faz.</summary>
    public string Hint
    {
        get
        {
            var action = IsCurrent ? "Você está neste canal" : Members.Count switch
            {
                0 => $"Entrar no canal {DisplayName}",
                1 => $"Entrar no canal {DisplayName} (1 pessoa)",
                var n => $"Entrar no canal {DisplayName} ({n} pessoas)",
            };
            if (SpaceName is { } space) return $"{action} · servidor {space}";
            return Channel.IsDefault ? action : OnServer ? $"{action} · canal do servidor" : IsMine ? $"{action} · criado por você"
                : Owner is { } owner ? $"{action} · criado por {owner}" : action;
        }
    }

    private void OnMembersChanged(object? sender, NotifyCollectionChangedEventArgs e) => Notify(nameof(HasMembers), nameof(CountText), nameof(Hint));
}

public enum ChatImageState { None, Loading, Ready, Failed }

/// <summary>Uma mensagem do chat da rede.</summary>
public sealed class ChatRow : RoomRowBase
{
    /// <summary>A caixa da imagem na conversa (a imagem diminui para caber, sem mudar o formato).</summary>
    public const double PictureMaxWidth = 340;
    public const double PictureMaxHeight = 280;
    /// <summary>Largura em pixels com que a imagem é aberta para mostrar (nítida até 150% de escala, sem gastar memória à toa).</summary>
    public const int PictureDecodeWidth = 720;

    private bool _showHeader = true;
    private ImageSource? _photo;
    private ImageSource? _picture;
    private ChatImageState _imageState;
    private DirectState? _delivery;
    private bool _showDelivery;

    public ChatRow(RoomChatMessage message, bool isMine, bool fromArchive = false)
    {
        Message = message;
        AuthorId = message.AuthorId;
        MessageId = message.MessageId;
        Author = message.AuthorName;
        Text = message.Caption;
        Image = message.Image;
        Time = message.Time;
        ChannelName = message.ChannelName;
        IsMine = isMine;
        FromArchive = fromArchive;
        Avatar = AvatarColors.For(message.AuthorId);
        _imageState = Image is null ? ChatImageState.None : ChatImageState.Loading;
        // (1.5.0) Arquivo anexado: o cartão é o mesmo para todas as mensagens com o mesmo arquivo.
        if (message.File is { IsValid: true } file) Transfer = AppServices.Files.ItemFor(file, message.AuthorId, message.AuthorName, isMine);
        if (Image is { } image)
        {
            var scale = Math.Min(1, Math.Min(PictureMaxWidth / Math.Max(1, image.Width), PictureMaxHeight / Math.Max(1, image.Height)));
            PictureWidth = Math.Max(48, Math.Round(image.Width * scale));
            PictureHeight = Math.Max(48, Math.Round(image.Height * scale));
        }
    }

    /// <summary>A mensagem como chegou (para guardar na pasta do chat).</summary>
    public RoomChatMessage Message { get; }
    public Guid AuthorId { get; }
    public ulong MessageId { get; }
    public string Author { get; }
    public string Initial => AvatarColors.Initial(Author);
    // (1.7.1) Só o nome, como na prévia (o seu aparece na cor de destaque ou na do seu cargo).
    public string AuthorText => Author;
    /// <summary>O texto (a legenda, quando tem imagem; vazio quando a imagem foi sozinha).</summary>
    public string Text { get; }
    public bool HasText => Text.Length > 0;
    public DateTimeOffset Time { get; }
    /// <summary>O canal de texto da mensagem ("geral" nas das versões antigas). Num servidor por rede, o id do canal.</summary>
    public string ChannelName { get; internal set; }

    /// <summary>(1.5.0) O nome que aparece do canal (para os avisos).</summary>
    public string ChannelDisplay { get; internal set; } = string.Empty;

    /// <summary>(1.5.0) O servidor por rede da mensagem (null: a sala da rede).</summary>
    public Guid? ServerId { get; init; }

    /// <summary>(1.5.0) O nome do servidor por rede da mensagem (null: a sala da rede).</summary>
    public string? ServerName { get; init; }
    public bool IsMine { get; }
    /// <summary>Veio da pasta do chat guardado (a imagem, se faltar, é buscada lá).</summary>
    public bool FromArchive { get; }
    public AvatarColors Avatar { get; }
    public ImageSource? Photo { get => _photo; set => Set(ref _photo, value, nameof(Photo)); }

    public ChatImage? Image { get; }
    public bool HasImage => Image is not null;

    /// <summary>(1.5.0) O cartão do arquivo anexado (null sem arquivo). A imagem, quando tem, é a prévia dele.</summary>
    public FileTransferItem? Transfer { get; }
    public bool HasFile => Transfer is not null;

    private VoiceNoteItem? _voicePlayer;

    /// <summary>
    /// (1.5.0) O player da mensagem de voz (null sem mensagem de voz). Criado na primeira vez que a tela pede, quando o
    /// servidor e a conversa da mensagem já estão preenchidos.
    /// </summary>
    public VoiceNoteItem? VoicePlayer => Message.Voice is { IsValid: true } voice
        ? _voicePlayer ??= AppServices.VoiceNotes.ItemFor(voice, AuthorId, IsMine, DirectPeer, ServerId)
        : null;

    public bool HasVoice => Message.Voice is { IsValid: true };

    // ───────────── (1.7.0) Reações, fixadas e menções ─────────────

    private bool _pinned;

    /// <summary>As reações com emoji que a mensagem recebeu (só nas mensagens dos canais).</summary>
    public ObservableCollection<ReactionChip> Reactions { get; } = [];

    public bool HasReactions => Reactions.Count > 0;

    /// <summary>Dá para reagir e fixar: só nas mensagens dos canais (as das conversas privadas não).</summary>
    public bool CanReact => DirectPeer is null;

    /// <summary>O começo do texto, para as listas de busca, fixadas e respostas.</summary>
    public string Snippet
    {
        get
        {
            var text = Text.Length > 0 ? string.Join(' ', Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "Imagem, arquivo ou figurinha";
            return text.Length > 110 ? text[..110] + "…" : text;
        }
    }

    private bool _sharedPin;

    /// <summary>A mensagem está fixada: por você (só neste PC) ou, por enquete, para todo mundo do servidor.</summary>
    public bool IsPinned { get => _pinned || _sharedPin; set { if (_pinned != value) { _pinned = value; Notify(nameof(IsPinned), nameof(IsPinnedByMe)); } } }

    /// <summary>Você fixou esta mensagem (só neste PC): é o que "Soltar" desfaz.</summary>
    public bool IsPinnedByMe => _pinned;

    /// <summary>(1.8.3) Uma enquete fixou esta mensagem para todo mundo (some sozinha no fim do prazo).</summary>
    public bool IsPinnedForAll { get => _sharedPin; set { if (_sharedPin != value) { _sharedPin = value; Notify(nameof(IsPinnedForAll), nameof(IsPinned)); } } }

    /// <summary>A mensagem chama você com @ (ou todos).</summary>
    public bool MentionsMe { get; init; }

    /// <summary>Troca as reações mostradas pelas de agora.</summary>
    internal void SetReactions(IReadOnlyList<(int Emoji, int Count, bool Mine)> now)
    {
        _lastReactions = now;
        Reactions.Clear();
        foreach (var (emoji, count, mine) in now) Reactions.Add(new ReactionChip(emoji, count, mine, Emojis));
        Notify(nameof(HasReactions));
    }

    // ───────────── (1.6.0) Resposta, links e convite ─────────────

    private IReadOnlyList<ChatTextPart>? _parts;
    private string? _body;
    private (string Code, SpaceInvite Invite)? _invite;
    private bool _inviteLooked;

    /// <summary>A mensagem que esta responde (null se não responde nenhuma).</summary>
    public ChatReply? Reply => Message.Reply is { IsValid: true } reply ? reply : null;
    public bool HasReply => Reply is not null;
    public string ReplyAuthor => Reply?.AuthorName ?? string.Empty;
    public string ReplySnippet => Reply is { Snippet.Length: > 0 } reply ? reply.Snippet : "Mensagem sem texto";

    /// <summary>O convite de servidor que está no texto (null se não tem). Aparece como cartão com o botão "Entrar no servidor".</summary>
    public (string Code, SpaceInvite Invite)? Invite
    {
        get
        {
            if (_inviteLooked) return _invite;
            _inviteLooked = true;
            // Só nas conversas dos canais: o convite que alguém te manda no privado também vale, mas o botão é o mesmo.
            if (ChatInvites.TryFind(Text, out var code, out var invite)) _invite = (code, invite);
            return _invite;
        }
    }

    public bool HasInvite => Invite is not null;
    public string InviteName => Invite?.Invite.Name is { Length: > 0 } name ? name : "um servidor";
    public string InviteTitle => $"Convite para entrar em {InviteName}";

    /// <summary>O texto que aparece: sem o código do convite (que vira o cartão).</summary>
    public string BodyText => _body ??= Invite is { } found
        ? string.Join(' ', Text.Replace(found.Code, string.Empty, StringComparison.Ordinal).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        : Text;

    public bool HasBody => BodyText.Length > 0;

    /// <summary>O texto em pedaços, com os links separados (só http e https).</summary>
    public IReadOnlyList<ChatTextPart> TextParts => _parts ??= WithEmojis(ChatLinks.Split(BodyText));

    /// <summary>(1.7.0) De onde vêm os emojis do servidor (null: nenhum, como no privado e na sala da rede).</summary>
    internal IEmojiSource? Emojis { get; init; }

    private IReadOnlyList<ChatTextPart> WithEmojis(IReadOnlyList<ChatTextPart> parts)
    {
        if (Emojis is not { } source || !BodyText.Contains(':', StringComparison.Ordinal)) return parts;
        var result = new List<ChatTextPart>(parts.Count + 4);
        foreach (var part in parts)
        {
            if (part.IsLink) { result.Add(part); continue; }
            foreach (var (text, emoji) in SpaceEmojis.Split(part.Text, source.EmojiNamed)) result.Add(new ChatTextPart(text, null, emoji));
        }
        return result;
    }

    /// <summary>(1.7.0) Os emojis do servidor mudaram ou uma imagem chegou: o texto e as reações se refazem.</summary>
    internal void RefreshEmojis()
    {
        if (Emojis is null) return;
        if (BodyText.Contains(':', StringComparison.Ordinal))
        {
            _parts = null;
            Notify(nameof(TextParts), nameof(HasPlainBody), nameof(HasLinkBody));
        }
        if (Reactions.Count > 0) SetReactions(_lastReactions);
    }

    private IReadOnlyList<(int Emoji, int Count, bool Mine)> _lastReactions = [];

    /// <summary>(1.6.3) O primeiro link da mensagem que tem player embutido (YouTube, Instagram, TikTok, Google...); null se não houver.</summary>
    public EmbedInfo? Embed
    {
        get
        {
            if (_embedLooked) return _embed;
            _embedLooked = true;
            foreach (var part in TextParts)
                if (part.Url is not null && EmbedLinks.TryResolve(part.Url, out var info)) { _embed = info; break; }
            return _embed;
        }
    }

    private EmbedInfo? _embed;
    private bool _embedLooked;

    public bool HasEmbed => Embed is not null;

    private EmbedInfo? _playingEmbed;

    /// <summary>(1.6.4) O player que está tocando dentro desta mensagem (null: só o cartão "Assistir aqui").</summary>
    public EmbedInfo? PlayingEmbed => _playingEmbed;

    public bool IsEmbedPlaying => _playingEmbed is not null;
    public bool ShowEmbedCard => HasEmbed && _playingEmbed is null;

    /// <summary>Tamanho do mini player: horizontal para vídeos comuns, vertical para Instagram e TikTok.</summary>
    public double EmbedPlayerWidth => Embed?.Provider switch { "TikTok" => 325, "Instagram" => 380, _ => 460 };
    public double EmbedPlayerHeight => Embed?.Provider switch { "TikTok" => 580, "Instagram" => 520, "Google Drive" or "Google Docs" => 320, _ => 259 };

    /// <summary>Começa a tocar aqui na mensagem (só depois do clique de quem quer assistir).</summary>
    public void PlayEmbed()
    {
        if (Embed is not { } embed) return;
        _playingEmbed = embed;
        Notify(nameof(PlayingEmbed), nameof(IsEmbedPlaying), nameof(ShowEmbedCard));
    }

    /// <summary>Volta ao cartão (o player fecha e o som para).</summary>
    public void StopEmbed()
    {
        if (_playingEmbed is null) return;
        _playingEmbed = null;
        Notify(nameof(PlayingEmbed), nameof(IsEmbedPlaying), nameof(ShowEmbedCard));
    }
    public string EmbedTitle => Embed?.Title ?? string.Empty;
    public string EmbedHint => Embed is { } e ? $"{e.Provider} · toque para assistir aqui, sem sair do ScreenFlow" : string.Empty;

    private bool HasLinks => TextParts.Any(part => part.IsLink || part.IsEmoji);

    /// <summary>Texto comum (selecionável).</summary>
    public bool HasPlainBody => HasBody && !HasLinks;

    /// <summary>Texto com links clicáveis.</summary>
    public bool HasLinkBody => HasBody && HasLinks;

    private StickerItem? _stickerPlayer;

    /// <summary>
    /// (1.5.0) A figurinha da mensagem (null sem figurinha). Criada na primeira vez que a tela pede: pede o arquivo se
    /// faltar e, numa mensagem que acabou de chegar, toca o som sozinha se você ligou isso nas Configurações.
    /// </summary>
    public StickerItem? StickerPlayer => Message.Sticker is { IsValid: true } sticker
        ? _stickerPlayer ??= AppServices.Stickers.ItemFor(sticker, AuthorId, IsMine, DirectPeer, ServerId, live: IsFresh)
        : null;

    public bool HasSticker => Message.Sticker is { IsValid: true };

    /// <summary>Chegou agora (não veio do histórico nem da pasta do chat).</summary>
    private bool IsFresh => !FromArchive && !Message.History && (DateTimeOffset.Now - Time).Duration() < TimeSpan.FromSeconds(20);

    /// <summary>A prévia é de um vídeo (mostra o botão de tocar e a duração por cima).</summary>
    public bool IsVideoPreview => HasImage && Transfer is { IsVideo: true };
    public string VideoDuration => Transfer is { File.Duration: > 0 } item ? FileTransferItem.DurationText(item.File.Duration) : string.Empty;
    public double PictureWidth { get; }
    public double PictureHeight { get; }
    public ImageSource? Picture { get => _picture; set => Set(ref _picture, value, nameof(Picture)); }

    public ChatImageState ImageState
    {
        get => _imageState;
        set => Set(ref _imageState, value, nameof(ImageState), nameof(ImageLoading), nameof(ImageFailed));
    }

    public bool ImageLoading => _imageState == ChatImageState.Loading;
    public bool ImageFailed => _imageState == ChatImageState.Failed;

    /// <summary>"1920 × 1080 · 320 KB" (na dica da imagem).</summary>
    public string ImageInfo => Image is { } image ? $"{image.Width} × {image.Height} · {image.Size / 1024.0:0} KB" : string.Empty;

    /// <summary>"20:05" hoje; "24/11 20:05" em outro dia.</summary>
    public string TimeText
    {
        get
        {
            var local = Time.ToLocalTime();
            return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("dd/MM HH:mm");
        }
    }

    public string FullTimeText => Time.ToLocalTime().ToString("dddd, dd/MM/yyyy 'às' HH:mm", CultureInfo.GetCultureInfo("pt-BR"));

    /// <summary>Primeira de um grupo: mostra foto, nome e hora.</summary>
    public bool ShowHeader { get => _showHeader; set => Set(ref _showHeader, value, nameof(ShowHeader)); }

    private bool _showDay;
    private string? _roleTag;
    private Brush? _nameBrush;

    /// <summary>(1.7.1) Primeira mensagem do dia: a linha "3 de dezembro de 2026" aparece em cima, como na prévia.</summary>
    public bool ShowDay { get => _showDay; set => Set(ref _showDay, value, nameof(ShowDay)); }

    public string DayText => Time.ToLocalTime().ToString("d 'de' MMMM 'de' yyyy", CultureInfo.GetCultureInfo("pt-BR"));

    /// <summary>(1.7.1) O cargo ao lado do nome (DONO, ADMIN...), null sem cargo.</summary>
    public string? RoleTag { get => _roleTag; set => Set(ref _roleTag, value, nameof(RoleTag), nameof(HasRoleTag)); }
    public bool HasRoleTag => !string.IsNullOrEmpty(_roleTag);

    /// <summary>(1.7.1) A cor do nome (a do cargo; o dono em âmbar), null para a cor normal.</summary>
    public Brush? NameBrush { get => _nameBrush; set => Set(ref _nameBrush, value, nameof(NameBrush), nameof(HasNameBrush)); }
    public bool HasNameBrush => _nameBrush is not null;

    // ───────────── Mensagens diretas (1.5.0) ─────────────

    /// <summary>A conversa privada da mensagem (null: mensagem de um canal).</summary>
    public Guid? DirectPeer { get; init; }

    /// <summary>A chave da imagem de uma mensagem privada (a imagem fica guardada e circula cifrada).</summary>
    public byte[]? ImageKey { get; init; }

    /// <summary>Como está uma mensagem privada sua (null nas dos outros e nas dos canais).</summary>
    public DirectState? Delivery
    {
        get => _delivery;
        set => Set(ref _delivery, value, nameof(Delivery), nameof(DeliveryText), nameof(DeliveryGlyph), nameof(DeliveryHint));
    }

    /// <summary>Mostra o estado embaixo da mensagem (as que ainda não chegaram e a última entregue).</summary>
    public bool ShowDelivery { get => _showDelivery; set => Set(ref _showDelivery, value, nameof(ShowDelivery)); }

    public string DeliveryText => _delivery switch
    {
        DirectState.Pending => "Esperando a pessoa aparecer",
        DirectState.Sent => "Enviada",
        DirectState.Delivered => "Entregue",
        _ => string.Empty,
    };

    public string DeliveryGlyph => _delivery switch
    {
        DirectState.Pending => "\uE823",
        DirectState.Sent => "\uE73E",
        DirectState.Delivered => "\uE930",
        _ => string.Empty,
    };

    public string DeliveryHint => _delivery switch
    {
        DirectState.Pending => "A pessoa não está em nenhuma sala ou servidor agora: a mensagem fica guardada e vai sozinha quando ela aparecer.",
        DirectState.Sent => "Saiu deste PC; falta a outra pessoa confirmar que recebeu.",
        DirectState.Delivered => "A outra pessoa recebeu.",
        _ => string.Empty,
    };

    /// <summary>Os bytes da imagem para mostrar ou salvar (numa mensagem privada, já abertos). Null se ainda não chegou.</summary>
    public byte[]? ImageData()
    {
        if (Image is not { } image || AppServices.Blobs.Get(image.Id) is not { } data) return null;
        return ImageKey is { } key ? DirectCrypto.OpenBlob(data, key) : data;
    }
}

/// <summary>(1.5.0) Como está a conexão de um servidor.</summary>
public enum ServerConnection { Online, Searching, NoNetwork, Disconnected, NeedsKey, Failed }

/// <summary>
/// (1.5.0) Um servidor na lista à esquerda do chat, como no Discord: a inicial (ou o ícone da sala da rede), as
/// mensagens não lidas, a bolinha da conexão e quantas pessoas estão nele.
/// </summary>
public sealed class ServerRailRow(RoomServer server) : RoomRowBase
{
    private static readonly AvatarColors[] SpaceColors =
    [
        AvatarColors.For(new Guid("00000000-0000-0000-0000-000000000006")),
        AvatarColors.For(new Guid("00000000-0000-0000-0000-000000000001")),
        AvatarColors.For(new Guid("00000000-0000-0000-0000-000000000002")),
        AvatarColors.For(new Guid("00000000-0000-0000-0000-000000000003")),
        AvatarColors.For(new Guid("00000000-0000-0000-0000-000000000004")),
        AvatarColors.For(new Guid("00000000-0000-0000-0000-000000000005")),
    ];

    private string _name = string.Empty;
    private int _unread;
    private bool _selected;
    private bool _inVoice;
    private ServerConnection _connection;
    private int _online;

    public RoomServer Server { get; } = server;
    public bool IsSpace => Server.IsSpace;
    public bool IsNetworkRoom => !Server.IsSpace;

    private bool _onRail = true;

    /// <summary>
    /// Aparece na lista de servidores. A sala da rede some dela assim que existe um servidor de verdade (ela só continua
    /// ali quando não há outro lugar para ir).
    /// </summary>
    public bool OnRail { get => _onRail; internal set => Set(ref _onRail, value, nameof(OnRail)); }

    public string Name { get => _name; private set => Set(ref _name, value, nameof(Name), nameof(Initials), nameof(Hint)); }

    /// <summary>Até duas letras do nome ("Amigos do CS" vira "AC").</summary>
    public string Initials
    {
        get
        {
            var words = _name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetterOrDigit(w[0])).ToList();
            if (words.Count == 0) return AvatarColors.Initial(_name);
            var first = char.ToUpperInvariant(words[0][0]).ToString();
            return words.Count > 1 ? first + char.ToUpperInvariant(words[1][0]) : first;
        }
    }

    public AvatarColors Colors => SpaceColors[Math.Abs(Server.Space?.Color ?? 0) % SpaceColors.Length];

    /// <summary>(1.7.1) O selo da rede no ícone, como na prévia: "RD" (Radmin), "TS" (Tailscale), "LAN" (outra rede).</summary>
    public string NetworkBadge => NetworkLabel switch { "RADMIN" => "RD", "TAILSCALE" => "TS", "REDE LOCAL" => "LAN", _ => string.Empty };

    /// <summary>(1.7.1) O selo da rede no cabeçalho dos canais: RADMIN, TAILSCALE ou REDE LOCAL (vazio na sala da rede).</summary>
    public string NetworkLabel => NetworkLabelOf(Server);

    public bool HasNetworkBadge => NetworkBadge.Length > 0;
    public bool IsTailscale => NetworkLabel == "TAILSCALE";

    /// <summary>
    /// Qual rede o servidor usa: o adaptador escolhido. (1.7.3) No automático (null) e em "todas" ("*"), a que está
    /// valendo agora: o Tailscale quando ele está ligado, senão o Radmin VPN.
    /// </summary>
    public static string NetworkLabelOf(RoomServer server)
    {
        if (server.Space is not { } space) return string.Empty;
        var adapter = space.Adapter;
        if (adapter is null or "*")
        {
            if (AppServices.DemoMode) return "RADMIN";
            try { return RoomServer.SpaceAdapters(null).FirstOrDefault()?.IsTailscale == true ? "TAILSCALE" : "RADMIN"; }
            catch (Exception) { return "RADMIN"; }
        }
        if (adapter.Contains("tailscale", StringComparison.OrdinalIgnoreCase)) return "TAILSCALE";
        if (adapter.Contains("radmin", StringComparison.OrdinalIgnoreCase)) return "RADMIN";
        return "REDE LOCAL";
    }

    /// <summary>(1.6.0) A foto do servidor (a mesma para todos), ou null para mostrar as iniciais.</summary>
    public System.Windows.Media.ImageSource? Photo => Server.Icon;
    public bool HasPhoto => Server.Icon is not null;
    public int Unread { get => _unread; private set => Set(ref _unread, value, nameof(Unread), nameof(HasUnread), nameof(UnreadText), nameof(Hint)); }
    public bool HasUnread => _unread > 0;
    public string UnreadText => _unread > 99 ? "99+" : _unread.ToString(CultureInfo.InvariantCulture);
    public bool IsSelected { get => _selected; set => Set(ref _selected, value, nameof(IsSelected)); }

    /// <summary>Você está na voz deste servidor.</summary>
    public bool InVoice { get => _inVoice; private set => Set(ref _inVoice, value, nameof(InVoice), nameof(Hint)); }

    public ServerConnection Connection
    {
        get => _connection;
        private set => Set(ref _connection, value, nameof(Connection), nameof(IsOnline), nameof(IsSearching), nameof(IsOffline), nameof(Hint), nameof(StatusText));
    }

    public bool IsOnline => _connection == ServerConnection.Online;
    public bool IsSearching => _connection == ServerConnection.Searching;
    public bool IsOffline => _connection is ServerConnection.Disconnected or ServerConnection.NoNetwork or ServerConnection.NeedsKey or ServerConnection.Failed;
    public int Online { get => _online; private set => Set(ref _online, value, nameof(Online), nameof(Hint), nameof(StatusText)); }

    /// <summary>"3 online", "Procurando quem está na rede…", "Desconectado"…</summary>
    public string StatusText => _connection switch
    {
        ServerConnection.Online => _online == 1 ? "1 online" : $"{_online} online",
        ServerConnection.Searching => "Só você por enquanto (procurando quem está na rede)",
        ServerConnection.NoNetwork => Server.Space?.Adapter is null ? "O Radmin VPN está desligado neste PC" : "O adaptador escolhido está desligado",
        ServerConnection.Disconnected => "Desconectado",
        ServerConnection.NeedsKey => "Precisa da senha da rede de novo",
        _ => "Não abriu",
    };

    public string Hint
    {
        get
        {
            var line = $"{_name} · {StatusText}";
            if (_inVoice) line += " · você está na voz";
            if (_unread > 0) line += _unread == 1 ? " · 1 mensagem nova" : $" · {_unread} mensagens novas";
            return line;
        }
    }

    public void Update()
    {
        Name = Server.DisplayName;
        Unread = Server.Unread;
        InVoice = Server.InVoice;
        Connection = Server.Connection;
        Online = Server.OnlineCount;
        Notify(nameof(Colors));
        Notify(nameof(Photo));
        Notify(nameof(HasPhoto));
        Notify(nameof(NetworkBadge), nameof(NetworkLabel), nameof(HasNetworkBadge), nameof(IsTailscale));
    }
}

/// <summary>(1.6.0) Uma enquete de expulsão que aparece no chat do servidor.</summary>
public sealed class PollRow : RoomRowBase
{
    private int _yes;
    private int _no;
    private bool _open = true;
    private bool _canVote;
    private string _status = string.Empty;

    public PollRow(KickPoll poll, string targetName)
    {
        Poll = poll;
        TargetName = targetName;
    }

    public KickPoll Poll { get; }
    public Guid Id => Poll.Id;
    public Guid Target => Poll.Target;
    public string TargetName { get; }
    public string Title => $"Expulsar {TargetName} do servidor?";

    public int Yes { get => _yes; private set => Set(ref _yes, value, nameof(Yes), nameof(Summary)); }
    public int No { get => _no; private set => Set(ref _no, value, nameof(No), nameof(Summary)); }
    public bool IsOpen { get => _open; private set => Set(ref _open, value, nameof(IsOpen)); }
    public bool CanVote { get => _canVote; private set => Set(ref _canVote, value, nameof(CanVote)); }
    public string Status { get => _status; private set => Set(ref _status, value, nameof(Status), nameof(HasStatus)); }
    public bool HasStatus => _status.Length > 0;

    /// <summary>"2 de 3 votos para expulsar · 0 contra".</summary>
    public string Summary => $"{Yes} de {Poll.Required} votos para expulsar · {No} contra";

    public void Refresh(Guid self, bool canVote, DateTimeOffset now)
    {
        Yes = Poll.Yes;
        No = Poll.No;
        IsOpen = Poll.IsOpen(now);
        CanVote = IsOpen && canVote && !Poll.HasVoted(self);
        Status = Poll.Resolved ? $"{TargetName} foi expulso por {KickPolls.Duration.TotalHours:0} hora." : IsOpen ? string.Empty : "A enquete acabou sem votos suficientes.";
    }
}

/// <summary>(1.8.3) Uma enquete de administração na tela: o que pergunta, o placar em pontos e o tempo que falta.</summary>
public sealed class AdminPollRow : RoomRowBase
{
    private int _yes;
    private bool _open = true;
    private bool _canVote;
    private string _status = string.Empty;
    private string _summary = string.Empty;

    public AdminPollRow(AdminPoll poll, string targetName, string initiatorName, string detail = "")
    {
        Poll = poll;
        TargetName = targetName;
        InitiatorName = initiatorName;
        Detail = detail;
    }

    /// <summary>(1.8.3) O que a ação mexe além da pessoa: o canal, o nome novo, o cargo ou um pedaço da mensagem.</summary>
    public string Detail { get; }

    public AdminPoll Poll { get; }
    public Guid Id => Poll.Id;
    public string TargetName { get; }
    public string InitiatorName { get; }

    /// <summary>"Silenciar a voz de Ana por 5 min?"</summary>
    public string Title
    {
        get
        {
            var spec = Poll.Spec;
            var subject = spec.Action switch
            {
                AdminAction.ClearChat or AdminAction.LockChannel => $"#{Detail}",
                AdminAction.RenameServer => $"\"{Detail}\"",
                AdminAction.GiveRole => $"{Detail} a {TargetName}",
                AdminAction.PinMessage => $"{TargetName}{(Detail.Length > 0 ? $": \"{Detail}\"" : string.Empty)}",
                _ => TargetName,
            };
            var what = $"{AdminPolls.Title(spec.Action)} {subject}";
            return AdminPolls.NeedsDuration(spec.Action) ? $"{what} por {FormatDuration(spec.Duration)}?" : $"{what}?";
        }
    }

    public string Subtitle => $"Aberta por {InitiatorName}";
    public bool IsOpen { get => _open; private set => Set(ref _open, value, nameof(IsOpen)); }
    public bool CanVote { get => _canVote; private set => Set(ref _canVote, value, nameof(CanVote)); }
    public string Status { get => _status; private set => Set(ref _status, value, nameof(Status), nameof(HasStatus)); }
    public bool HasStatus => _status.Length > 0;
    public string Summary { get => _summary; private set => Set(ref _summary, value, nameof(Summary)); }
    public int YesPoints { get => _yes; private set => Set(ref _yes, value, nameof(YesPoints)); }

    /// <summary>"1 min", "5 min", "1 hora", "24 horas".</summary>
    public static string FormatDuration(TimeSpan duration)
        => duration.TotalHours >= 2 ? $"{duration.TotalHours:0} horas" : duration.TotalMinutes >= 60 ? "1 hora" : $"{duration.TotalMinutes:0} min";

    public void Refresh(Guid self, bool canVote, DateTimeOffset now)
    {
        YesPoints = Poll.YesPoints;
        var outcome = Poll.OutcomeAt(now);
        IsOpen = outcome == AdminPollOutcome.Open;
        CanVote = IsOpen && canVote && !Poll.HasVoted(self);
        var left = Math.Max(0, (int)Math.Ceiling((Poll.Deadline - now).TotalSeconds));
        var need = Poll.TotalPoints / 2 + 1;
        Summary = $"Sim: {Poll.YesPoints} de {Poll.TotalPoints} pontos (precisa de {need}; o dono vale 2){(IsOpen ? $" · {left} s" : string.Empty)}";
        Status = Poll.Resolved ? "Aprovada: já vale para todo mundo."
            : outcome == AdminPollOutcome.Passed ? "Aprovada pela maioria dos pontos. Quem abriu está assinando."
            : outcome == AdminPollOutcome.Rejected ? "Não tem como passar."
            : outcome == AdminPollOutcome.Expired ? "Acabou sem pontos suficientes. Nada mudou."
            : string.Empty;
    }
}

/// <summary>(1.7.1) O título de um grupo na lista de membros (DONO — 1, ADMIN — 2, MEMBRO — 3, OFFLINE — 2).</summary>
public sealed record MemberHeader(string Text);

/// <summary>
/// (1.7.1) Uma pessoa na lista de membros, agrupada pelo cargo mais alto como na prévia: a cor do nome é a do cargo (o
/// dono em âmbar com a coroa), e quem já passou pelo servidor mas está fora aparece apagado em OFFLINE.
/// </summary>
public sealed record MemberItem(Guid Id, string Name, AvatarColors Colors, ImageSource? Photo, UserStatus? Status, string Subtitle, bool SubtitleAccent,
    Brush? NameBrush, bool Crown, bool Offline, bool IsSelf, RoomPersonRow? Person, string? Role)
{
    public string Initial => AvatarColors.Initial(Name);
    public bool HasNameBrush => NameBrush is not null;
    public bool HasSubtitle => Subtitle.Length > 0;
    public bool CanMessage => Person is { CanMessage: true };
    public string Display => Crown ? $"{Name} 👑" : Name;
}
