using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Windows;

/// <summary>Ajudas de visual dos popups de presença (cores do tema, cartão com sombra).</summary>
internal static class PresenceUi
{
    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    public static TextBlock Text(string text, string style = "Body", double size = 0, string? brush = null, FontWeight? weight = null)
    {
        var block = new TextBlock { Text = text, Style = Style(style), TextTrimming = TextTrimming.CharacterEllipsis };
        if (size > 0) block.FontSize = size;
        if (weight is { } w) block.FontWeight = w;
        if (brush is not null) block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    public static Ellipse Dot(UserStatus status, double size = 10)
    {
        var dot = new Ellipse { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(Shape.FillProperty, AvatarView.StatusBrushKey(status));
        return dot;
    }

    /// <summary>Um popup no estilo do mixer: cartão elevado com borda e sombra, que fecha ao clicar fora.</summary>
    public static Popup Popup(FrameworkElement anchor, PlacementMode placement, UIElement content, double width)
    {
        var card = new Border { Width = width, Margin = new Thickness(14, 8, 14, 18), CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1), Child = content };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        card.Effect = new DropShadowEffect { BlurRadius = 32, ShadowDepth = 8, Direction = 270, Opacity = 0.45, Color = Colors.Black };
        // (1.7.2) O popup herda a fonte do botão que o abre: num botão de ícone, o texto saía em quadradinhos.
        card.SetResourceReference(TextElement.FontFamilyProperty, "FontUi");
        return new Popup { PlacementTarget = anchor, Placement = placement, StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade, Child = card };
    }

    public static Border Divider()
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
        line.SetResourceReference(Border.BackgroundProperty, "Border");
        return line;
    }
}

/// <summary>(1.7.0) A janela para escrever o status personalizado: texto curto, com escolha rápida de emoji.</summary>
internal static class CustomStatusDialog
{
    private static readonly string[] Quick = ["🎮", "🎧", "💻", "📚", "🍕", "😴", "🔥", "🎬"];

    public static void Show(Window? owner)
    {
        var presence = AppServices.Presence;
        var stack = new StackPanel();
        var box = new TextBox { MaxLength = UserStatuses.MaxCustomLength * 2, Text = presence.CustomStatus };
        stack.Children.Add(box);
        var emojis = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var emoji in Quick)
        {
            var button = new Button { Content = emoji, Style = PresenceUi.Style("GhostButton"), MinWidth = 38, Padding = new Thickness(6, 4, 6, 4) };
            var picked = emoji;
            button.Click += (_, _) =>
            {
                var text = box.Text.Trim();
                box.Text = picked + (text.Length > 0 ? " " + text : string.Empty);
                box.CaretIndex = box.Text.Length;
                box.Focus();
            };
            emojis.Children.Add(button);
        }
        stack.Children.Add(emojis);
        var hint = PresenceUi.Text($"Até {UserStatuses.MaxCustomLength} letras. Aparece ao lado do seu nome para quem está nas suas salas e servidores. Some com o status Invisível.", "Caption", brush: "TextSubtle");
        hint.TextWrapping = TextWrapping.Wrap;
        hint.TextTrimming = TextTrimming.None;
        hint.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(hint);
        var window = Dialog.Create(Dialog.Usable(owner), "\uE70F", "IconTileCyan", "Status personalizado",
            "Conte o que você está fazendo ou como está.", stack, "Salvar", "Cancelar", null, out var ok);
        ok.Click += (_, _) => window.DialogResult = true;
        var clear = new Button { Content = "Limpar o status", Style = PresenceUi.Style("GhostButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        clear.Click += (_, _) => { box.Text = string.Empty; window.DialogResult = true; };
        stack.Children.Add(clear);
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        if (window.ShowDialog() == true) presence.SetCustomStatus(box.Text);
    }
}

/// <summary>(1.7.0) O menu do perfil, no canto do menu: escolher o status e abrir as configurações de presença.</summary>
internal static class StatusMenu
{
    public static Popup Show(FrameworkElement anchor, Window owner, Action editProfile)
    {
        var presence = AppServices.Presence;
        var panel = new StackPanel { Margin = new Thickness(12, 12, 12, 10) };
        Popup? popup = null;

        var header = new DockPanel { Margin = new Thickness(4, 0, 4, 6) };
        var avatar = new AvatarView { Width = 40, Height = 40, Status = presence.Effective, Colors = AvatarColors.For(AppServices.Room.SelfId),
            Initial = AvatarColors.Initial(AppServices.Settings.Current.DeviceName), Photo = AppServices.Room.SelfPhoto };
        avatar.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, 16.0);
        DockPanel.SetDock(avatar, Dock.Left);
        var names = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(PresenceUi.Text(AppServices.Settings.Current.DeviceName, "Heading", 14.5));
        names.Children.Add(PresenceUi.Text(presence.Summary, "Caption", brush: "TextMuted"));
        header.Children.Add(avatar);
        header.Children.Add(names);
        panel.Children.Add(header);
        panel.Children.Add(PresenceUi.Divider());

