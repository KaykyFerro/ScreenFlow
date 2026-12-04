using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>Quais pessoas e transmissões aparecem na tela inicial.</summary>
public enum HomeTab
{
    Available,
    All,
    Pending,
    Streams,
    Add,
}

/// <summary>
/// (1.7.0) A tela inicial: seus amigos (disponíveis, todos, pedidos), as transmissões encontradas nas redes, quem você
/// pode adicionar e, ao lado, o que os amigos estão fazendo agora.
/// </summary>
public partial class HomePage : UserControl, IShellPage
{
    private readonly MainWindow _shell;
    private HomeTab _tab = HomeTab.Available;
    private bool _refreshQueued;
    private bool _wide = true;

    public HomePage(MainWindow shell)
    {
        _shell = shell;
        InitializeComponent();
        var direct = AppServices.Direct;
        direct.FriendsChanged += QueueRefresh;
        AppServices.Room.Changed += QueueRefresh;
        AppServices.Room.HostsChanged += QueueRefresh;
        // Voltou para a tela (a chamada saiu do centro, por exemplo): monta com o que mudou enquanto estava escondida.
        IsVisibleChanged += (_, _) => QueueRefresh();
        Refresh();
    }

    public void OnShown() => Refresh();

    /// <summary>(1.7.1) A aba aberta (o Início marca "Assistir transmissões" na coluna quando é a de transmissões).</summary>
    public HomeTab Tab => _tab;

