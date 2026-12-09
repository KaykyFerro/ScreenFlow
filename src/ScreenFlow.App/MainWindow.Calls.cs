using System.Windows;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App;

/// <summary>
/// (1.8.0) As chamadas privadas na janela principal: a janela da chamada (recebida, chamando, em andamento) e os avisos de
/// chamada perdida. Ligado por <see cref="CallService"/> quando as chamadas abrem (<see cref="InitCalls"/>); a central de
/// notificações pode assumir o aviso de chamada perdida assinando <c>AppServices.Call.CallMissed</c>.
/// </summary>
public partial class MainWindow
{
    private CallWindow? _callWindow;
    private bool _callsReady;
    /// <summary>Chamada recebida que está com aviso pendente na central.</summary>
    private Guid? _ringingCall;

    /// <summary>Liga a janela da chamada ao <see cref="CallService"/>. Chamado uma vez pelo próprio serviço.</summary>
    internal void InitCalls()
    {
        if (_callsReady) return;
        _callsReady = true;
        var calls = AppServices.Call;
        calls.CallStateChanged += () => Dispatcher.BeginInvoke(() => (_callWindow ??= new CallWindow(this)).Refresh());
        calls.ShellRequested += () => Dispatcher.BeginInvoke(() => (_callWindow ??= new CallWindow(this)).Refresh());
        // A chamada recebida é um aviso crítico da central (aparece em segundo plano, minimizado e na bandeja); deixa de
        // ser pendente quando é atendida, recusada ou acaba. Não atendida vira "Chamada perdida" na central.
        calls.IncomingCall += info => Dispatcher.BeginInvoke(() =>
        {
            _ringingCall = info.CallId;
            Notifications.PostIncomingCall(info.CallId.ToString("N"), info.Name, info.Peer,
                info.IsRoom ? $"Convite para a sala privada{(info.Title is { Length: > 0 } title ? $" \u201c{title}\u201d" : string.Empty)}." : "Chamada privada.");
        });
        calls.CallStateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (_ringingCall is not { } id) return;
            if (calls.Current is { } current && current.Id == id && current.State is CallState.Ringing or CallState.Calling) return;
            // Saiu do toque: atendida, recusada ou encerrada. A perdida é tratada em CallMissed (que vem antes de CallEnded).
            if (calls.Current is { } now && now.Id == id) { Notifications.ResolveIncomingCall(id.ToString("N")); _ringingCall = null; }
        });
        calls.CallMissed += record => Dispatcher.BeginInvoke(() =>
        {
            Notifications.ResolveIncomingCall(record.CallId.ToString("N"), missed: true, record.Name, record.Peer);
            if (_ringingCall == record.CallId) _ringingCall = null;
        });
        calls.CallEnded += record => Dispatcher.BeginInvoke(() =>
        {
            if (_ringingCall == record.CallId) { Notifications.ResolveIncomingCall(record.CallId.ToString("N")); _ringingCall = null; }
            if (record.Result == CallResult.Failed && calls.LastFailure is { } why) Toast($"A chamada falhou: {why}", ToastKind.Warning);
        });
        Closed += (_, _) => _callWindow?.Close();
    }

    /// <summary>Traz a chamada (a voz no centro da janela) para a frente.</summary>
    internal void ShowCallPage()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        OpenCall();
    }
}
