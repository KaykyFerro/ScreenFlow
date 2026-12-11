using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Windows;

/// <summary>Janela de diálogo no estilo do app: cartão escuro com ícone, título, texto e botões.</summary>
internal static class Dialog
{
    public static Window Create(Window? owner, string glyph, string tileStyle, string title, string message, FrameworkElement? extra,
        string confirmText, string cancelText, Style? confirmStyle, out Button confirm)
    {
        var app = Application.Current;
        var tile = new Border { Style = (Style)app.FindResource(tileStyle), VerticalAlignment = VerticalAlignment.Top };
        tile.Child = new TextBlock { Style = (Style)app.FindResource("Icon"), Text = glyph };

        var close = new Button { Style = (Style)app.FindResource("IconButton"), Content = "", FontSize = 11, Width = 32, Height = 32, MinHeight = 32, IsCancel = false };
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        DockPanel.SetDock(close, Dock.Right);

        var heading = new TextBlock { Text = title, Style = (Style)app.FindResource("Heading"), FontSize = 19, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 9, 8, 0) };
        var header = new DockPanel();
        header.Children.Add(close);
        header.Children.Add(tile);
        header.Children.Add(heading);

        var body = new StackPanel { Margin = new Thickness(28, 24, 28, 26) };
        body.Children.Add(header);
        body.Children.Add(new TextBlock { Text = message, Style = (Style)app.FindResource("Muted"), Margin = new Thickness(60, 6, 0, 0), LineHeight = 21 });
        if (extra is not null)
        {
            extra.Margin = new Thickness(60, 16, 0, 0);
            body.Children.Add(extra);
        }

        confirm = new Button { Content = confirmText, IsDefault = true, MinWidth = 120, Style = confirmStyle ?? (Style)app.FindResource("PrimaryButton") };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
        // (1.6.3) Sem texto para cancelar, só o botão principal (que também fecha com Esc). Antes saíam dois "Fechar".
        if (string.IsNullOrEmpty(cancelText)) confirm.IsCancel = true;
        else buttons.Children.Add(new Button { Content = cancelText, IsCancel = true, MinWidth = 110, Margin = new Thickness(0, 0, 10, 0) });
        buttons.Children.Add(confirm);
        body.Children.Add(buttons);

        var window = new Window
        {
            Title = "ScreenFlow",
            Content = body,
            Width = 470,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner,
            UseLayoutRounding = true,
        };
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 56, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
        });
        System.Windows.Media.TextOptions.SetTextFormattingMode(window, System.Windows.Media.TextFormattingMode.Ideal);
        if (owner is PlayerWindow) window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Themes/Dark.xaml", UriKind.Relative) });
        window.SetResourceReference(Control.BackgroundProperty, "Surface");
        window.SetResourceReference(Control.ForegroundProperty, "Text");
        window.SetResourceReference(Control.FontFamilyProperty, "FontUi");
        window.SetResourceReference(Control.FontSizeProperty, "FontSizeBody");
        window.SourceInitialized += (_, _) => ThemeManager.ApplyFrame(window);
        close.Click += (_, _) => window.DialogResult = false;
        return window;
    }

    public static Window? Usable(Window? owner) => owner is { IsVisible: true } ? owner : null;
}

/// <summary>Pede o PIN quando o anfitrião exige.</summary>
public static class PinDialog
{
    /// <param name="server">(1.4.1) Pela transmissão de um servidor ScreenFlow: pede a senha do servidor, não o PIN.</param>
    public static string? Ask(Window? owner, string host, bool wrongPin, bool server = false)
    {
        var window = Build(owner, host, wrongPin, out var box, server);
        return window.ShowDialog() == true && box.Password.Length > 0 ? box.Password : null;
    }

