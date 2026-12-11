using System.Net;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) Cargos, dono e perfil de um servidor por rede, do lado do app. Este é o ponto de entrada para as outras
/// partes do app: perguntar o que você pode fazer (<see cref="Can"/>), o que outra pessoa pode (<see cref="Rules"/>),
/// mudar cargos, expulsar, mudar a foto, e o acesso às transmissões só para membros.
/// </summary>
/// <remarks>
/// Na sala da rede (sem servidor) não há cargos: <see cref="Can"/> deixa tudo como nas versões antigas e
/// <see cref="Rules"/> é <see cref="SpaceGovernanceState.Unowned"/>.
/// </remarks>
/// <summary>
/// (1.6.0) Uma transmissão vista na sala: quem, todos os IPs dela e, se for só para membros, o acesso do servidor
/// (<see cref="ServerAccess"/>) e qual servidor (<see cref="Server"/>).
/// </summary>
public sealed record LiveStreamInfo(Guid Person, IReadOnlyList<IPAddress> Addresses, string? ServerAccess, RoomServer? Server);

public sealed partial class RoomServer
{
    /// <summary>Quanto esperar, sozinho no servidor novo, antes de virar o dono dele.</summary>
    private static readonly TimeSpan AutoClaimAfter = TimeSpan.FromSeconds(15);

    private SpaceGovernance? _governance;
    private SpaceMemberDirectory? _members;
    private DispatcherTimer? _governanceTimer;
    private DateTimeOffset _governanceStarted;
    private bool _excludedNoticed;
    private string? _iconAsked;
    private DateTimeOffset _iconAskedAt;

    /// <summary>Os cargos e o dono do servidor (null na sala da rede ou com o servidor sem chave).</summary>
    public SpaceGovernance? Governance => _governance;

    /// <summary>Quem já passou pelo servidor (para dar cargos a quem está offline).</summary>
    public SpaceMemberDirectory? KnownMembers => _members;

    /// <summary>Como o servidor está agora (quem é o dono, os cargos, quem está expulso).</summary>
    public SpaceGovernanceState Rules => _demoRules ?? _governance?.State ?? SpaceGovernanceState.Unowned;

    /// <summary>(1.7.1) Os cargos de exemplo das capturas de tela (só no modo de demonstração).</summary>
    private SpaceGovernanceState? _demoRules;

    /// <summary>Você pode fazer isto neste servidor (na sala da rede, sempre: lá não há cargos).</summary>
    public bool Can(SpacePermission permission) => !IsSpace || Rules.Can(SelfId, permission);

    /// <summary>Você pode usar <paramref name="permission"/> contra <paramref name="target"/> (está acima dele, como no Discord).</summary>
    public bool CanActOn(Guid target, SpacePermission permission) => IsSpace && Rules.CanActOn(SelfId, target, permission);

    /// <summary>Você é o dono deste servidor.</summary>
    public bool IsOwner => IsSpace && Rules.IsOwner(SelfId);

    /// <summary>O nome do servidor igual para todo mundo (do perfil), ou o guardado neste PC.</summary>
    public string SharedName => DisplayName;

    /// <summary>
    /// Você pode mudar o nome do servidor: só o dono e quem tem "Gerenciar o servidor", e o nome vale para todo mundo. Sem dono
    /// (servidor da rede do Radmin que ninguém reivindicou ainda) ninguém muda: quem criou reivindica em "Cargos" primeiro.
    /// </summary>
    public bool CanRename => IsSpace && Rules.HasOwner && (IsOwner || Rules.Can(SelfId, SpacePermission.ManageServer));

    private bool _profileSeeded;

    /// <summary>
    /// O dono que ainda não deu nome ao servidor publica o que já aparece para ele, para quem entra ver o mesmo nome (e não o que
    /// digitou ao adicionar o servidor). Uma vez só por sessão.
    /// </summary>
    private void SeedProfileName()
    {
        if (_profileSeeded || Space is not { } space || !IsOwner || Rules.Profile is not null || _room is not { IsRunning: true }) return;
        _profileSeeded = true;
        try
        {
            if (SetProfile(space.Name, null, space.Color) is { } problem) Log.Debug($"Nome do servidor não publicado: {problem}");
        }
        catch (Exception exception) { Log.Debug($"Nome do servidor não publicado: {exception.Message}"); }
    }

