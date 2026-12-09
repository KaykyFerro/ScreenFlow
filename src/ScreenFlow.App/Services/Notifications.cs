using System.Collections.ObjectModel;
using System.Security.Cryptography;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Notifications;

namespace ScreenFlow.App.Services;

public enum NoticeKind { Update, Firewall, Network, Info }

/// <summary>
/// Um aviso do sininho no formato antigo (atualização nova, firewall, Radmin...). Continua funcionando: o
/// <see cref="Notifications.Post(Notice)"/> converte em <see cref="NotificationRecord"/> (Update ou System) e guarda a ação.
/// </summary>
public sealed class Notice(string id, NoticeKind kind, string title, string message, string? actionText = null, Action? action = null)
{
    public string Id { get; } = id;
    public NoticeKind Kind { get; } = kind;
    public string Title { get; } = title;
    public string Message { get; } = message;
    public string? ActionText { get; } = actionText;
    public Action? Action { get; } = action;
}

/// <summary>Uma linha da central de notificações na tela (o aviso mais o que a lista precisa mostrar).</summary>
public sealed class NoticeItem(NotificationRecord record, string? actionText)
{
    public NotificationRecord Record { get; } = record;
    public string Id => Record.Id;
    public string Title => Record.Title;
    public string Message => Record.Body;
    public bool HasMessage => Record.Body.Length > 0;
    public string? ActionText { get; } = actionText;
    public bool HasAction => ActionText is not null;
    public bool IsRead => Record.Read;
    public bool IsCritical => Record.IsPendingCritical;
    public int Count => Record.Count;
    public bool HasCount => Record.Count > 1;
    public string CountText => Record.Count > 99 ? "99+" : Record.Count.ToString();
    public string TimeText => NotificationText.Relative(Record.Time, DateTime.UtcNow);
    public string Glyph => Notifications.GlyphOf(Record.Kind);
}

