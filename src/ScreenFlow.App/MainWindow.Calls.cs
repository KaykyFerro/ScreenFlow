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

    /// <summary>Liga a janela da chamada ao <see cref="CallService"/>. Chamado uma vez pelo próprio serviço.</summary>
    internal void InitCalls()
    {
        if (_callsReady) return;
        _callsReady = true;
        var calls = AppServices.Call;
        calls.CallStateChanged += () => Dispatcher.BeginInvoke(() => (_callWindow ??= new CallWindow(this)).Refresh());
        calls.ShellRequested += () => Dispatcher.BeginInvoke(() => (_callWindow ??= new CallWindow(this)).Refresh());
        calls.CallMissed += record => Toast(record.Summary, ToastKind.Warning, "Abrir conversa", () => OpenConversation(record.Peer));
        calls.CallEnded += record =>
        {
            if (record.Result == CallResult.Failed && calls.LastFailure is { } why) Toast($"A chamada falhou: {why}", ToastKind.Warning);
        };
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
