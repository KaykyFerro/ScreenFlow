using System.Collections.ObjectModel;
using System.Windows.Threading;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) O chat além das mensagens: "fulano está digitando", excluir e cancelar o envio, responder uma mensagem e a
/// enquete para expulsar alguém.
/// </summary>
public sealed partial class RoomServer
{
    private DispatcherTimer? _pollTimer;

    /// <summary>As enquetes de expulsão deste servidor (abertas e as que acabaram há pouco).</summary>
    public ObservableCollection<PollRow> Polls { get; } = [];

    /// <summary>Quem está digitando ou gravando mudou.</summary>
    public event Action? TypingChanged;

    /// <summary>(1.8.3) As enquetes de administração deste servidor (abertas e as que acabaram há pouco).</summary>
    public ObservableCollection<AdminPollRow> AdminPolls { get; } = [];

    private void WireChatControl(NetworkRoom room)
    {
        Polls.Clear();
        AdminPolls.Clear();
        room.AdminBook.Changed += poll => _dispatcher.BeginInvoke(() => OnAdminPollChanged(poll));
        room.TypingChanged += () => _dispatcher.BeginInvoke(DispatcherPriority.Background, () => TypingChanged?.Invoke());
        room.MessageDeleted += (author, id) => _dispatcher.BeginInvoke(() => OnMessageDeleted(author, id));
        room.ReactionsChanged += (author, id) => _dispatcher.BeginInvoke(() => RefreshReactions(author, id));
        room.StageChanged += () => _dispatcher.BeginInvoke(() => StageChanged?.Invoke());
        room.Polls.Changed += poll => _dispatcher.BeginInvoke(() => OnPollChanged(poll));
    }

    // ───────────────────────── Digitando ─────────────────────────

    private string? CurrentChannelName => _currentText.IsDefaultText ? null : _currentText.Name;

    /// <summary>"Fulano está digitando…" no canal aberto (vazio sem ninguém; você mesmo nunca aparece).</summary>
    public string TypingText
        => _room is { } room ? TypingTracker.Describe(room.Typing.Active(CurrentChannelName, DateTimeOffset.UtcNow, SelfId)) : string.Empty;

    /// <summary>Alguém no canal aberto está gravando áudio (a animação muda do texto para o microfone).</summary>
    public bool SomeoneRecording
        => _room is { } room && room.Typing.Active(CurrentChannelName, DateTimeOffset.UtcNow, SelfId).Any(a => a.Activity == ChatActivity.Recording);

    /// <summary>Avisa a sala que você está digitando/gravando no canal aberto (ou parou). Pode ser chamado a cada tecla.</summary>
    public void SetActivity(ChatActivity activity)
    {
        if (_demo || _room is not { IsRunning: true } room) return;
        room.SetActivity(activity, CurrentChannelName);
    }

    // ───────────────────────── Responder ─────────────────────────

    /// <summary>A citação de uma mensagem para responder (null nas mensagens de conversa privada).</summary>
    public ChatReply? ReplyTo(ChatRow row) => row.DirectPeer is null ? ChatReplies.For(row.Message) : null;

    // ───────────────────────── Reações, fixadas e busca (1.7.0) ─────────────────────────

    /// <summary>Reage à mensagem (ou tira a sua reação). Devolve por que não deu, ou null.</summary>
    public string? React(ChatRow row, int emoji)
    {
        if (row.DirectPeer is not null) return "Reações só valem nas conversas dos canais.";
        if (_demo || _room is not { IsRunning: true } room) return "O servidor ainda não abriu.";
        return room.ToggleReaction(row.AuthorId, row.MessageId, emoji);
    }

    private void RefreshReactions(Guid author, ulong id)
    {
        if (_room is not { } room) return;
        var now = room.Reactions.For(author, id, SelfId);
        foreach (var row in AllMessages())
            if (row.AuthorId == author && row.MessageId == id) row.SetReactions(now);
    }

    /// <summary>Fixa ou solta a mensagem (só neste PC). Devolve se ficou fixada.</summary>
    public bool TogglePin(ChatRow row)
    {
        var pinned = AppServices.Pins.Toggle(row.AuthorId, row.MessageId);
        row.IsPinned = pinned;
        return pinned;
    }

    /// <summary>As mensagens que você fixou e que ainda estão na tela, da mais antiga para a mais nova.</summary>
    public IReadOnlyList<ChatRow> PinnedMessages()
    {
        RefreshSharedPins();
        return AllMessages().Where(m => m.IsPinned).OrderBy(m => m.Time).ToList();
    }

