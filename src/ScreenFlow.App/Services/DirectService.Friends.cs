using System.Collections.ObjectModel;
using System.Net;
using System.Windows.Media;
using ScreenFlow.Core;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.7.0) Amigos: a lista de quem você adicionou, os pedidos que chegam e os que você mandou. Os pedidos viajam pelo
/// mesmo canal cifrado das mensagens diretas (<see cref="DirectChat"/>), então só quem tem a chave guardada da pessoa
/// consegue pedir em nome dela, e há limite de pedidos esperando.
/// </summary>
public sealed partial class DirectService
{
    /// <summary>Todo mundo que tem alguma relação de amizade com você: amigos, pedidos recebidos e enviados e bloqueados.</summary>
    public ObservableCollection<FriendRow> Friends { get; } = [];

    /// <summary>A lista de amigos mudou (alguém entrou, saiu, ficou online ou mudou o que está fazendo).</summary>
    public event Action? FriendsChanged;

    /// <summary>Chegou um pedido de amizade (para o aviso).</summary>
    public event Action<FriendRow>? FriendRequestArrived;

    /// <summary>(1.7.9) Alguém aceitou o seu pedido de amizade (para o aviso).</summary>
    public event Action<FriendRow>? FriendAccepted;

    /// <summary>Pedidos de amizade esperando a sua resposta.</summary>
    public int PendingRequests => Friends.Count(f => f.State == FriendState.Incoming);

    private static bool IsRequestOnly(DirectContact contact)
        => contact.FromRequest && contact.LastPreview is null && contact.Friend != FriendState.Friends;

    private void OnFriendRequest(Guid peer)
    {
        SyncFriend(peer);
        if (Friends.FirstOrDefault(f => f.Id == peer) is { } row) FriendRequestArrived?.Invoke(row);
    }

    private void OnFriendChangedByPeer(Guid peer, FriendState was, FriendState now)
    {
        // O pedido que esperava a sua resposta deixou de esperar (a pessoa desistiu): o aviso dele perde o sentido.
        if (was == FriendState.Incoming && now != FriendState.Incoming) Notifications.Remove(FriendRequestNoticeId(peer));
        if (was == FriendState.Outgoing && now == FriendState.Friends)
        {
            SyncFriend(peer);
            if (Friends.FirstOrDefault(f => f.Id == peer) is { } row) FriendAccepted?.Invoke(row);
        }
    }

    /// <summary>O id do aviso do pedido de amizade de alguém na central de notificações.</summary>
    public static string FriendRequestNoticeId(Guid peer) => $"friend-req:{peer:N}";

    private void SyncFriends()
    {
        if (_chat is not { } chat) return;
        var wanted = chat.Store.Contacts.Where(c => c.Friend != FriendState.None).ToList();
        foreach (var gone in Friends.Where(f => wanted.All(c => c.Id != f.Id)).ToList()) Friends.Remove(gone);
        foreach (var contact in wanted) SyncFriend(contact.Id, notify: false);
        FriendsChanged?.Invoke();
    }

    private void SyncFriend(Guid peer, bool notify = true)
    {
        if (_chat is not { } chat) return;
        var contact = chat.Store.Find(peer);
        var row = Friends.FirstOrDefault(f => f.Id == peer);
        if (contact is null || contact.Friend == FriendState.None)
        {
            if (row is null) return;
            Friends.Remove(row);
            if (notify) FriendsChanged?.Invoke();
            return;
        }
        if (row is null)
        {
            row = new FriendRow(peer);
            Friends.Add(row);
        }
        row.Name = contact.Name.Length > 0 ? contact.Name : "Alguém";
        row.Photo ??= AppServices.Room.PhotoFor(contact.Avatar ?? AppServices.Room.AvatarOf(peer));
        // (1.7.9) Você aceitou, recusou ou bloqueou o pedido: o aviso dele sai da central.
        if (row.State == FriendState.Incoming && contact.Friend != FriendState.Incoming) Notifications.Remove(FriendRequestNoticeId(peer));
        row.State = contact.Friend;
        row.NameWarning = contact.Friend == FriendState.Incoming ? LookAlikeOf(chat, peer, row.Name) : string.Empty;
        ApplyPresence(row, contact);
        if (notify) FriendsChanged?.Invoke();
    }