    /// <summary>Monta a janela do PIN sem abrir (as capturas de tela do CI usam direto).</summary>
    internal static Window Build(Window? owner, string host, bool wrongPin, out PasswordBox passwordBox, bool server = false)
    {
        var box = passwordBox = new PasswordBox { MaxLength = server ? Core.Server.ServerCommandLine.MaxPasswordLength : 32 };
        var hint = new TextBlock
        {
            Text = !wrongPin ? string.Empty
                : server ? "Senha incorreta. Confira com quem cuida do servidor e tente de novo."
                : "PIN incorreto. Confira com quem está transmitindo e tente de novo.",
            Style = (Style)Application.Current.FindResource("Caption"),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = wrongPin ? Visibility.Visible : Visibility.Collapsed,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        var extra = new StackPanel();
        extra.Children.Add(box);
        extra.Children.Add(hint);

        var window = server
            ? Dialog.Create(Dialog.Usable(owner), "", wrongPin ? "IconTilePink" : "IconTileAmber", $"O servidor {host} pede senha",
                "O servidor ScreenFlow tem senha. Ela fica salva em Configurações › Servidor para as próximas vezes.", extra, "Entrar", "Cancelar", null, out var ok)
            : Dialog.Create(Dialog.Usable(owner), "", wrongPin ? "IconTilePink" : "IconTileAmber", $"{host} pede um PIN",
                "Quem está transmitindo protegeu a sessão com um PIN. Peça para essa pessoa e digite aqui.", extra, "Entrar", "Cancelar", null, out ok);
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => box.Focus();
        return window;
    }
}

/// <summary>O nome de um canal novo da sala (1.3.0), ou o nome novo de um canal (1.4.1), com a prévia de como ele vai aparecer.</summary>
public static class ChannelDialog
{
    /// <summary>
    /// Null quando a pessoa cancelou. Com <paramref name="rename"/>, muda o nome desse canal (1.5.0: num servidor por rede,
    /// <paramref name="currentName"/> é o nome que aparece; o canal continua o mesmo).
    /// </summary>
    public static string? Ask(Window? owner, RoomChannelKind kind, RoomChannel? rename = null, bool server = false, string? currentName = null)
    {
        var window = Build(owner, kind, out var box, rename, server, currentName);
        return window.ShowDialog() == true ? box.Text : null;
    }

    /// <summary>Monta a janela do canal sem abrir (as capturas de tela do CI usam direto).</summary>
    internal static Window Build(Window? owner, RoomChannelKind kind, out TextBox nameBox, RoomChannel? rename = null, bool server = false, string? currentName = null)
    {
        var text = kind == RoomChannelKind.Text;
        var shown = rename is null ? null : currentName ?? rename.Name;
        var box = nameBox = new TextBox { MaxLength = 40, Tag = text ? "ex.: campeonato" : "ex.: Valorant", Text = shown ?? string.Empty };
        var preview = new TextBlock { Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 8, 0, 0) };
        var extra = new StackPanel();
        extra.Children.Add(box);
        extra.Children.Add(preview);
        var title = shown is not null ? (text ? $"Mudar o nome de #{shown}" : $"Mudar o nome de {shown}")
            : text ? "Criar canal de texto" : "Criar canal de voz";
        var message = rename is not null
            ? text ? "A conversa do canal vai junto para o nome novo." : "Quem está no canal continua nele com o nome novo."
            : server
                ? text ? "O canal fica guardado no servidor e aparece para todo mundo nele, mesmo com você fora. Qualquer pessoa no servidor pode mudar o nome ou apagar."
                    : "Quem está no canal só ouve quem está nele, como no Discord. Ele fica guardado no servidor, e qualquer pessoa nele pode mudar o nome ou apagar."
            : text ? "O canal aparece para todo mundo da sala enquanto você estiver nela. Quem está no ScreenFlow 1.2 ou mais antigo só vê o #geral."
                : "Quem está no canal só ouve quem está nele, como no Discord. Ele aparece para todo mundo enquanto você estiver na sala (ou enquanto tiver alguém nele).";
        var window = Dialog.Create(Dialog.Usable(owner), rename is not null ? "" : text ? "" : "", "IconTileCyan", title, message,
            extra, rename is not null ? "Mudar o nome" : "Criar canal", "Cancelar", null, out var ok);