    /// <summary>A foto do servidor (null enquanto ninguém pôs ou enquanto ela não chegou).</summary>
    public ImageSource? Icon => Rules.Profile?.Icon is { } icon ? _owner.PhotoFor(icon.Id) : null;

    // ───────────────────────── Servidor público (1.7.0) ─────────────────────────

    /// <summary>O servidor aparece em "Descobrir servidores" para quem está na mesma rede (só o dono liga).</summary>
    public bool IsPublic => Space is { PublicListing: true } && IsOwner;

    /// <summary>Liga ou desliga o servidor público. Só o dono. Devolve o motivo quando não deu.</summary>
    public string? SetPublic(bool value)
    {
        if (Space is not { } space) return "A sala da rede não vira servidor público.";
        if (!IsOwner) return "Só o dono do servidor escolhe se ele é público.";
        if (value && space.Secret is null) return "A chave deste servidor não abriu neste PC.";
        if (space.PublicListing == value) return null;
        space.PublicListing = value;
        _owner.SaveSpacesSoon();
        GovernanceChanged?.Invoke();
        return null;
    }

    // ───────────────────────── Emojis do servidor (1.7.0) ─────────────────────────

    private readonly Dictionary<string, DateTimeOffset> _emojiAsked = [];
    private string _emojiSignature = string.Empty;

    /// <summary>O emoji do servidor com este nome (sem os dois pontos). Null na sala da rede, que não tem emojis.</summary>
    public SpaceEmoji? EmojiNamed(string name) => IsSpace ? Rules.EmojiNamed(name) : null;

    /// <summary>O emoji do servidor neste lugar (o número que vai na reação).</summary>
    public SpaceEmoji? EmojiInSlot(int slot) => IsSpace && Rules.Emojis.TryGetValue(slot, out var emoji) ? emoji : null;

    /// <summary>A imagem do emoji, se o arquivo já chegou a este PC (senão null; o ScreenFlow pede a quem está no servidor).</summary>
    public ImageSource? EmojiImage(SpaceEmoji emoji) => _owner.EmojiImageFor(emoji.Icon.Id);

    /// <summary>Os emojis do servidor, na ordem dos lugares.</summary>
    public IReadOnlyList<SpaceEmoji> Emojis => IsSpace ? [.. Rules.Emojis.Values.OrderBy(e => e.Slot)] : [];

    /// <summary>Manda um emoji (PNG pequeno, já preparado) para o servidor. Devolve o motivo quando não deu.</summary>
    public string? AddEmoji(string name, byte[] png)
    {
        if (!Can(SpacePermission.ManageEmojis)) return "Você não pode mexer nos emojis deste servidor.";
        if (png.Length is 0 or > SpaceEmojis.MaxBytes || !Services.ImageTools.IsPng(png)) return "A imagem do emoji não serve (PNG de até 96 KB).";
        var id = RoomBlob.IdOf(png);
        AppServices.Blobs.Save(id, png);
        return Publish((SpaceGovernance g, out string? p) => g.SetEmoji(AppServices.Signer, SelfId, null, name, new RoomBlobRef(id, png.Length), DateTimeOffset.UtcNow, out p));
    }

    /// <summary>Apaga um emoji do servidor.</summary>
    public string? RemoveEmoji(int slot)
    {
        if (!Can(SpacePermission.ManageEmojis)) return "Você não pode mexer nos emojis deste servidor.";
        return Publish((SpaceGovernance g, out string? p) => g.DeleteEmoji(AppServices.Signer, SelfId, slot, DateTimeOffset.UtcNow, out p));
    }

    /// <summary>Baixa de quem está no servidor as imagens dos emojis que este PC ainda não tem (de novo a cada meio minuto).</summary>
    private void FetchEmojis()
    {
        if (!IsSpace || _room is not { } room || room.Peers.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var emoji in Rules.Emojis.Values)
        {
            if (AppServices.Blobs.Has(emoji.Icon.Id)) continue;
            if (_emojiAsked.TryGetValue(emoji.Icon.Id, out var at) && now - at < TimeSpan.FromSeconds(30)) continue;
            if (_emojiAsked.Count > 256) _emojiAsked.Clear();
            _emojiAsked[emoji.Icon.Id] = now;
            room.FetchBlob(emoji.Icon, [.. room.Peers.Select(p => p.Id)]);
        }
    }