    /// <summary>
    /// (1.7.0) O pedido usa o nome de outra pessoa que você já conhece (um amigo, alguém com quem conversa, ou alguém das
    /// suas salas) com outro id e outra chave: pode ser alguém se passando por ela. Devolve o aviso, ou vazio.
    /// </summary>
    private static string LookAlikeOf(DirectChat chat, Guid peer, string name)
    {
        foreach (var other in chat.Store.Contacts)
        {
            if (other.Id == peer || !FriendNames.LookAlike(other.Name, name)) continue;
            if (other.Friend == FriendState.Friends) return $"Mesmo nome de um amigo seu, mas é outra pessoa (outra chave).";
            if (other.LastPreview is not null || other.Friend == FriendState.Outgoing) return $"Mesmo nome de alguém com quem você conversa, mas é outra pessoa (outra chave).";
        }
        foreach (var server in AppServices.Room.AllServers)
            if (server.People.Any(p => p.Id != peer && FriendNames.LookAlike(p.Name, name)))
                return "Mesmo nome de outra pessoa que está nas suas salas agora.";
        return string.Empty;
    }

    private void UpdateFriendPresence()
    {
        if (_chat is not { } chat || Friends.Count == 0) return;
        var changed = false;
        foreach (var row in Friends)
        {
            if (chat.Store.Find(row.Id) is not { } contact) continue;
            changed |= ApplyPresence(row, contact);
        }
        if (changed) FriendsChanged?.Invoke();
    }

    /// <summary>Online (e o que está fazendo) quando a pessoa está numa sala com a chave guardada. True se mudou alguma coisa.</summary>
    private static bool ApplyPresence(FriendRow row, DirectContact contact)
    {
        var where = contact.IdentityKey is { } key ? Route(row.Id, key) : null;
        var person = where?.People.FirstOrDefault(p => p.Id == row.Id);
        // Quem está Invisível não aparece na lista de pessoas do servidor: na lista de amigos e no Ativo agora também é offline
        // (mesma regra das conversas privadas; a mensagem e o pedido continuam indo pela mesma rota).
        if (person is null) where = null;
        return row.SetPresence(where is not null, person, where is null ? null : where.IsSpace ? where.DisplayName : "sala da rede");
    }

    // ───────────────────────── Ações ─────────────────────────

    /// <summary>Pede amizade a alguém que está numa sala. Devolve o motivo quando não deu (null: pedido enviado).</summary>
    public string? RequestFriend(Guid peer, string name)
    {
        if (_demo)
        {
            if (Friends.Any(f => f.Id == peer)) return "Vocês já têm algo pendente ou são amigos.";
            Friends.Add(new FriendRow(peer) { Name = name, Photo = AppServices.Room.PhotoFor(AppServices.Room.AvatarOf(peer)), State = FriendState.Outgoing });
            FriendsChanged?.Invoke();
            return null;
        }
        if (_chat is not { } chat) return Problem ?? "O chat privado não está funcionando neste PC.";
        return chat.RequestFriend(peer, name, AnnouncedKeys(peer).FirstOrDefault(), DateTimeOffset.UtcNow);
    }

    public void AcceptFriend(Guid peer)
    {
        if (_demo) DemoState(peer, FriendState.Friends);
        else _chat?.AcceptFriend(peer, DateTimeOffset.UtcNow);
    }

    /// <summary>Recusa um pedido, cancela o seu ou desfaz a amizade (a pessoa fica sabendo).</summary>
    public void EndFriend(Guid peer)
    {
        if (_demo) DemoState(peer, FriendState.None);
        else _chat?.EndFriend(peer, DateTimeOffset.UtcNow);
    }

    public void BlockFriend(Guid peer)
    {
        if (_demo) DemoState(peer, FriendState.Blocked);
        else _chat?.BlockFriend(peer, DateTimeOffset.UtcNow);
    }

    public void UnblockFriend(Guid peer)
    {
        if (_demo) DemoState(peer, FriendState.None);
        else _chat?.UnblockFriend(peer);
    }