        void Update()
        {
            var channel = RoomChannels.Create(kind, box.Text);
            ok.IsEnabled = channel is not null && (shown is null || channel.Name != shown);
            preview.Text = channel is null
                ? box.Text.Trim().Length == 0 ? $"Até {RoomChannels.MaxNameLength} letras." : "Use letras ou números."
                : text ? $"Vai aparecer como #{channel.Name}" : $"Vai aparecer como o canal de voz {channel.Name}";
        }

        box.TextChanged += (_, _) => Update();
        Update();
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        return window;
    }
}

/// <summary>Confirmação de uma ação (trocar de transmissão, atualizar no meio de uma transmissão).</summary>
public static class ConfirmDialog
{
    public static bool Ask(Window? owner, string title, string message, string confirmText, bool danger = false)
    {
        var window = Dialog.Create(Dialog.Usable(owner), danger ? "" : "", danger ? "IconTilePink" : "IconTileViolet", title, message, null,
            confirmText, "Cancelar", danger ? (Style)Application.Current.FindResource("DangerButton") : null, out var ok);
        ok.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true;
    }
}

/// <summary>(1.8.3) O que a pessoa pediu numa janela de enquete: a ação, por quanto tempo (se vale por um tempo) e o texto (canal, nome ou cargo).</summary>
public sealed record AdminPollRequest(AdminAction Action, int Seconds, string Text);

/// <summary>
/// (1.8.3) Escolhe o que a enquete de administração pede sobre uma pessoa (e por quanto tempo, e qual cargo). Devolve o pedido
/// ou null se cancelou; quem chama monta o pedido com <see cref="AdminPolls.Make"/>.
/// </summary>
public static class AdminPollDialog
{
    public static AdminPollRequest? Ask(Window? owner, string name, IReadOnlyList<(AdminAction Action, string? Refusal)> choices, IReadOnlyList<SpaceRole> roles)
    {
        var window = Build(owner, name, choices, roles, out var action, out var duration, out var role);
        if (window.ShowDialog() != true || action.SelectedItem is not ComboBoxItem { Tag: AdminAction chosen }) return null;
        var seconds = AdminPolls.NeedsDuration(chosen) && duration.SelectedItem is ComboBoxItem { Tag: TimeSpan span } ? (int)span.TotalSeconds : 0;
        var text = chosen == AdminAction.GiveRole && role.SelectedItem is ComboBoxItem { Tag: string id } ? id : string.Empty;
        return new AdminPollRequest(chosen, seconds, text);
    }

    internal static ComboBox DurationBox(int selected = 1)
    {
        var durations = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var span in AdminPolls.DurationChoices)
            durations.Items.Add(new ComboBoxItem { Content = $"Por {AdminPollRow.FormatDuration(span)}", Tag = span });
        durations.SelectedIndex = selected;
        return durations;
    }

    internal static TextBlock RulesNote() => new()
    {
        Style = (Style)Application.Current.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
        Text = "Quem pode votar vê a pergunta por 1 minuto. O voto do dono vale 2 pontos e o dos outros 1. Passa com mais da metade dos pontos de quem pode votar; num empate vale o lado do dono.",
    };

    internal static Window Build(Window? owner, string name, IReadOnlyList<(AdminAction Action, string? Refusal)> choices, IReadOnlyList<SpaceRole> roles,
        out ComboBox actionBox, out ComboBox durationBox, out ComboBox roleBox)
    {
        var actions = actionBox = new ComboBox { MinHeight = 34 };
        foreach (var (action, refusal) in choices)
            actions.Items.Add(new ComboBoxItem
            {
                Content = refusal is null ? $"{AdminPolls.Title(action)} {name}" : $"{AdminPolls.Title(action)} {name} (indisponível)",
                Tag = action,
                IsEnabled = refusal is null,
                ToolTip = refusal,
            });
        var durations = durationBox = DurationBox();
        var roleChoice = roleBox = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        foreach (var role in roles) roleChoice.Items.Add(new ComboBoxItem { Content = role.Name, Tag = role.Id });
        roleChoice.SelectedIndex = roles.Count > 0 ? 0 : -1;
        var extra = new StackPanel();
        extra.Children.Add(actions);
        extra.Children.Add(roleChoice);
        extra.Children.Add(durations);
        extra.Children.Add(RulesNote());
        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileAmber", $"Enquete sobre {name}",
            "Escolha o que o servidor vai decidir votando.", extra, "Abrir a enquete", "Cancelar", null, out var ok);
        actions.SelectionChanged += (_, _) =>
        {
            var picked = actions.SelectedItem is ComboBoxItem { Tag: AdminAction a } ? a : (AdminAction?)null;
            ok.IsEnabled = picked is not null;
            durations.Visibility = picked is { } p1 && AdminPolls.NeedsDuration(p1) ? Visibility.Visible : Visibility.Collapsed;
            roleChoice.Visibility = picked == AdminAction.GiveRole ? Visibility.Visible : Visibility.Collapsed;
        };
        actions.SelectedItem = actions.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.IsEnabled);
        ok.IsEnabled = actions.SelectedItem is not null;
        ok.Click += (_, _) => window.DialogResult = true;
        return window;
    }
}