        foreach (var status in new[] { UserStatus.Available, UserStatus.Idle, UserStatus.DoNotDisturb, UserStatus.Invisible })
        {
            var chosen = presence.Chosen == status;
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var dot = PresenceUi.Dot(status, 12);
            dot.Margin = new Thickness(0, 0, 12, 0);
            row.Children.Add(dot);
            var text = new StackPanel();
            text.Children.Add(PresenceUi.Text(UserStatuses.Label(status), "Body", 13.5, weight: FontWeights.SemiBold));
            text.Children.Add(PresenceUi.Text(UserStatuses.Description(status), "Caption", brush: "TextSubtle"));
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            if (chosen)
            {
                var check = PresenceUi.Text("\uE73E", "Icon", 13, "Accent");
                check.Style = PresenceUi.Style("Icon");
                check.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                check.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(check, 2);
                row.Children.Add(check);
            }
            var button = new Button { Content = row, Style = PresenceUi.Style("GhostButton"), HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 1, 0, 1) }.WithName($"Status: {UserStatuses.Label(status)}");
            var picked = status;
            button.Click += (_, _) =>
            {
                popup!.IsOpen = false;
                presence.SetStatus(picked);
            };
            panel.Children.Add(button);
        }

        panel.Children.Add(PresenceUi.Divider());
        panel.Children.Add(MenuButton(presence.CustomStatus.Length > 0 ? $"Status: {presence.CustomStatus}" : "Definir um status personalizado…", () =>
        {
            popup!.IsOpen = false;
            CustomStatusDialog.Show(owner);
        }));
        panel.Children.Add(MenuButton("Editar nome e foto", () => { popup!.IsOpen = false; editProfile(); }));
        panel.Children.Add(MenuButton("Atividade, atalhos e avisos…", () =>
        {
            popup!.IsOpen = false;
            PresenceSettingsDialog.Show(owner);
        }));

        popup = PresenceUi.Popup(anchor, PlacementMode.Top, panel, 320);
        popup.IsOpen = true;
        return popup;
    }

    private static Button MenuButton(string text, Action click)
    {
        var button = new Button { Content = text, Style = PresenceUi.Style("GhostButton"), HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 1, 0, 1) };
        button.Click += (_, _) => click();
        return button;
    }

    private static Button WithName(this Button button, string name)
    {
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        return button;
    }
}

/// <summary>O que o cartão de perfil mostra de alguém. Quem chama (chat, lista de membros, voz) escolhe o que oferecer.</summary>
public sealed record ProfileCardData(
    Guid Id, string Name, ImageSource? Photo, UserStatus Status, string? Activity, string? VoiceChannel, string? LiveText,
    DateTimeOffset? Since, bool IsMe, Action? Message = null, Action? Watch = null, string? Role = null, string? CustomStatus = null)
{
    /// <summary>O cartão de alguém da lista de pessoas da sala.</summary>
    public static ProfileCardData From(RoomPersonRow person, Action? message = null, Action? watch = null, string? role = null)
        => new(person.Id, person.Name, person.Photo, person.Presence, person.Activity, person.VoiceChannel,
            person.IsLive ? person.LiveDescription : null, person.Since, false,
            person.CanMessage ? message : null, person.IsLive ? watch : null, role, person.CustomStatus);

    /// <summary>O seu próprio cartão.</summary>
    public static ProfileCardData Self()
    {
        var presence = AppServices.Presence;
        return new ProfileCardData(AppServices.Room.SelfId, AppServices.Settings.Current.DeviceName, AppServices.Room.SelfPhoto, presence.Effective,
            presence.PublishedActivity, AppServices.Room.VoiceChannel, null, null, true, CustomStatus: presence.CustomStatus is { Length: > 0 } mine ? mine : null);
    }
}