    /// <summary>As pessoas das suas salas que dá para convidar: têm chat privado e ainda não têm relação nenhuma com você.</summary>
    public IReadOnlyList<RoomPersonRow> Suggestions()
    {
        var self = AppServices.Room.SelfId;
        var seen = new HashSet<Guid>();
        var list = new List<RoomPersonRow>();
        foreach (var server in AppServices.Room.AllServers)
        {
            foreach (var person in server.People)
            {
                if (person.Id == self || !person.CanMessage || Friends.Any(f => f.Id == person.Id) || !seen.Add(person.Id)) continue;
                list.Add(person);
            }
        }
        return list.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void DemoState(Guid peer, FriendState state)
    {
        if (Friends.FirstOrDefault(f => f.Id == peer) is not { } row) return;
        if (state == FriendState.None) Friends.Remove(row);
        else row.State = state;
        FriendsChanged?.Invoke();
    }

    // ───────────────────────── Capturas de tela ─────────────────────────

    /// <summary>Amigos de exemplo das capturas do CI: as pessoas da sala de exemplo, mais um pedido e um pedido enviado.</summary>
    private void LoadDemoFriends()
    {
        Friends.Clear();
        var people = AppServices.Room.Open.People.ToList();
        for (var i = 0; i < people.Count; i++)
        {
            var person = people[i];
            var row = new FriendRow(person.Id) { Name = person.Name, Photo = person.Photo, State = FriendState.Friends };
            if (i < 5) row.SetPresence(true, person, "sala da rede");
            else row.SetPresence(false, null, null);
            Friends.Add(row);
        }
        Friends.Add(new FriendRow(new Guid("0b2c4d6e-8f10-4a2b-9c3d-5e7f9a1b3c5d")) { Name = "Gabi", State = FriendState.Incoming });
        Friends.Add(new FriendRow(new Guid("1c3d5e7f-9a1b-4b3c-8d4e-6f8a0b2c4d6e")) { Name = "Nando", State = FriendState.Outgoing });
        FriendsChanged?.Invoke();
    }
}

/// <summary>(1.7.0) Alguém da sua lista de amigos (ou um pedido): o que mostrar e onde a pessoa está agora.</summary>
public sealed class FriendRow(Guid id) : RoomRowBase
{
    private string _name = string.Empty;
    private ImageSource? _photo;
    private FriendState _state;
    private bool _online;
    private string _activity = string.Empty;
    private RoomPersonRow? _person;
    private bool _live;
    private bool _voice;

    public Guid Id { get; } = id;
    public AvatarColors Avatar { get; } = AvatarColors.For(id);
    public string Name { get => _name; set => Set(ref _name, value, nameof(Name), nameof(Initial)); }
    public string Initial => AvatarColors.Initial(_name);
    public ImageSource? Photo { get => _photo; set => Set(ref _photo, value, nameof(Photo)); }

    public FriendState State
    {
        get => _state;
        set => Set(ref _state, value, nameof(State), nameof(IsFriend), nameof(IsIncoming), nameof(IsOutgoing), nameof(IsBlocked), nameof(StatusText), nameof(ShowOnline), nameof(HasNameWarning));
    }

    public bool IsFriend => _state == FriendState.Friends;
    public bool IsIncoming => _state == FriendState.Incoming;
    public bool IsOutgoing => _state == FriendState.Outgoing;
    public bool IsBlocked => _state == FriendState.Blocked;

    /// <summary>A pessoa está numa das suas salas agora.</summary>
    public bool IsOnline { get => _online; private set => Set(ref _online, value, nameof(IsOnline), nameof(ShowOnline), nameof(StatusText)); }

    public bool ShowOnline => _online && IsFriend;

    /// <summary>"Transmitindo · 1440p 165 FPS", "Na voz: Sala 1", "Online"…</summary>
    public string Activity { get => _activity; private set => Set(ref _activity, value, nameof(Activity), nameof(StatusText)); }

    public RoomPersonRow? Person => _person;
    public bool IsLive => _live;
    public bool InVoice => _voice;

