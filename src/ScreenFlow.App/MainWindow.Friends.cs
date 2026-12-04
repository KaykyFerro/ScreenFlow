using System.Windows;
using ScreenFlow.App.Pages;
using ScreenFlow.App.Services;

namespace ScreenFlow.App;

/// <summary>(1.7.0) Amigos na janela principal: o aviso de pedido de amizade e o atalho para a lista.</summary>
public partial class MainWindow
{
    private DateTimeOffset _lastFriendNotice;

    /// <summary>Abre a tela inicial na aba (os pedidos esperando resposta ficam em Pendente).</summary>
    public void OpenFriends(HomeTab tab = HomeTab.Available)
    {
        HomePage.ShowTab(tab);
        Navigate(HomePage);
    }

    /// <summary>Alguém pediu para ser seu amigo: aviso na janela, ou notificação do Windows com o app escondido.</summary>
    private void OnFriendRequest(FriendRow row)
    {
        var now = DateTimeOffset.UtcNow;
        // Alguém mandando pedidos em sequência não vira uma chuva de avisos: a aba Pendente mostra todos.
        if (now - _lastFriendNotice < TimeSpan.FromSeconds(5)) return;
        _lastFriendNotice = now;
        if (IsInBackground)
        {
            TrayNotify($"{row.Name} quer ser seu amigo", "Abra o ScreenFlow para aceitar ou recusar.", () => ShowFromTray(HomePage));
            return;
        }
        Toast($"{row.Name} quer ser seu amigo.", ToastKind.Info, "Ver pedido", () => OpenFriends(HomeTab.Pending));
    }
}