/// <summary>(1.7.0) O cartão de perfil que abre ao clicar numa pessoa: foto, status, atividade, voz e ações.</summary>
public static class ProfileCard
{
    public static Popup Show(FrameworkElement anchor, ProfileCardData data, PlacementMode placement = PlacementMode.Left)
    {
        Popup? popup = null;
        var panel = new StackPanel { Margin = new Thickness(18, 18, 18, 16) };

        var top = new DockPanel();
        var avatar = new AvatarView { Width = 64, Height = 64, Colors = AvatarColors.For(data.Id), Initial = AvatarColors.Initial(data.Name), Photo = data.Photo, Status = data.Status };
        avatar.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, 24.0);
        DockPanel.SetDock(avatar, Dock.Left);
        var who = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(PresenceUi.Text(data.IsMe ? $"{data.Name} (você)" : data.Name, "Title", 18));
        var statusLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        statusLine.Children.Add(PresenceUi.Dot(data.Status, 9));
        var statusText = PresenceUi.Text(UserStatuses.Label(data.Status), "Caption", brush: "TextMuted");
        statusText.Margin = new Thickness(7, 0, 0, 0);
        statusLine.Children.Add(statusText);
        who.Children.Add(statusLine);
        if (data.CustomStatus is { Length: > 0 } custom)
        {
            var customText = PresenceUi.Text(custom, "Body", 13);
            customText.Margin = new Thickness(0, 4, 0, 0);
            who.Children.Add(customText);
        }
        top.Children.Add(avatar);
        top.Children.Add(who);
        panel.Children.Add(top);

        if (data.Role is { Length: > 0 } role) panel.Children.Add(Fact("Cargo", role));
        if (data.LiveText is { } live) panel.Children.Add(Fact("Ao vivo", live));
        if (data.Activity is { Length: > 0 } activity) panel.Children.Add(Fact(data.IsMe ? "Mostrando" : "Usando agora", activity));
        if (data.VoiceChannel is { Length: > 0 } voice) panel.Children.Add(Fact("Na voz", Core.Room.CallChannels.IsCall(voice) ? "chamada privada" : voice));
        if (data.Since is { } since)
        {
            var local = since.ToLocalTime();
            panel.Children.Add(Fact("Na sala desde", local.Date == DateTime.Today ? $"hoje, {local:HH:mm}" : $"{local:dd/MM HH:mm}"));
        }

