using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Control;

namespace ScreenFlow.App;

/// <summary>
/// (1.8.0) Os pedidos de controle remoto na central de notificações. Ficam aqui, na janela principal, e não na tela de
/// transmitir: ela só existe depois de aberta, e o pedido precisa aparecer em qualquer página, com a janela minimizada ou
/// na bandeja. O aviso é crítico (não passa pelo limite de pop-ups e continua pendente até ser respondido); clicar nele só
/// abre a janela do controle remoto, onde quem transmite escolhe mouse, teclado e controle de jogo um a um: nada é liberado
/// pelo clique no aviso.
/// </summary>
public partial class MainWindow
{
    /// <summary>Pedido pendente por pessoa → id do aviso na central.</summary>
    private readonly Dictionary<Guid, string> _remoteNotices = [];
    private int _remoteNoticeSeq;

    private void InitCriticalNotices()
    {
        var remote = AppServices.RemoteControl;
        remote.RequestArrived += OnRemoteControlRequest;
        remote.Changed += ResolveRemoteNotices;
    }

    private void OnRemoteControlRequest(RemoteControlRequest request)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnRemoteControlRequest(request)); return; }
        if (_cleanedUp) return;
        // Cada pedido (inclusive o mesmo viewer pedindo de novo) é um aviso próprio no sininho.
        var requestId = $"{request.ViewerId:N}-{request.At.ToUnixTimeMilliseconds()}-{++_remoteNoticeSeq}";
        if (_remoteNotices.Remove(request.ViewerId, out var previous)) Notifications.ResolveRemoteControlRequest(RemoteRequestIdOf(previous), "Substituído por um pedido novo.");
        var who = request.IdentityVerified ? "identidade conferida" : "nome não conferido";
        var where = request.Address is { Length: > 0 } address ? $", de {address}" : string.Empty;
        var detail = $"Pediu: {RemoteControlDialog.Describe(request.Scopes)} ({who}{where}). Abra para escolher o que liberar ou recusar.";
        _remoteNotices[request.ViewerId] = Notifications.PostRemoteControlRequest(requestId, request.Name, request.ViewerId, detail);
        // Com a janela do controle remoto aberta o pedido já está na frente: o aviso fica só no histórico, já lido.
        if (RemoteControlDialog.IsOpen) Notifications.Center.MarkRead(_remoteNotices[request.ViewerId]);
    }

    /// <summary>Pedido que saiu da lista de pendentes (liberado, recusado, expirou, a pessoa saiu) deixa de ser pendente na central.</summary>
    private void ResolveRemoteNotices()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ResolveRemoteNotices); return; }
        if (_remoteNotices.Count == 0) return;
        var remote = AppServices.RemoteControl;
        var pending = remote.Pending.Select(r => r.ViewerId).ToHashSet();
        foreach (var (viewer, noticeId) in _remoteNotices.Where(p => !pending.Contains(p.Key)).ToList())
        {
            _remoteNotices.Remove(viewer);
            var last = remote.History.LastOrDefault(e => e.ViewerId == viewer && e.Action != RemoteControlAction.Requested);
            var outcome = last?.Action switch
            {
                RemoteControlAction.Granted => $"Liberado: {RemoteControlDialog.Describe(last.Scopes)}.",
                RemoteControlAction.Denied => "Pedido recusado.",
                RemoteControlAction.RequestExpired => "O pedido expirou sem resposta.",
                RemoteControlAction.CutAll or RemoteControlAction.Revoked => "Controle cortado.",
                _ => "Pedido encerrado (a pessoa saiu da transmissão).",
            };
            Notifications.ResolveRemoteControlRequest(RemoteRequestIdOf(noticeId), outcome);
        }
    }

    /// <summary>O id do pedido a partir do id do aviso ("remote:{pedido}").</summary>
    private static string RemoteRequestIdOf(string noticeId) => noticeId.StartsWith("remote:", StringComparison.Ordinal) ? noticeId["remote:".Length..] : noticeId;
}