/// <summary>
/// (1.8.0) A central de notificações do app: o <see cref="NotificationCenter"/> (histórico cifrado em disco) mais o que
/// é da interface. Pode ser chamada de qualquer thread (os eventos de rede chegam fora da thread da janela); a janela
/// principal recebe <see cref="Posted"/> e <see cref="Changed"/> já na thread dela.
/// </summary>
public static class Notifications
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (string Text, Action Run)> Actions = [];
    private static NotificationPersistence? _persistence;

    public static NotificationCenter Center { get; } = new();

    /// <summary>Uma preferência de privacidade: nos avisos entra só o começo do texto (ou nem isso).</summary>
    public static bool ShowPreview => AppServices.Settings.Current.NotifyShowPreview;

    /// <summary>Um aviso novo (não repetido) entrou: quem mostra som e pop-up escuta. Vem de qualquer thread.</summary>
    public static event Action<NotificationRecord, NotificationPostOutcome>? Posted;

    /// <summary>A lista mudou (entrou, foi lido, saiu). Vem de qualquer thread.</summary>
    public static event Action? Changed;

    static Notifications()
    {
        Center.Changed += () => Changed?.Invoke();
    }

    /// <summary>Total de avisos não lidos (um grupo de 5 mensagens conta 5).</summary>
    public static int Unread => Center.UnreadCount;

    /// <summary>Abre o histórico guardado neste PC e passa a gravar as mudanças. Uma vez só, ao abrir o app.</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_persistence is not null) return;
            try
            {
                var settings = AppServices.Settings.Current;
                if (settings.NotificationHistoryKey is not { Length: 32 })
                {
                    settings.NotificationHistoryKey = RandomNumberGenerator.GetBytes(32);
                    AppServices.Settings.Save();
                }
                var store = new NotificationStore(System.IO.Path.Combine(AppInfo.DataDirectory, NotificationStore.FileName), settings.NotificationHistoryKey);
                _persistence = new NotificationPersistence(Center, store);
            }
            catch (Exception exception)
            {
                // Sem o arquivo a central funciona só nesta sessão.
                Log.Warn($"O histórico de notificações não abriu: {exception.Message}");
            }
        }
    }

    /// <summary>Grava o que falta e para de gravar (ao fechar o app).</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            _persistence?.Dispose();
            _persistence = null;
        }
    }

    /// <summary>
    /// Publica um aviso. Sempre entra no histórico; o som e o pop-up (se a política e o limite deixarem) ficam por conta de
    /// quem escuta <see cref="Posted"/>. Devolve o resultado (repetido: nada acontece).
    /// </summary>
    public static NotificationPostResult Post(NotificationRecord record)
    {
        var result = Center.Post(record);
        if (result.IsNew && result.Record is { } posted) Posted?.Invoke(posted, result.Outcome);
        return result;
    }

    /// <summary>Publica (ou substitui) um aviso no formato antigo (versão nova, firewall, rede, informação).</summary>
    public static void Post(Notice notice)
    {
        var update = notice.Kind == NoticeKind.Update;
        lock (Gate)
        {
            if (notice.ActionText is not null && notice.Action is not null) Actions[notice.Id] = (notice.ActionText, notice.Action);
            else Actions.Remove(notice.Id);
        }
        Post(new NotificationRecord
        {
            Id = notice.Id,
            Kind = update ? NotificationKind.Update : NotificationKind.System,
            Title = notice.Title,
            Body = notice.Message,
            TargetType = update ? NotificationTargetType.Updates : NotificationTargetType.None,
        });
    }

    public static void Remove(string id)
    {
        lock (Gate) Actions.Remove(id);
        Center.Remove(id);
    }

    public static bool Contains(string id) => Center.Contains(id);

    public static void MarkAllRead() => Center.MarkAllRead();

    /// <summary>O botão do aviso antigo (ex.: "Configurações"), se ele tiver.</summary>
    public static (string Text, Action Run)? ActionOf(string id)
    {
        lock (Gate) return Actions.TryGetValue(id, out var action) ? action : null;
    }

    /// <summary>Um botão e uma ação para um aviso (ex.: "Assistir", "Mostrar na pasta"). Só vale nesta sessão: não é guardada no disco.</summary>
    public static void SetAction(string id, string text, Action run)
    {
        lock (Gate)
        {
            if (Actions.Count > 200)
            {
                var keep = Center.Snapshot().Select(n => n.Id).ToHashSet();
                foreach (var stale in Actions.Keys.Where(k => !keep.Contains(k)).ToList()) Actions.Remove(stale);
            }
            Actions[id] = (text, run);
        }
    }

    public static string GlyphOf(NotificationKind kind) => kind switch
    {
        NotificationKind.DirectMessage => "",
        NotificationKind.ChannelMessage => "",
        NotificationKind.Mention => "",
        NotificationKind.FriendRequest => "",
        NotificationKind.FriendAccepted => "",
        NotificationKind.RemoteControlRequest => "",
        NotificationKind.IncomingCall => "",
        NotificationKind.MissedCall => "",
        NotificationKind.PersonLive => "",
        NotificationKind.FileReceived => "",
        NotificationKind.Update => "",
        _ => "",
    };

    // ───────────────────────── Para o controle remoto e a chamada ─────────────────────────

    /// <summary>
    /// Alguém pediu para controlar este PC. Crítico: passa pelo Não perturbar (discreto, sem som), nunca é limitado e fica
    /// no topo até ser resolvido. Clicar abre <c>RemoteControlDialog</c>. Devolve o id do aviso.
    /// </summary>
    public static string PostRemoteControlRequest(string requestId, string requesterName, Guid? requesterId = null, string? detail = null)
    {
        var id = RemoteControlId(requestId);
        Post(new NotificationRecord
        {
            Id = id, Kind = NotificationKind.RemoteControlRequest, Critical = true,
            Title = $"{requesterName} pediu para controlar este PC",
            Body = detail ?? "Abra para liberar ou negar.",
            SenderName = requesterName, SenderId = requesterId, TargetType = NotificationTargetType.RemoteControl,
        });
        return id;
    }

    /// <summary>O pedido deixou de estar pendente (liberado, negado, cancelado, a transmissão acabou).</summary>
    public static void ResolveRemoteControlRequest(string requestId, string? outcome = null)
        => Center.Resolve(RemoteControlId(requestId), outcome ?? "Pedido encerrado.");

    /// <summary>Chamada tocando. Crítico, como o pedido de controle. Clicar abre a chamada. Devolve o id do aviso.</summary>
    public static string PostIncomingCall(string callId, string callerName, Guid? callerId = null, string? detail = null)
    {
        var id = CallId(callId);
        Post(new NotificationRecord
        {
            Id = id, Kind = NotificationKind.IncomingCall, Critical = true,
            Title = $"{callerName} está chamando",
            Body = detail ?? "Chamada recebida.",
            SenderName = callerName, SenderId = callerId, TargetType = NotificationTargetType.Call,
        });
        return id;
    }

    /// <summary>
    /// A chamada deixou de tocar. <paramref name="missed"/>: ninguém atendeu, então entra também um aviso "Chamada perdida"
    /// (discreto, sem som) no lugar do que tocava.
    /// </summary>
    public static void ResolveIncomingCall(string callId, bool missed = false, string? callerName = null, Guid? callerId = null)
    {
        var id = CallId(callId);
        var original = Center.Get(id);
        Center.Resolve(id, missed ? "Não atendida." : "Chamada encerrada.");
        if (!missed) return;
        var name = callerName ?? original?.SenderName ?? "Alguém";
        Post(new NotificationRecord
        {
            Id = $"missed:{callId}", Kind = NotificationKind.MissedCall,
            Title = $"Chamada perdida de {name}", Body = string.Empty,
            SenderName = name, SenderId = callerId ?? original?.SenderId, TargetType = NotificationTargetType.None,
            GroupKey = $"missed:{(callerId ?? original?.SenderId)?.ToString("N") ?? name}",
        });
    }

    private static string RemoteControlId(string requestId) => $"remote:{requestId}";
    private static string CallId(string callId) => $"call:{callId}";

    /// <summary>Todas as linhas da central (da mais nova para a mais antiga), com o botão dos avisos antigos.</summary>
    public static List<NoticeItem> Items()
        => Center.Snapshot().Select(n => new NoticeItem(n, ActionOf(n.Id)?.Text)).ToList();

    /// <summary>Atualiza uma coleção ligada à tela com o estado atual (thread da interface).</summary>
    public static void Fill(ObservableCollection<NoticeItem> target)
    {
        target.Clear();
        foreach (var item in Items()) target.Add(item);
    }
}