        // WrapPanel: com Mensagem, Assistir e Fechar juntos o último botão ficava cortado na largura do cartão.
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        if (data.Message is { } message)
        {
            var button = new Button { Content = "Mensagem", Style = PresenceUi.Style("PrimaryButton"), MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (_, _) => { popup!.IsOpen = false; message(); };
            actions.Children.Add(button);
        }
        if (data.Watch is { } watch)
        {
            var button = new Button { Content = "Assistir", MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
            button.Click += (_, _) => { popup!.IsOpen = false; watch(); };
            actions.Children.Add(button);
        }
        var close = new Button { Content = "Fechar", MinWidth = 72 };
        close.Click += (_, _) => popup!.IsOpen = false;
        actions.Children.Add(close);
        panel.Children.Add(actions);

        popup = PresenceUi.Popup(anchor, placement, panel, 340);
        popup.IsOpen = true;
        return popup;
    }

    private static UIElement Fact(string label, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(PresenceUi.Text(label, "Caption", brush: "TextSubtle"));
        var text = PresenceUi.Text(value, "Body", 13);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextTrimming = TextTrimming.None;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }
}

/// <summary>(1.7.0) Status, atividade, atalhos globais e avisos: tudo que é de presença numa janela só.</summary>
public static class PresenceSettingsDialog
{
    public static void Show(Window? owner)
    {
        var settings = AppServices.Settings.Current;
        var presence = AppServices.Presence;
        var body = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        // Atividade e ausência
        body.Children.Add(Section("Atividade e ausência"));
        var activity = Toggle("Mostrar o que estou usando", "O nome do programa em tela cheia (um jogo ou um vídeo) aparece para os outros. Programas em janela comum e o título da janela nunca aparecem. Some com o status Invisível.", settings.ShowActivity,
            on => { settings.ShowActivity = on; AppServices.Settings.Save(); });
        body.Children.Add(activity);
        var idle = new ComboBox { Width = 170, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        var options = new[] { (0, "Nunca"), (5, "5 minutos"), (10, "10 minutos"), (15, "15 minutos"), (30, "30 minutos"), (60, "1 hora") };
        foreach (var (_, label) in options) idle.Items.Add(label);
        var current = Array.FindIndex(options, o => o.Item1 == settings.AutoIdleMinutes);
        if (current < 0)
        {
            idle.Items.Add($"{settings.AutoIdleMinutes} minutos");
            current = idle.Items.Count - 1;
        }
        idle.SelectedIndex = current;
        idle.SelectionChanged += (_, _) =>
        {
            if (idle.SelectedIndex is < 0 or >= 6) return;
            settings.AutoIdleMinutes = options[idle.SelectedIndex].Item1;
            AppServices.Settings.Save();
        };
        body.Children.Add(PresenceUi.Text("Ficar Ausente sozinho depois de", "Caption", brush: "TextMuted"));
        body.Children.Add(idle);

        // Atalhos
        body.Children.Add(Section("Atalhos globais"));
        var problem = PresenceUi.Text(presence.HotkeyProblem, "Caption", brush: "Danger");
        problem.TextWrapping = TextWrapping.Wrap;
        problem.Margin = new Thickness(0, 6, 0, 0);
        problem.Visibility = presence.HotkeyProblem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var boxes = new StackPanel();
        body.Children.Add(Toggle("Usar atalhos com qualquer programa aberto", "Funcionam até com o ScreenFlow na bandeja. Precisam de Ctrl, Alt, Shift ou Win.", settings.GlobalHotkeys, on =>
        {
            settings.GlobalHotkeys = on;
            boxes.IsEnabled = on;
            AppServices.Settings.Save();
        }));
        boxes.IsEnabled = settings.GlobalHotkeys;
        boxes.Children.Add(HotkeyRow(HotkeyAction.ToggleMute, () => settings.MuteHotkey, v => settings.MuteHotkey = v));
        boxes.Children.Add(HotkeyRow(HotkeyAction.ToggleDeafen, () => settings.DeafenHotkey, v => settings.DeafenHotkey = v));
        boxes.Children.Add(HotkeyRow(HotkeyAction.ToggleDoNotDisturb, () => settings.DoNotDisturbHotkey, v => settings.DoNotDisturbHotkey = v));
        boxes.Children.Add(HotkeyRow(HotkeyAction.ToggleBroadcast, () => settings.BroadcastHotkey, v => settings.BroadcastHotkey = v));
        body.Children.Add(boxes);
        body.Children.Add(problem);
        Action refresh = () =>
        {
            problem.Text = presence.HotkeyProblem;
            problem.Visibility = presence.HotkeyProblem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        presence.Changed += refresh;

        // Avisos
        body.Children.Add(Section("Avisos"));
        body.Children.Add(Toggle("Mensagens diretas", "Aviso na tela e na bandeja quando alguém manda uma mensagem só para você.", settings.NotifyDirectMessages,
            on => { settings.NotifyDirectMessages = on; AppServices.Settings.Save(); }));
        body.Children.Add(Toggle("Mensagens dos canais", "Aviso quando chega mensagem num canal que você não está vendo.", settings.NotifyChannelMessages,
            on => { settings.NotifyChannelMessages = on; AppServices.Settings.Save(); }));
        body.Children.Add(Toggle("Quando alguém começa a transmitir", "Aviso com o botão para assistir.", settings.NotifyPersonLive,
            on => { settings.NotifyPersonLive = on; AppServices.Settings.Save(); }));
        body.Children.Add(Toggle("Pedidos de amizade", "Aviso quando alguém pede para ser seu amigo ou aceita o seu pedido.", settings.NotifyFriends,
            on => { settings.NotifyFriends = on; AppServices.Settings.Save(); }));
        body.Children.Add(Toggle("Mostrar o começo do texto da mensagem", "Desligado, os avisos só dizem quem mandou, e o texto também não fica guardado na central de notificações.", settings.NotifyShowPreview,
            on => { settings.NotifyShowPreview = on; AppServices.Settings.Save(); }));
        body.Children.Add(Section("Sons dos avisos"));
        body.Children.Add(Toggle("Mensagens e menções", "Toca o som quando chega uma mensagem direta, de canal ou uma menção.", settings.MessageSounds,
            on => { settings.MessageSounds = on; AppServices.Settings.Save(); }));
        body.Children.Add(Toggle("Pedidos de amizade", "Toca o som quando alguém pede para ser seu amigo ou aceita.", settings.SoundFriendRequests,
            on => { settings.SoundFriendRequests = on; AppServices.Settings.Save(); }));
        body.Children.Add(Toggle("Pedido de controle remoto e chamada", "Toca o som quando alguém pede para controlar este PC ou chama você.", settings.SoundCritical,
            on => { settings.SoundCritical = on; AppServices.Settings.Save(); }));
        var dnd = PresenceUi.Text("Com o status Não perturbar nenhum som nem aviso aparece, menos pedido de controle remoto e chamada, que aparecem sem som. Tudo continua na central de notificações (o sininho) e as mensagens continuam chegando no chat.", "Caption", brush: "TextSubtle");
        dnd.TextWrapping = TextWrapping.Wrap;
        dnd.Margin = new Thickness(0, 4, 0, 0);
        body.Children.Add(dnd);

        var scroll = new ScrollViewer { Style = PresenceUi.Style("PageScroll"), MaxHeight = 470, Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var window = Dialog.Create(Dialog.Usable(owner), "\uE713", "IconTileCyan", "Status, atividade e avisos",
            "Escolha o que os outros veem de você e como o ScreenFlow avisa.", scroll, "Fechar", string.Empty, null, out var close);
        close.Click += (_, _) => window.DialogResult = true;
        window.Closed += (_, _) => presence.Changed -= refresh;
        window.ShowDialog();
    }

    private static UIElement Section(string text)
    {
        var block = PresenceUi.Text(text, "Heading", 15);
        block.Margin = new Thickness(0, 20, 0, 4);
        return block;
    }

    private static UIElement Toggle(string title, string description, bool value, Action<bool> changed)
    {
        var stack = new StackPanel();
        stack.Children.Add(PresenceUi.Text(title, "Body", 13.5, weight: FontWeights.SemiBold));
        var detail = PresenceUi.Text(description, "Caption", brush: "TextSubtle");
        detail.TextWrapping = TextWrapping.Wrap;
        detail.TextTrimming = TextTrimming.None;
        stack.Children.Add(detail);
        var box = new CheckBox { Style = PresenceUi.Style("Switch"), Content = stack, IsChecked = value, Margin = new Thickness(0, 8, 0, 0) };
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    /// <summary>Uma linha de atalho: o nome da ação e a caixa que captura a combinação apertada (Backspace limpa).</summary>
    private static UIElement HotkeyRow(HotkeyAction action, Func<string> get, Action<string> set)
    {
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var box = new TextBox { Width = 190, IsReadOnly = true, IsReadOnlyCaretVisible = false, Text = Show(get()), Cursor = Cursors.Hand, ToolTip = "Clique e aperte a combinação. Backspace apaga." };
        System.Windows.Automation.AutomationProperties.SetName(box, PresenceService.ActionLabel(action));
        DockPanel.SetDock(box, Dock.Right);
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            {
                set(string.Empty);
                box.Text = Show(string.Empty);
                AppServices.Settings.Save();
                return;
            }
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None) return;
            var name = GlobalHotkeys.NameOf(key);
            var modifiers = new List<string>();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers.Add("Ctrl");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers.Add("Alt");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers.Add("Shift");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers.Add("Win");
            var text = name.Length == 0 ? string.Empty : HotkeySpec.Clean(string.Join('+', [.. modifiers, name]));
            if (text.Length == 0)
            {
                box.Text = "Use Ctrl, Alt, Shift ou Win com uma tecla";
                return;
            }
            set(text);
            box.Text = text;
            AppServices.Settings.Save();
        };
        row.Children.Add(box);
        row.Children.Add(PresenceUi.Text(PresenceService.ActionLabel(action), "Body", 13));
        return row;

        static string Show(string value) => value.Length == 0 ? "Sem atalho" : value;
    }
}