    /// <summary>(1.8.3) Marca as mensagens que uma enquete fixou para todos (e solta as que o prazo acabou).</summary>
    public void RefreshSharedPins()
    {
        var state = Rules;
        var now = DateTimeOffset.UtcNow;
        foreach (var row in AllMessages()) row.IsPinnedForAll = row.DirectPeer is null && state.IsMessagePinned(row.AuthorId, row.MessageId, now);
    }

    /// <summary>Procura o texto (ou o nome de quem escreveu) nas mensagens de todos os canais deste servidor que estão na tela.</summary>
    public IReadOnlyList<ChatRow> Search(string query, int limit = 60)
    {
        query = query.Trim();
        if (query.Length < 2) return [];
        return AllMessages()
            .Where(m => m.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase) || m.Author.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(m => m.Time).Take(limit).ToList();
    }

    /// <summary>As respostas diretas a uma mensagem (o "tópico" dela), da mais antiga para a mais nova.</summary>
    public IReadOnlyList<ChatRow> RepliesTo(ChatRow row)
        => AllMessages().Where(m => m.Reply is { } reply && reply.AuthorId == row.AuthorId && reply.MessageId == row.MessageId).OrderBy(m => m.Time).ToList();

    /// <summary>(1.7.1) Os tópicos: as mensagens que têm respostas, da conversa mais recente para a mais antiga.</summary>
    public IReadOnlyList<ChatRow> Threads(int limit = 60)
    {
        var all = AllMessages().ToList();
        var answered = all.Where(m => m.Reply is not null).Select(m => (m.Reply!.AuthorId, m.Reply.MessageId)).ToHashSet();
        return all.Where(m => answered.Contains((m.AuthorId, m.MessageId))).OrderByDescending(m => m.Time).Take(limit).ToList();
    }

    // ───────────────────────── Excluir e cancelar o envio ─────────────────────────

    /// <summary>Você pode excluir esta mensagem: é sua, ou você tem a permissão de apagar mensagens neste servidor.</summary>
    public bool CanDelete(ChatRow row)
        => row.DirectPeer is null && (row.IsMine || (_room is { } room && room.CanDelete(SelfId, row.AuthorId)));

    /// <summary>A mensagem é sua e ainda está saindo (alguém não confirmou, ou o arquivo está sendo compartilhado): dá para cancelar o envio.</summary>
    public bool CanCancelSend(ChatRow row)
        => row.IsMine && row.DirectPeer is null
           && (_room?.IsDelivering(row.AuthorId, row.MessageId) == true || row.Transfer is { CanStopSharing: true });

    /// <summary>Exclui a mensagem para todo mundo. Devolve por que não deu, ou null.</summary>
    public string? Delete(ChatRow row)
    {
        if (!CanDelete(row)) return "Você não pode excluir esta mensagem.";
        if (_demo || _room is not { IsRunning: true } room)
        {
            OnMessageDeleted(row.AuthorId, row.MessageId);
            return null;
        }
        return room.DeleteMessage(row.AuthorId, row.MessageId);
    }

    /// <summary>Cancela o envio: para de compartilhar o arquivo (se tem) e tira a mensagem de todo mundo.</summary>
    public string? CancelSend(ChatRow row)
    {
        if (row.Transfer is { CanStopSharing: true } item) AppServices.Files.StopSharing(item);
        return Delete(row);
    }

    private void OnMessageDeleted(Guid author, ulong id)
    {
        foreach (var channel in _textRows.Values)
        {
            var messages = channel.Messages;
            var index = -1;
            for (var i = 0; i < messages.Count; i++)
                if (messages[i].AuthorId == author && messages[i].MessageId == id) { index = i; break; }
            if (index < 0) continue;
            var time = messages[index].Time;
            messages.RemoveAt(index);
            Regroup(messages, Math.Max(0, index - 1));
            _archive?.Delete(author, id, time);
        }
        _history?.Remove(m => m.AuthorId == author && m.MessageId == id);
    }

    // ───────────────────────── Enquete de expulsão ─────────────────────────

    /// <summary>Você pode abrir uma enquete para expulsar esta pessoa (precisa ser um servidor e ter o poder para isso).</summary>
    public bool CanStartKickPoll(Guid target) => IsSpace && _room is { IsRunning: true } && KickPolls.CanStart(Rules, SelfId, target);

    /// <summary>Abre a enquete. Devolve por que não deu, ou null.</summary>
    public string? StartKickPoll(Guid target)
        => _room is { IsRunning: true } room ? room.StartKickPoll(target) : "O servidor ainda não abriu.";

    public string? VotePoll(PollRow row, bool yes)
        => _room is { IsRunning: true } room ? room.VotePoll(row.Id, yes) : "O servidor ainda não abriu.";