    /// <summary>Os emojis mudaram (ou uma imagem chegou): as mensagens já na tela mostram o que vale agora.</summary>
    private void RefreshEmojiRows()
    {
        foreach (var row in AllMessages()) row.RefreshEmojis();
    }

    private void OnEmojisMaybeChanged()
    {
        var signature = string.Join('|', Rules.Emojis.Values.OrderBy(e => e.Slot).Select(e => $"{e.Slot}:{e.Name}:{e.Icon.Id}"));
        if (signature == _emojiSignature) return;
        _emojiSignature = signature;
        RefreshEmojiRows();
    }

    /// <summary>Os cargos, o dono ou o perfil mudaram (na thread da interface).</summary>
    public event Action? GovernanceChanged;

    /// <summary>Você foi expulso ou banido deste servidor (na thread da interface): o motivo, para avisar.</summary>
    public event Action<string>? Excluded;

    /// <summary>Quem o convite deve indicar como dono ("SF3-").</summary>
    public SpaceOwnerHint? OwnerHint => _governance?.Charter is { } charter
        ? new SpaceOwnerHint(charter.Owner, SpaceSigner.ShortHash(charter.OwnerKey))
        : null;

    /// <summary>O convite deste servidor (com o dono, quando tem).</summary>
    public string? InviteCode() => Space?.InviteCode(OwnerHint);

    /// <summary>
    /// O acesso às transmissões de <paramref name="host"/> só para membros deste servidor (para a prova do handshake).
    /// Null fora dos servidores.
    /// </summary>
    public string? StreamAccessFor(Guid host) => Space?.Secret is { } secret ? StreamAccess.ServerAccess(secret, host) : null;

    /// <summary>
    /// Confere quem quer assistir a uma transmissão só para membros deste servidor (o host chama na thread da rede).
    /// Null se pode; senão, o motivo que a pessoa vê.
    /// </summary>
    public string? CheckViewer(Guid member, byte[] key)
    {
        var state = Rules;
        if (state.ActiveSanction(member, DateTimeOffset.UtcNow) is { } sanction)
            return sanction.IsPermanent ? "Você foi banido deste servidor." : "Você foi expulso deste servidor por um tempo.";
        if (!state.Can(member, SpacePermission.ViewStreams)) return "Os cargos deste servidor não deixam você assistir.";
        // A chave precisa ser a que os cargos (ou a primeira vez que a pessoa apareceu) dizem ser dela.
        var known = state.KeyOf(member) ?? _members?.KeyOf(member);
        if (known is not null && !known.AsSpan().SequenceEqual(key)) return "A chave deste PC não é a que o servidor conhece para você.";
        return null;
    }

    // ───────────────────────── Ciclo de vida ─────────────────────────