    /// <summary>Está fazendo algo que dá para acompanhar: transmitindo, na voz ou (1.7.1) jogando/usando um app que mostra.</summary>
    public bool IsActive => IsFriend && _online && (IsLive || InVoice || _person?.Activity is { Length: > 0 });

    /// <summary>(1.7.1) Na festa de música (o cartão do "Ativo agora" mostra a onda em vez da tela).</summary>
    public bool IsParty => _live && _person?.LiveMode == Core.Media.StreamMode.AudioOnly;

    /// <summary>(1.7.1) Transmitindo tela ou câmera (o cartão mostra a miniatura com AO VIVO e o Assistir).</summary>
    public bool IsScreenLive => _live && !IsParty;

    /// <summary>(1.7.1) Na voz sem transmitir (o cartão mostra quem está no canal com a pessoa).</summary>
    public bool ShowVoiceMates => _voice && !_live && _voiceMates.Count > 0;

    private IReadOnlyList<VoiceMemberRow> _voiceMates = [];

    /// <summary>(1.7.1) Quem está no mesmo canal de voz (as bolinhas no cartão do "Ativo agora").</summary>
    public IReadOnlyList<VoiceMemberRow> VoiceMates
    {
        get => _voiceMates;
        set => Set(ref _voiceMates, value, nameof(VoiceMates), nameof(ShowVoiceMates));
    }

    public string ActionText => _person?.ActionText ?? "Assistir";

    /// <summary>De qual rede vem a transmissão (RADMIN, TAILSCALE, REDE LOCAL), vazio sem transmissão ou fora dessas redes.</summary>
    public string NetworkLabel { get; private set; } = string.Empty;
    public bool HasNetwork => NetworkLabel.Length > 0;

    private string _nameWarning = string.Empty;

    /// <summary>(1.7.0) O pedido usa o nome de outra pessoa que você conhece (vazio: nada a avisar).</summary>
    public string NameWarning
    {
        get => _nameWarning;
        set => Set(ref _nameWarning, value ?? string.Empty, nameof(NameWarning), nameof(HasNameWarning));
    }

    public bool HasNameWarning => _nameWarning.Length > 0 && _state == FriendState.Incoming;

    public string StatusText => _state switch
    {
        FriendState.Incoming => "Quer ser seu amigo",
        FriendState.Outgoing => "Pedido enviado",
        FriendState.Blocked => "Pedidos bloqueados",
        _ => !_online ? "Offline" : _activity.Length > 0 ? _activity : "Online",
    };

    /// <summary>Atualiza onde a pessoa está. True se algo que aparece mudou.</summary>
    public bool SetPresence(bool online, RoomPersonRow? person, string? place)
    {
        var activity = online ? person?.StatusText is { Length: > 0 } text && text != "Online" ? text : place is null ? string.Empty : $"Online · {place}" : string.Empty;
        var label = person is { IsLive: true, WatchAddress: { } address, ViaServer: false } && IPAddress.TryParse(address, out var ip) ? NetworkOf(ip) : string.Empty;
        var live = online && person?.IsLive == true;
        var voice = online && person?.InVoice == true;
        var changed = online != _online || activity != _activity || label != NetworkLabel || !ReferenceEquals(person, _person) || live != _live || voice != _voice;
        if (!changed) return false;
        _person = person;
        _live = live;
        _voice = voice;
        NetworkLabel = label;
        IsOnline = online;
        Activity = activity;
        Notify(nameof(Person), nameof(IsLive), nameof(InVoice), nameof(IsActive), nameof(ActionText), nameof(NetworkLabel), nameof(HasNetwork),
            nameof(IsParty), nameof(IsScreenLive), nameof(ShowVoiceMates));
        return true;
    }

    /// <summary>O selo da rede de uma transmissão (RADMIN, TAILSCALE, REDE LOCAL); vazio em outra rede.</summary>
    public static string NetworkOf(IPAddress address)
        => LocalNetworks.Classify(null, null, address) switch
        {
            NetworkKind.Radmin => "RADMIN",
            NetworkKind.Tailscale => "TAILSCALE",
            NetworkKind.Local => "REDE LOCAL",
            _ => string.Empty,
        };
}