    private void OnPollChanged(KickPoll poll)
    {
        var row = Polls.FirstOrDefault(r => r.Id == poll.Id);
        if (row is null)
        {
            var name = _peers.TryGetValue(poll.Target, out var peer) ? peer.Presence.Name
                : _members?.Find(poll.Target)?.Name is { Length: > 0 } known ? known : "esta pessoa";
            row = new PollRow(poll, name);
            Polls.Add(row);
            while (Polls.Count > 6) Polls.RemoveAt(0);
        }
        RefreshPolls();
        _pollTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick -= OnPollTick;
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();
    }

    // ───────────────────────── Enquetes de administração (1.8.3) ─────────────────────────

    /// <summary>Você pode abrir uma enquete de administração (um servidor, com a permissão de abrir enquetes).</summary>
    public bool CanStartAdminPoll() => IsSpace && _room is { IsRunning: true } && Rules.HasOwner && Rules.Can(SelfId, SpacePermission.StartKickPoll);

    /// <summary>As ações que dá para pedir contra <paramref name="target"/> agora (cada uma com o motivo, quando não dá).</summary>
    public IReadOnlyList<(AdminAction Action, string? Refusal)> AdminChoices(Guid target)
        => ScreenFlow.Core.Room.AdminPolls.All
            .Select(action => (action, action == AdminAction.GiveRole && GiveableRoles().Count == 0
                ? "Este servidor não tem cargos que uma enquete possa dar (só cargos sem poderes de administração)."
                : ScreenFlow.Core.Room.AdminPolls.CanStart(Rules, SelfId, ScreenFlow.Core.Room.AdminPolls.Make(action, target, 300, action == AdminAction.GiveRole ? "abcdefabcdef" : null, messageId: 1))))
            .ToList();

    /// <summary>
    /// (1.8.4) Por que você não pode abrir enquetes agora (null: pode). Serve ao botão "+" do chat, que sempre oferece
    /// "Criar enquete" e explica o motivo quando não dá.
    /// </summary>
    public string? PollRefusal()
    {
        if (!IsSpace) return "Enquetes só existem dentro de um servidor.";
        if (_room is not { IsRunning: true }) return "O servidor ainda não abriu.";
        if (!Rules.HasOwner) return "Este servidor ainda não tem dono. Quando alguém reivindicar o servidor, as enquetes ficam liberadas.";
        if (!Rules.Can(SelfId, SpacePermission.StartKickPoll)) return "Seu cargo não pode abrir enquetes neste servidor.";
        return null;
    }

    /// <summary>(1.8.4) As pessoas que podem ser alvo de uma enquete (quem está no servidor agora, menos você).</summary>
    public IReadOnlyList<(Guid Id, string Name)> PollPeople()
        => People.Where(p => p.Id != SelfId).Select(p => (p.Id, p.Name)).DistinctBy(p => p.Id).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>(1.8.4) Se a enquete pedida pode abrir (null: pode), com a pessoa, o texto e o prazo já escolhidos.</summary>
    public string? PollRefusalFor(AdminAction action, Guid target, string text)
    {
        if (PollRefusal() is { } general) return general;
        if (action == AdminAction.GiveRole && GiveableRoles().Count == 0)
            return "Este servidor não tem cargos que uma enquete possa dar (só cargos sem poderes de administração).";
        var spec = ScreenFlow.Core.Room.AdminPolls.Make(action, ScreenFlow.Core.Room.AdminPolls.HasPersonTarget(action) ? target : Guid.Empty, 300, text);
        return ScreenFlow.Core.Room.AdminPolls.CanStart(Rules, SelfId, spec) ?? ScreenFlow.Core.Room.AdminPolls.CheckText(Rules, spec, text);
    }

    /// <summary>(1.8.3) Os cargos que uma enquete pode dar: os que existem e não mandam em nada (nada de expulsar, banir, cargos, servidor).</summary>
    public IReadOnlyList<SpaceRole> GiveableRoles()
        => Rules.OrderedRoles.Where(r => !r.IsEveryone && (r.Effective & SpacePermissions.Governing) == 0).ToList();

    /// <summary>(1.8.3) Os canais de texto do servidor, para travar ou limpar por enquete.</summary>
    public IReadOnlyList<string> PollableChannels() => TextChannels.Select(c => c.Name).ToList();

    /// <summary>(1.8.3) Abre a enquete de uma ação do servidor ou de uma mensagem. Devolve por que não deu, ou null.</summary>
    public string? StartAdminPoll(AdminAction action, Guid target, int seconds, string text = "", ulong messageId = 0)
        => StartAdminPoll(ScreenFlow.Core.Room.AdminPolls.Make(action, target, seconds, text, messageId), text);