    /// <summary>Abre numa aba (o aviso de pedido de amizade abre em Pendente).</summary>
    public void ShowTab(HomeTab tab)
    {
        var button = tab switch
        {
            HomeTab.All => TabAll,
            HomeTab.Pending => TabPending,
            HomeTab.Streams => TabStreams,
            HomeTab.Add => TabAdd,
            _ => TabAvailable,
        };
        if (button.IsChecked == true) Refresh();
        else button.IsChecked = true;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        _tab = Enum.TryParse<HomeTab>((sender as FrameworkElement)?.Tag as string, out var tab) ? tab : HomeTab.Available;
        SearchBox.Text = string.Empty;
        SearchBox.Tag = _tab == HomeTab.Add ? "Buscar pelo nome" : "Buscar";
        Refresh();
        _shell.ChatPage.UpdateHomeNav();
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsInitialized) Refresh();
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Janela estreita: o "Ativo agora" sai para sobrar espaço para a lista.
        var wide = ActualWidth >= 820;
        if (wide == _wide) return;
        _wide = wide;
        ActiveColumn.Width = wide ? new GridLength(300) : new GridLength(0);
        ActivePanel.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QueueRefresh()
    {
        // Fora da tela não monta nada (a sala muda a cada presença): OnShown monta de novo ao abrir.
        if (_refreshQueued || !IsVisible) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _refreshQueued = false;
            Refresh();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ───────────────────────── Montar a tela ─────────────────────────

    private void Refresh()
    {
        if (!IsInitialized) return;
        var direct = AppServices.Direct;
        var friends = direct.Friends.Where(f => f.IsFriend).ToList();
        var incoming = direct.Friends.Count(f => f.IsIncoming);
        var online = friends.Count(f => f.IsOnline);
        PendingCount.Text = incoming > 99 ? "99+" : incoming.ToString();
        PendingBadge.Visibility = incoming > 0 ? Visibility.Visible : Visibility.Collapsed;
        SubtitleText.Text = friends.Count == 0
            ? "Adicione amigos para ver quando eles transmitem ou entram na voz, e mandar mensagem."
            : $"{online} de {friends.Count} {(friends.Count == 1 ? "amigo" : "amigos")} online agora.";

        var filter = SearchBox.Text.Trim();
        bool Match(string name) => filter.Length == 0 || name.Contains(filter, StringComparison.CurrentCultureIgnoreCase);

        FriendList.Visibility = StreamList.Visibility = SuggestionList.Visibility = Visibility.Collapsed;
        var shown = 0;
        switch (_tab)
        {
            case HomeTab.Available:
            case HomeTab.All:
            {
                var list = friends.Where(f => (_tab == HomeTab.All || f.IsOnline) && Match(f.Name))
                    .OrderByDescending(f => f.IsOnline).ThenByDescending(f => f.IsLive).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                FriendList.ItemsSource = list;
                FriendList.Visibility = Visibility.Visible;
                shown = list.Count;
                ListHeader.Text = _tab == HomeTab.All ? $"Todos os amigos — {list.Count}" : $"Online — {list.Count}";
                SetEmpty(shown == 0, "",
                    friends.Count == 0 ? "Nenhum amigo ainda" : filter.Length > 0 ? "Ninguém com esse nome" : "Nenhum amigo online agora",
                    friends.Count == 0 ? "Peça amizade a alguém das suas salas na aba Adicionar amigo. Quando a pessoa aceitar, ela fica aqui." : filter.Length > 0 ? "Confira o nome ou limpe a busca." : "Quando um amigo abrir o ScreenFlow numa das suas redes, ele aparece aqui.");
                break;
            }
            case HomeTab.Pending:
            {
                var list = direct.Friends.Where(f => !f.IsFriend && Match(f.Name))
                    .OrderBy(f => f.State == FriendState.Incoming ? 0 : f.State == FriendState.Outgoing ? 1 : 2).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                FriendList.ItemsSource = list;
                FriendList.Visibility = Visibility.Visible;
                shown = list.Count;
                ListHeader.Text = $"Pendentes — {list.Count}";
                SetEmpty(shown == 0, "", "Nenhum pedido pendente", "Pedidos de amizade recebidos e enviados aparecem aqui, junto com quem você bloqueou.");
                break;
            }
            case HomeTab.Streams:
            {
                var list = LiveStreams().Where(s => Match(s.Name)).ToList();
                StreamList.ItemsSource = list;
                StreamList.Visibility = Visibility.Visible;
                shown = list.Count;
                ListHeader.Text = $"Transmissões encontradas na rede agora — {list.Count}";
                SetEmpty(shown == 0, "", "Ninguém está transmitindo agora",
                    "Quando alguém das suas redes (Radmin, Tailscale ou servidores) começar a transmitir, aparece aqui com o selo da rede.");
                break;
            }
            default:
            {
                var list = direct.Suggestions().Where(p => Match(p.Name)).ToList();
                SuggestionList.ItemsSource = list;
                SuggestionList.Visibility = Visibility.Visible;
                shown = list.Count;
                ListHeader.Text = list.Count == 0 ? string.Empty : $"Pessoas nas suas salas — {list.Count}";
                SetEmpty(shown == 0, "", filter.Length > 0 ? "Ninguém com esse nome" : "Ninguém para adicionar agora",
                    filter.Length > 0 ? "Só aparece quem está online nas suas redes e servidores, com o ScreenFlow 1.5.0 ou mais novo."
                        : "Para pedir amizade, a pessoa precisa estar online numa sala ou servidor seu. Entre numa rede e volte aqui.");
                break;
            }
        }

        var active = friends.Where(f => f.IsActive).OrderByDescending(f => f.IsLive).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        // (1.7.1) Quem está no mesmo canal de voz aparece em bolinhas no cartão, como na prévia.
        foreach (var friend in active)
            friend.VoiceMates = AppServices.Room.AllServers.SelectMany(s => s.VoiceChannels)
                .FirstOrDefault(c => c.Members.Any(m => m.Id == friend.Id))?.Members.Take(8).ToList() ?? [];
        ActiveList.ItemsSource = active;
        ActiveEmpty.Visibility = active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetEmpty(bool show, string glyph, string title, string text)
    {
        EmptyState.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        EmptyGlyph.Text = glyph;
        EmptyTitle.Text = title;
        EmptyText.Text = text;
    }

    /// <summary>Quem está transmitindo em qualquer das suas salas e servidores (uma linha por pessoa).</summary>
    private static List<HomeStreamRow> LiveStreams()
    {
        var self = AppServices.Room.SelfId;
        var friends = AppServices.Direct.Friends.Where(f => f.IsFriend).Select(f => f.Id).ToHashSet();
        return AppServices.Room.AllServers.SelectMany(s => s.People)
            .Where(p => p.IsLive && p.Id != self)
            .DistinctBy(p => p.Id)
            .Select(p => new HomeStreamRow(p, friends.Contains(p.Id)))
            .OrderByDescending(r => r.IsFriend).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // ───────────────────────── Ações ─────────────────────────

    private static FriendRow? RowOf(object sender) => (sender as FrameworkElement)?.Tag as FriendRow;

    private void Message_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) _shell.OpenDirect(row.Id, row.Name);
    }

    private void WatchFriend_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.Person is { } person) _shell.WatchPerson(person);
    }

    private void WatchStream_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is HomeStreamRow { Person: { } person }) _shell.WatchPerson(person);
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        // (1.7.0) Pedido com o nome de alguém que você já conhece: só aceita depois de ver o código de segurança.
        if (row.HasNameWarning)
        {
            var code = AppServices.Direct.SafetyCode(row.Id);
            var message = $"{row.NameWarning} O nome não prova quem é: qualquer um pode escolher \"{row.Name}\"."
                + (code is null ? "" : $" Confira com a pessoa, por voz ou pessoalmente, se o código de segurança dela é {code} antes de aceitar.");
            if (!Windows.ConfirmDialog.Ask(Window.GetWindow(this), "Aceitar este pedido?", message, "Aceitar mesmo assim", danger: true)) return;
        }
        AppServices.Direct.AcceptFriend(row.Id);
        _shell.Toast($"{row.Name} agora é seu amigo.", ToastKind.Success);
    }

    private void End_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) AppServices.Direct.EndFriend(row.Id);
    }

    private void Unblock_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) AppServices.Direct.UnblockFriend(row.Id);
    }

    private void SendRequest_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RoomPersonRow person) return;
        if (AppServices.Direct.RequestFriend(person.Id, person.Name) is { } problem)
        {
            _shell.Toast(problem, ToastKind.Warning);
            return;
        }
        _shell.Toast($"Pedido enviado para {person.Name}. Quando ela aceitar, aparece na sua lista.", ToastKind.Success);
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row || sender is not FrameworkElement target) return;
        var menu = new ContextMenu { PlacementTarget = target };
        if (row.IsFriend)
        {
            menu.Items.Add(MenuItemFor("Mandar mensagem", () => _shell.OpenDirect(row.Id, row.Name)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItemFor("Desfazer a amizade", () => AppServices.Direct.EndFriend(row.Id), danger: true));
        }
        menu.Items.Add(MenuItemFor("Bloquear pedidos desta pessoa", () => AppServices.Direct.BlockFriend(row.Id), danger: true));
        menu.IsOpen = true;
    }

    private static MenuItem MenuItemFor(string text, Action action, bool danger = false)
    {
        var item = new MenuItem { Header = text };
        if (danger) item.SetResourceReference(ForegroundProperty, "Danger");
        item.Click += (_, _) => action();
        return item;
    }
}

/// <summary>(1.7.0) Uma transmissão encontrada na rede, para a aba Transmissões.</summary>
public sealed class HomeStreamRow
{
    public HomeStreamRow(RoomPersonRow person, bool isFriend)
    {
        Person = person;
        IsFriend = isFriend;
        NetworkLabel = person is { ViaServer: false, WatchAddress: { } address } && IPAddress.TryParse(address, out var ip) ? FriendRow.NetworkOf(ip) : string.Empty;
    }

    public RoomPersonRow Person { get; }
    public Guid Id => Person.Id;
    public AvatarColors Avatar => Person.Avatar;
    public string Name => Person.Name;
    public string Initial => Person.Initial;
    public ImageSource? Photo => Person.Photo;
    public bool IsFriend { get; }
    public string NetworkLabel { get; }
    public bool HasNetwork => NetworkLabel.Length > 0;
    public string ActionText => Person.ActionText;
    public string Detail => Person.StatusText;
}