/// <summary>(1.8.3) Enquetes do servidor (não são contra uma pessoa): renomear o servidor, travar um canal, limpar um chat.</summary>
public static class ServerPollDialog
{
    public static AdminPollRequest? Ask(Window? owner, string serverName, IReadOnlyList<string> channels)
    {
        var actions = new ComboBox { MinHeight = 34 };
        foreach (var action in AdminPolls.ServerWide)
        {
            var needsChannel = action != AdminAction.RenameServer;
            actions.Items.Add(new ComboBoxItem
            {
                Content = action switch
                {
                    AdminAction.RenameServer => "Mudar o nome do servidor",
                    AdminAction.LockChannel => "Travar um canal (só o dono e quem gerencia escrevem)",
                    _ => "Limpar um canal (apaga tudo o que já foi dito nele)",
                },
                Tag = action,
                IsEnabled = !needsChannel || channels.Count > 0,
            });
        }
        var channel = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var name in channels) channel.Items.Add(new ComboBoxItem { Content = "# " + name, Tag = name });
        channel.SelectedIndex = channels.Count > 0 ? 0 : -1;
        var newName = new TextBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0), MaxLength = RoomSpace.MaxNameLength, Text = serverName, ToolTip = "O nome novo do servidor" };
        var durations = AdminPollDialog.DurationBox();
        var extra = new StackPanel();
        extra.Children.Add(actions);
        extra.Children.Add(channel);
        extra.Children.Add(newName);
        extra.Children.Add(durations);
        extra.Children.Add(AdminPollDialog.RulesNote());
        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileAmber", $"Enquete do servidor {serverName}",
            "Escolha o que o servidor vai decidir votando.", extra, "Abrir a enquete", "Cancelar", null, out var ok);
        void Sync()
        {
            var picked = actions.SelectedItem is ComboBoxItem { Tag: AdminAction a } ? a : (AdminAction?)null;
            channel.Visibility = picked is AdminAction.LockChannel or AdminAction.ClearChat ? Visibility.Visible : Visibility.Collapsed;
            newName.Visibility = picked == AdminAction.RenameServer ? Visibility.Visible : Visibility.Collapsed;
            durations.Visibility = picked is { } p && AdminPolls.NeedsDuration(p) ? Visibility.Visible : Visibility.Collapsed;
            ok.IsEnabled = picked is not null && (picked != AdminAction.RenameServer || RoomSpace.CleanName(newName.Text).Length > 0);
        }
        actions.SelectionChanged += (_, _) => Sync();
        newName.TextChanged += (_, _) => Sync();
        actions.SelectedItem = actions.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.IsEnabled);
        Sync();
        ok.Click += (_, _) => window.DialogResult = true;
        if (window.ShowDialog() != true || actions.SelectedItem is not ComboBoxItem { Tag: AdminAction chosen }) return null;
        var seconds = AdminPolls.NeedsDuration(chosen) && durations.SelectedItem is ComboBoxItem { Tag: TimeSpan span } ? (int)span.TotalSeconds : 0;
        var text = chosen == AdminAction.RenameServer ? RoomSpace.CleanName(newName.Text) : channel.SelectedItem is ComboBoxItem { Tag: string c } ? c : string.Empty;
        return new AdminPollRequest(chosen, seconds, text);
    }

    /// <summary>Pergunta por quanto tempo a mensagem fica fixada para todos (devolve os segundos, ou null se cancelou).</summary>
    public static int? AskPinDuration(Window? owner)
    {
        var durations = AdminPollDialog.DurationBox(2);
        var extra = new StackPanel();
        extra.Children.Add(durations);
        extra.Children.Add(AdminPollDialog.RulesNote());
        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileAmber", "Fixar para todos",
            "O servidor vota se esta mensagem fica fixada para todo mundo.", extra, "Abrir a enquete", "Cancelar", null, out var ok);
        ok.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true && durations.SelectedItem is ComboBoxItem { Tag: TimeSpan span } ? (int)span.TotalSeconds : null;
    }
}

