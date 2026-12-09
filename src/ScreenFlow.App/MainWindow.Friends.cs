using System.Windows;
using ScreenFlow.App.Pages;
using ScreenFlow.App.Services;

namespace ScreenFlow.App;

/// <summary>(1.7.0) Amigos na janela principal: o aviso de pedido de amizade e o atalho para a lista.</summary>
public partial class MainWindow
{
    /// <summary>Abre a tela inicial na aba (os pedidos esperando resposta ficam em Pendente).</summary>
    public void OpenFriends(HomeTab tab = HomeTab.Available)
    {
        HomePage.ShowTab(tab);
        Navigate(HomePage);
    }
}