    /// <summary>Abre os cargos guardados do servidor (antes da sala abrir, para ela já mandar a certidão a quem chega).</summary>
    private void StartGovernance(byte[] secret)
    {
        var space = Space!;
        _members = new SpaceMemberDirectory(space.Members);
        var governance = new SpaceGovernance(RoomKeys.Tag(secret), space.Governance);
        governance.Changed += () => _dispatcher.BeginInvoke(DispatcherPriority.Background, OnGovernanceChanged);
        governance.ConflictDetected += chain => _dispatcher.BeginInvoke(() => OnCharterConflict(chain));
        // (1.6.0) A enquete de expulsão (chat): a prova são os votos assinados, presos à etiqueta deste servidor.
        governance.PollProofValidator = PollProofValidator ?? KickPolls.CreateValidator(RoomKeys.Tag(secret));
        _governance = governance;
        _governanceStarted = DateTimeOffset.UtcNow;
        _excludedNoticed = false;
        _governanceTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(5) };
        _governanceTimer.Tick -= OnGovernanceTick;
        _governanceTimer.Tick += OnGovernanceTick;
        _governanceTimer.Start();
    }

    /// <summary>
    /// Confere as expulsões por enquete (a thread do chat põe aqui a regra da enquete; precisa ser determinística). Vale
    /// para todos os servidores abertos depois.
    /// </summary>
    public static Func<GovernanceEntry, SpaceSanction, SpaceGovernanceState, bool>? PollProofValidator { get; set; }

    private void StopGovernance()
    {
        _governanceTimer?.Stop();
        SaveGovernance();
    }

    private void SaveGovernance()
    {
        if (Space is not { } space || _governance is not { } governance) return;
        space.Governance = governance.Export();
        if (_members is { } members) space.Members = members.Export();
        _owner.SaveSpacesSoon();
    }

    private void OnGovernanceTick(object? sender, EventArgs e)
    {
        if (_governance is not { } governance || _room is not { } room) return;
        // Servidor criado aqui na 1.6.0: sozinho por um tempo e sem certidão de ninguém, vira seu.
        if (governance.AutoClaim && governance.Charter is null && room.Peers.Count == 0 && DateTimeOffset.UtcNow - _governanceStarted > AutoClaimAfter)
            ClaimOwnership();
        FetchIcon();
        FetchEmojis();
        // Expulsões por tempo acabam sozinhas: a tela atualiza quando passa a hora.
        if (_excludedNoticed && !Rules.IsExcluded(SelfId, DateTimeOffset.UtcNow))
        {
            _excludedNoticed = false;
            GovernanceChanged?.Invoke();
        }
    }

    /// <summary>Quem está no servidor agora fica anotado (nome, chave de assinatura e quando), para a tela de cargos.</summary>
    /// <summary>(Segurança) Até quantas pessoas o app cadastra sozinho (dá para cadastrar mais dando um cargo).</summary>
    private const int AutoRegisterCap = 256;

    /// <summary>(Segurança) Cadastros automáticos: 6 de uma vez e depois 1 a cada 10 segundos.</summary>
    private readonly RateLimiter<int> _autoRegisterLimit = new(burst: 6, perSecond: 0.1);

    private void ObserveMembers(IReadOnlyList<RoomPeer> peers)
    {
        if (_members is not { } members) return;
        var now = DateTimeOffset.UtcNow;
        var changed = false;
        foreach (var peer in peers)
        {
            changed |= members.Observe(peer.Id, peer.Presence.Name, peer.Presence.SigningKey, now);

            // O dono (ou alguém que pode gerenciar cargos) registra a chave de cada membro no estado assinado do servidor.
            // Isso deixa todos os PCs com a mesma lista de identidades verificáveis para enquetes e ações administrativas.
            // (Segurança) Só a chave fixada da primeira vez, e só se a presença ainda anuncia a mesma (a presença não prova
            // quem é quem); poucas por minuto e até um teto, para ninguém encher os registros com ids inventados e
            // travar os cargos (o limite de registros vale para todo mundo, inclusive para o dono expulsar alguém).
            if (_governance is not { } governance || governance.State.KeyOf(peer.Id) is not null || !governance.State.Can(SelfId, SpacePermission.ManageRoles)
                || members.Find(peer.Id) is not { KeyChanged: false } || members.KeyOf(peer.Id) is not { } key
                || SpaceSigner.DecodePublicKey(peer.Presence.SigningKey) is not { } announced || !announced.AsSpan().SequenceEqual(key)) continue;
            if (governance.State.Members.Count >= AutoRegisterCap || !_autoRegisterLimit.TryTake(0, now)) continue;
            if (!governance.State.CanActOn(SelfId, peer.Id, SpacePermission.ManageRoles)) continue;
            var entry = governance.SetMemberRoles(AppServices.Signer, SelfId, peer.Id, key, governance.State.RoleIdsOf(peer.Id), now, out _);
            if (entry is not null) _room?.PublishGovernance([entry]);
        }
        if (changed) SaveGovernance();
    }

    private void OnGovernanceChanged()
    {
        if (_governance is null) return;
        SaveGovernance();
        _room?.ApplyExclusions();
        _room?.ApplyClears();
        RefreshSharedPins();
        var state = Rules;
        if (state.ActiveSanction(SelfId, DateTimeOffset.UtcNow) is { } sanction && !_excludedNoticed)
        {
            _excludedNoticed = true;
            var reason = sanction.Reason.Length > 0 ? $" Motivo: {sanction.Reason}" : string.Empty;
            Excluded?.Invoke((sanction.IsPermanent ? $"Você foi banido de {SharedName}." : $"Você foi expulso de {SharedName} por um tempo.") + reason);
        }
        FetchIcon();
        FetchEmojis();
        OnEmojisMaybeChanged();
        SeedProfileName();
        GovernanceChanged?.Invoke();
        QueueRefresh();
        UpdateRow();
    }

    /// <summary>A foto do servidor: baixa de quem está nele, se ainda não tem (de novo a cada meio minuto).</summary>
    private void FetchIcon()
    {
        if (Rules.Profile?.Icon is not { } icon || _room is not { } room || room.Peers.Count == 0) return;
        if (icon.Id == _iconAsked && DateTimeOffset.UtcNow - _iconAskedAt < TimeSpan.FromSeconds(30)) return;
        if (AppServices.Blobs.Has(icon.Id)) return;
        _iconAsked = icon.Id;
        _iconAskedAt = DateTimeOffset.UtcNow;
        room.FetchBlob(icon, [.. room.Peers.Select(p => p.Id)]);
    }

    private void OnCharterConflict(IReadOnlyList<SpaceCharter> chain)
    {
        var fingerprint = chain[^1].OwnerFingerprint;
        Notifications.Post(new Notice($"dono-{Space?.Id:N}-{fingerprint}", NoticeKind.Info, $"Outro dono em {SharedName}",
            $"Alguém do servidor diz que o dono é outra pessoa (chave {fingerprint}). O ScreenFlow continua com o dono que já conhecia. Se foi o dono que reinstalou ou trocou de PC, confira com ele e aceite em Cargos.",
            "Abrir Cargos", () => RolesRequested?.Invoke(this)));
    }

    /// <summary>Alguém pediu para abrir a tela de cargos deste servidor (por um aviso).</summary>
    public static event Action<RoomServer>? RolesRequested;

    // ───────────────────────── Mudanças ─────────────────────────

    /// <summary>Vira o dono do servidor (só se ele ainda não tem). Devolve o motivo quando não deu.</summary>
    public string? ClaimOwnership()
    {
        if (_governance is not { } governance) return "Este servidor não está aberto.";
        if (governance.Claim(AppServices.Signer, SelfId, DateTimeOffset.UtcNow, out var problem) is null) return problem;
        Log.Info($"Servidor por rede: este PC é o dono agora ({AppServices.Signer.PublicKey.Length} bytes de chave).");
        _room?.PublishCharters();
        return null;
    }

    /// <summary>Passa o servidor para outra pessoa (que precisa estar com a 1.6.0 no servidor).</summary>
    public string? TransferOwnership(Guid member)
    {
        if (_governance is not { } governance) return "Este servidor não está aberto.";
        var key = SigningKeyOf(member);
        if (key is null) return "Essa pessoa precisa estar no servidor com o ScreenFlow 1.6.0 para receber o servidor.";
        if (governance.Transfer(AppServices.Signer, SelfId, member, key, DateTimeOffset.UtcNow, out var problem) is null) return problem;
        _room?.PublishCharters();
        return null;
    }

    /// <summary>A outra certidão do aviso passa a valer (a pessoa conferiu com o dono).</summary>
    public bool AcceptOtherOwner() => _governance?.AcceptConflict() == true;

    /// <summary>Cria (<paramref name="roleId"/> null) ou muda um cargo.</summary>
    public string? SaveRole(string? roleId, RoleDefinition role)
        => Publish((SpaceGovernance g, out string? p) => g.SaveRole(AppServices.Signer, SelfId, roleId, role, DateTimeOffset.UtcNow, out p));

    public string? DeleteRole(string roleId)
        => Publish((SpaceGovernance g, out string? p) => g.DeleteRole(AppServices.Signer, SelfId, roleId, DateTimeOffset.UtcNow, out p));

    /// <summary>
    /// Troca os cargos de uma pessoa. A chave que os cargos já ligaram a ela continua; sem isso, vale a fixada da primeira
    /// vez que ela apareceu (ou a da presença).
    /// </summary>
    public string? SetMemberRoles(Guid member, IReadOnlyList<string> roles)
        => Publish((SpaceGovernance g, out string? p) => g.SetMemberRoles(AppServices.Signer, SelfId, member, SigningKeyOf(member), roles, DateTimeOffset.UtcNow, out p));

    /// <summary>
    /// (Segurança) A pessoa trocou de PC ou reinstalou e quem administra conferiu com ela: a chave que ela anuncia agora
    /// passa a ser a fixada e, se ela tem cargos, os cargos passam a seguir a chave nova. Devolve o motivo quando não deu.
    /// </summary>
    public string? AcceptMemberKey(Guid member)
    {
        if (_members is not { } members) return "Este servidor não está aberto.";
        if (_room?.SigningKeyOf(member) is not { } announced || SpaceSigner.DecodePublicKey(announced) is not { } key)
            return "A pessoa precisa estar online no servidor com o ScreenFlow 1.6.0.";
        if (!members.AcceptKey(member, Convert.ToBase64String(key))) return "Essa pessoa ainda não passou por este servidor.";
        SaveGovernance();
        var state = Rules;
        if (!state.Members.ContainsKey(member)) return null;
        return Publish((SpaceGovernance g, out string? p) => g.SetMemberRoles(AppServices.Signer, SelfId, member, key, state.RoleIdsOf(member), DateTimeOffset.UtcNow, out p, replaceKey: true));
    }

    /// <summary>Expulsa (até 24 h), bane (mais tempo, ou null para sempre) ou desfaz (<see cref="TimeSpan.Zero"/>).</summary>
    public string? Sanction(Guid member, TimeSpan? duration, string? reason, byte[]? proof = null)
        => Publish((SpaceGovernance g, out string? p) => g.Sanction(AppServices.Signer, SelfId, member, duration, reason, DateTimeOffset.UtcNow, out p, proof));

    /// <summary>
    /// Muda o nome, a foto e a cor do servidor para todo mundo. <paramref name="icon"/>: a foto nova (PNG/JPEG já
    /// diminuída, até 96 KB); null mantém a atual; vazio tira.
    /// </summary>
    public string? SetProfile(string name, byte[]? icon, int color)
    {
        var current = Rules.Profile?.Icon;
        RoomBlobRef? next = current;
        if (icon is { Length: 0 }) next = null;
        else if (icon is not null)
        {
            if (icon.Length > SpaceProfile.MaxIconBytes) return "A foto ficou grande demais (até 96 KB).";
            var id = RoomBlob.IdOf(icon);
            AppServices.Blobs.Save(id, icon);
            next = new RoomBlobRef(id, icon.Length);
        }
        return Publish((SpaceGovernance g, out string? p) => g.SetProfile(AppServices.Signer, SelfId, new SpaceProfile(name, next, color), DateTimeOffset.UtcNow, out p));
    }

    /// <summary>A chave de assinatura de alguém: a que ele anuncia agora, ou a fixada da primeira vez.</summary>
    public byte[]? SigningKeyOf(Guid member)
        => _members?.KeyOf(member) ?? SpaceSigner.DecodePublicKey(_room?.SigningKeyOf(member));

    /// <summary>(1.8.0) Só a chave fixada no cadastro do servidor (null fora de um servidor ou para quem não é membro).</summary>
    public byte[]? PinnedSigningKeyOf(Guid member) => _members?.KeyOf(member);

    private delegate GovernanceEntry? GovernanceChange(SpaceGovernance governance, out string? problem);

    private string? Publish(GovernanceChange change)
    {
        if (_governance is not { } governance) return "Este servidor não está aberto.";
        GovernanceEntry? entry;
        string? problem;
        try { entry = change(governance, out problem); }
        catch (Exception exception)
        {
            Log.Warn($"Cargos: {exception.Message}");
            return "Não deu para salvar. Tente de novo.";
        }
        if (entry is null) return problem ?? "Você não tem permissão para isso neste servidor.";
        _room?.PublishGovernance([entry]);
        return null;
    }

    /// <summary>
    /// (1.6.0) Quem está ao vivo neste servidor no endereço <paramref name="address"/>: todos os IPs da transmissão (para a
    /// conexão automática) e, se ela for só para membros, o acesso para a prova. Null se ninguém daqui transmite nele.
    /// </summary>
    public LiveStreamInfo? LiveStreamAt(IPAddress address)
    {
        foreach (var (id, peer) in _peers)
        {
            var presence = peer.Presence;
            if (!presence.Live || !presence.WatchAddresses.Contains(address)) continue;
            var membersOnly = IsSpace && presence.MembersOnly;
            return new LiveStreamInfo(id, presence.WatchAddresses, membersOnly ? StreamAccessFor(id) : null, membersOnly ? this : null);
        }
        return null;
    }

    /// <summary>O IP para assistir quem está ao vivo neste servidor: todos os IPs que a pessoa anuncia.</summary>
    public IReadOnlyList<IPAddress> WatchAddressesOf(Guid person) => _peers.TryGetValue(person, out var peer) ? peer.Presence.WatchAddresses : [];
}