/// <summary>O que a pessoa pediu na janela "Criar enquete": a ação, a pessoa (se a ação é sobre alguém), o prazo e o texto (canal, nome ou cargo).</summary>
public sealed record NewPollRequest(AdminAction Action, Guid Target, int Seconds, string Text);

/// <summary>
/// (1.8.4) "Criar enquete" do botão "+" do chat: uma janela só para tudo o que o servidor pode decidir votando (silenciar, proibir
/// o chat, expulsar, trocar o dono, dar cargo, renomear o servidor, travar ou limpar um canal). Escolhe a ação, depois quem
/// (ou qual canal, nome, cargo) e por quanto tempo; a janela já diz por que uma combinação não dá.
/// </summary>
public static class NewPollDialog
{
    public static NewPollRequest? Ask(Window? owner, RoomServer server)
    {
        var window = Build(owner, server, out var actions, out var people, out var duration, out var channel, out var role, out var newName);
        if (window.ShowDialog() != true || actions.SelectedItem is not ComboBoxItem { Tag: AdminAction chosen }) return null;
        var target = AdminPolls.HasPersonTarget(chosen) && people.SelectedItem is ComboBoxItem { Tag: Guid id } ? id : Guid.Empty;
        var seconds = AdminPolls.NeedsDuration(chosen) && duration.SelectedItem is ComboBoxItem { Tag: TimeSpan span } ? (int)span.TotalSeconds : 0;
        return new NewPollRequest(chosen, target, seconds, TextOf(chosen, channel, role, newName));
    }

    private static string TextOf(AdminAction action, ComboBox channel, ComboBox role, TextBox newName) => action switch
    {
        AdminAction.RenameServer => RoomSpace.CleanName(newName.Text),
        AdminAction.GiveRole => role.SelectedItem is ComboBoxItem { Tag: string id } ? id : string.Empty,
        AdminAction.LockChannel or AdminAction.ClearChat => channel.SelectedItem is ComboBoxItem { Tag: string c } ? c : string.Empty,
        _ => string.Empty,
    };

    internal static Window Build(Window? owner, RoomServer server, out ComboBox actionBox, out ComboBox peopleBox, out ComboBox durationBox,
        out ComboBox channelBox, out ComboBox roleBox, out TextBox nameBox)
    {
        var actions = actionBox = new ComboBox { MinHeight = 34 };
        foreach (var action in AdminPolls.All.Concat(AdminPolls.ServerWide))
            actions.Items.Add(new ComboBoxItem { Content = Label(action), Tag = action });

        var persons = peopleBox = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var (id, name) in server.PollPeople()) persons.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        persons.SelectedIndex = persons.Items.Count > 0 ? 0 : -1;

