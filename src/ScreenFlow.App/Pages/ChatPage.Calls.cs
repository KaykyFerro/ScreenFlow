using System.Windows;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>(1.8.0) Os botões de chamada no cabeçalho da conversa privada.</summary>
public partial class ChatPage
{
    private bool _callHooked;

    /// <summary>Mostra "Ligar" e "Criar sala privada" (ou "Convidar para a sala") só na conversa privada aberta.</summary>
    private void UpdateCallButtons()
    {
        if (!IsInitialized) return;
        var calls = AppServices.Call;
        if (!_callHooked)
        {
            _callHooked = true;
            calls.CallStateChanged += () => Dispatcher.BeginInvoke(UpdateCallButtons);
        }
        var row = DirectMode ? AppServices.Direct.Current : null;
        var visible = row is { HasKey: true } && calls.IsAvailable;
        CallButton.Visibility = RoomCallButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        var hostingRoom = calls.Current is { Kind: CallKind.Room, IsHost: true, Machine.IsLive: true };
        CallButton.IsEnabled = !calls.InCall;
        CallButton.ToolTip = calls.InCall ? "Você já está numa chamada" : $"Ligar para {row!.Name} (chamada de voz cifrada)";
        RoomCallButton.Content = hostingRoom ? "👥 Convidar para a sala" : "👥 Criar sala privada";
        RoomCallButton.IsEnabled = hostingRoom || !calls.InCall;
        RoomCallButton.ToolTip = hostingRoom ? $"Convida {row!.Name} para a sala privada que você criou" : $"Cria uma sala privada de voz e convida {row!.Name}";
    }

    private void CallButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppServices.Direct.Current is not { } row) return;
        if (AppServices.Call.Dial(row.Id, row.Name) is { } problem) _shell.Toast(problem, ToastKind.Warning);
    }

    private void RoomCallButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppServices.Direct.Current is not { } row) return;
        var calls = AppServices.Call;
        string? problem;
        if (calls.Current is { Kind: CallKind.Room, IsHost: true, Machine.IsLive: true }) problem = calls.Invite(row.Id, row.Name);
        else
        {
            problem = calls.StartRoom($"Sala de {AppServices.Room.SelfName}", row.Id);
            if (problem is null && calls.Invite(row.Id, row.Name) is { } inviteProblem) problem = inviteProblem;
        }
        if (problem is not null) _shell.Toast(problem, ToastKind.Warning);
    }
}