    /// <summary>(1.8.3) Abre a enquete para fixar a mensagem para todo mundo.</summary>
    public string? StartPinPoll(ChatRow row, int seconds)
        => row.DirectPeer is not null ? "Só dá para fixar mensagens dos canais." : StartAdminPoll(AdminAction.PinMessage, row.AuthorId, seconds, messageId: row.MessageId);

    /// <summary>Abre a enquete. Devolve por que não deu, ou null.</summary>
    public string? StartAdminPoll(AdminActionSpec spec, string text = "")
        => _room is { IsRunning: true } room ? room.StartAdminPoll(spec, text) : "O servidor ainda não abriu.";

    public string? VoteAdminPoll(AdminPollRow row, bool yes)
        => _room is { IsRunning: true } room ? room.VoteAdminPoll(row.Id, yes) : "O servidor ainda não abriu.";

    private string NameOf(Guid id)
        => _peers.TryGetValue(id, out var peer) ? peer.Presence.Name : _members?.Find(id)?.Name is { Length: > 0 } known ? known : "alguém";

    /// <summary>O que a enquete mexe além da pessoa (canal, nome novo, cargo, trecho da mensagem), para a pergunta na tela.</summary>
    private string DetailOf(AdminPoll poll) => poll.Spec.Action switch
    {
        AdminAction.ClearChat or AdminAction.LockChannel => TextChannels.FirstOrDefault(c => RoomChannels.SameName(c.Name, poll.Text))?.Name ?? poll.Text,
        AdminAction.RenameServer => poll.Text,
        AdminAction.GiveRole => Rules.Roles.GetValueOrDefault(poll.Text)?.Name ?? "um cargo",
        AdminAction.PinMessage => AllMessages().FirstOrDefault(m => m.AuthorId == poll.Spec.Target && m.MessageId == ScreenFlow.Core.Room.AdminPolls.MessageIdOf(poll.Spec.Arg))?.Snippet is { } snippet
            ? (snippet.Length > 40 ? snippet[..40] + "…" : snippet) : string.Empty,
        _ => string.Empty,
    };

    private void OnAdminPollChanged(AdminPoll poll)
    {
        var isNew = false;
        if (AdminPolls.All(r => r.Id != poll.Id))
        {
            AdminPolls.Add(new AdminPollRow(poll, poll.Spec.Target == Guid.Empty ? string.Empty : NameOf(poll.Spec.Target), poll.Initiator == SelfId ? "você" : NameOf(poll.Initiator), DetailOf(poll)));
            while (AdminPolls.Count > 6) AdminPolls.RemoveAt(0);
            isNew = true;
        }
        RefreshPolls();
        // (1.8.4) Enquete nova de outra pessoa: avisa no sininho, para ninguém perder o voto (a lista acima da caixa de escrever só aparece com o servidor aberto).
        if (isNew && poll.Initiator != SelfId && AdminPolls.FirstOrDefault(r => r.Id == poll.Id) is { CanVote: true } fresh)
            Notifications.Post(new Notice($"enquete-{poll.Id:N}", NoticeKind.Info, $"Enquete em {DisplayName}", fresh.Title));
        _pollTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick -= OnPollTick;
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        RefreshPolls();
        RefreshSharedPins();
        // As enquetes de administração encerradas há mais de 2 minutos saem da tela.
        var soon = DateTimeOffset.UtcNow;
        for (var i = AdminPolls.Count - 1; i >= 0; i--)
            if (!AdminPolls[i].IsOpen && soon - AdminPolls[i].Poll.Deadline > TimeSpan.FromMinutes(2)) AdminPolls.RemoveAt(i);
        // Enquetes encerradas há mais de 2 minutos saem da tela.
        var now = DateTimeOffset.UtcNow;
        for (var i = Polls.Count - 1; i >= 0; i--)
            if (!Polls[i].IsOpen && now - Polls[i].Poll.Opened > KickPolls.Window + TimeSpan.FromMinutes(2)) Polls.RemoveAt(i);
        if (Polls.Count == 0 && AdminPolls.Count == 0) _pollTimer?.Stop();
    }

    private void RefreshPolls()
    {
        var now = DateTimeOffset.UtcNow;
        var state = Rules;
        foreach (var row in Polls) row.Refresh(SelfId, KickPolls.CanVote(state, SelfId, row.Target), now);
        foreach (var row in AdminPolls) row.Refresh(SelfId, ScreenFlow.Core.Room.AdminPolls.CanVote(state, SelfId, row.Poll.Spec), now);
    }
}