        var channels = channelBox = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var name in server.PollableChannels()) channels.Items.Add(new ComboBoxItem { Content = "# " + name, Tag = name });
        channels.SelectedIndex = channels.Items.Count > 0 ? 0 : -1;

        var roleList = server.GiveableRoles();
        var roles = roleBox = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var item in roleList) roles.Items.Add(new ComboBoxItem { Content = item.Name, Tag = item.Id });
        roles.SelectedIndex = roleList.Count > 0 ? 0 : -1;

        var rename = nameBox = new TextBox { MinHeight = 34, Margin = new Thickness(0, 10, 0, 0), MaxLength = RoomSpace.MaxNameLength, Text = server.DisplayName, ToolTip = "O nome novo do servidor" };
        var durations = durationBox = AdminPollDialog.DurationBox();

        var problem = new TextBlock { Style = (Style)Application.Current.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        problem.SetResourceReference(TextBlock.ForegroundProperty, "Amber");

        var extra = new StackPanel();
        extra.Children.Add(actions);
        extra.Children.Add(persons);
        extra.Children.Add(roles);
        extra.Children.Add(channels);
        extra.Children.Add(rename);
        extra.Children.Add(durations);
        extra.Children.Add(problem);
        extra.Children.Add(AdminPollDialog.RulesNote());
        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileAmber", $"Criar enquete em {server.DisplayName}",
            "Escolha o que o servidor vai decidir votando.", extra, "Abrir a enquete", "Cancelar", null, out var ok);

        void Sync()
        {
            var picked = actions.SelectedItem is ComboBoxItem { Tag: AdminAction a } ? a : (AdminAction?)null;
            var person = picked is { } p0 && AdminPolls.HasPersonTarget(p0);
            persons.Visibility = person ? Visibility.Visible : Visibility.Collapsed;
            roles.Visibility = picked == AdminAction.GiveRole ? Visibility.Visible : Visibility.Collapsed;
            channels.Visibility = picked is AdminAction.LockChannel or AdminAction.ClearChat ? Visibility.Visible : Visibility.Collapsed;
            rename.Visibility = picked == AdminAction.RenameServer ? Visibility.Visible : Visibility.Collapsed;
            durations.Visibility = picked is { } p1 && AdminPolls.NeedsDuration(p1) ? Visibility.Visible : Visibility.Collapsed;
            string? why = null;
            if (picked is not { } action) why = "Escolha o que o servidor vai votar.";
            else if (person && persons.SelectedItem is not ComboBoxItem { Tag: Guid }) why = "Não tem mais ninguém online no servidor para ser o alvo.";
            else
            {
                var target = person && persons.SelectedItem is ComboBoxItem { Tag: Guid id } ? id : Guid.Empty;
                why = server.PollRefusalFor(action, target, TextOf(action, channels, roles, rename));
            }
            problem.Text = why ?? string.Empty;
            problem.Visibility = why is null ? Visibility.Collapsed : Visibility.Visible;
            ok.IsEnabled = why is null;
        }
        actions.SelectionChanged += (_, _) => Sync();
        persons.SelectionChanged += (_, _) => Sync();
        roles.SelectionChanged += (_, _) => Sync();
        channels.SelectionChanged += (_, _) => Sync();
        rename.TextChanged += (_, _) => Sync();
        actions.SelectedIndex = 0;
        Sync();
        ok.Click += (_, _) => window.DialogResult = true;
        return window;
    }

    private static string Label(AdminAction action) => action switch
    {
        AdminAction.RenameServer => "Mudar o nome do servidor",
        AdminAction.LockChannel => "Travar um canal (só o dono e quem gerencia escrevem)",
        AdminAction.ClearChat => "Limpar um canal (apaga tudo o que já foi dito nele)",
        AdminAction.GiveRole => "Dar um cargo a uma pessoa",
        _ => $"{AdminPolls.Title(action)}…",
    };
}
