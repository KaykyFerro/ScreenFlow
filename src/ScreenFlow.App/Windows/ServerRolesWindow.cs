using System.Windows;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.6.0) A janela "Cargos e servidor": o dono, a foto e o nome do servidor para todo mundo, os cargos (com as
/// permissões) e as pessoas (dar cargos, expulsar, banir, passar o servidor). Tudo o que muda aqui é assinado com a
/// chave deste PC e conferido em todos os PCs do servidor (quem não pode, não consegue nem que tente por fora).
/// </summary>
public static class ServerRolesWindow
{
    /// <summary>Cores que dá para escolher para um cargo ou para o servidor (0 é sem cor).</summary>
    private static readonly int[] Swatches = [0, 0x2EE6A6, 0x22D3EE, 0x5B9BFF, 0x8B6CFF, 0xFF4D8D, 0xFF7A59, 0xFFB547];

    public enum Section
    {
        Server,
        Roles,
        People,
        Emojis,
    }

    public static void Show(Window? owner, RoomServer server, Section section = Section.Server)
    {
        if (!server.IsSpace) return;
        Build(owner, server, section).ShowDialog();
    }

    /// <summary>Monta a janela sem abrir (as capturas de tela do CI usam direto).</summary>
    internal static Window Build(Window? owner, RoomServer server, Section section = Section.Server)
    {
        var host = new ContentControl();
        var serverTab = Segment("Servidor");
        var rolesTab = Segment("Cargos");
        var peopleTab = Segment("Pessoas");
        var emojisTab = Segment("Emojis");
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        segments.Children.Add(serverTab);
        segments.Children.Add(rolesTab);
        segments.Children.Add(peopleTab);
        segments.Children.Add(emojisTab);
        var switcher = new Border
        {
            Child = segments,
            CornerRadius = new CornerRadius(19),
            Padding = new Thickness(3),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 16),
        };
        switcher.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        switcher.SetResourceReference(Border.BorderBrushProperty, "Border");
        var error = ErrorText();
        var panel = new StackPanel();
        panel.Children.Add(switcher);
        panel.Children.Add(new ScrollViewer { Content = host, MaxHeight = 470, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) });
        panel.Children.Add(error);

        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileViolet", $"Cargos de {server.SharedName}",
            "Quem criou o servidor é o dono e pode tudo. Os cargos dão poderes às outras pessoas; cada um só mexe em quem está abaixo dele.",
            panel, "Fechar", "Fechar", null, out var close);
        window.Width = 660;
        close.Click += (_, _) => window.DialogResult = true;
        if (close.Parent is Panel buttons && buttons.Children.Count > 1) buttons.Children[0].Visibility = Visibility.Collapsed;

        var current = section;
        var selectedRole = new StrongBox<string?>();
        void Render()
        {
            error.Visibility = Visibility.Collapsed;
            host.Content = current switch
            {
                Section.Roles => RolesPanel(server, Report, selectedRole, Rerender),
                Section.People => PeoplePanel(window, server, Report),
                Section.Emojis => EmojisPanel(window, server, Report, Rerender),
                _ => ServerPanel(window, server, Report),
            };
        }
        void Rerender() => Render();
        void Report(string? problem)
        {
            if (problem is null) return;
            ShowError(error, problem);
        }
        serverTab.IsChecked = section == Section.Server;
        rolesTab.IsChecked = section == Section.Roles;
        peopleTab.IsChecked = section == Section.People;
        emojisTab.IsChecked = section == Section.Emojis;
        serverTab.Checked += (_, _) => { current = Section.Server; Render(); };
        rolesTab.Checked += (_, _) => { current = Section.Roles; Render(); };
        peopleTab.Checked += (_, _) => { current = Section.People; Render(); };
        emojisTab.Checked += (_, _) => { current = Section.Emojis; Render(); };
        // Chegou registro novo (de outra pessoa ou o seu, conferido): a tela mostra o que vale agora.
        void OnChanged()
        {
            if (window.IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox) return; // não apaga o que está sendo digitado
            Render();
        }
        server.GovernanceChanged += OnChanged;
        window.Closed += (_, _) => server.GovernanceChanged -= OnChanged;
        Render();
        return window;
    }

    // ───────────────────────── Servidor ─────────────────────────

    private static FrameworkElement ServerPanel(Window window, RoomServer server, Action<string?> report)
    {
        var state = server.Rules;
        var governance = server.Governance;
        var panel = new StackPanel();
        panel.Children.Add(Label("Dono"));
        if (!state.HasOwner)
        {
            panel.Children.Add(Caption("Este servidor ainda não tem dono (os pela rede do Radmin e os criados antes da 1.6.0 começam assim). Se foi você que criou, vire o dono: quem reivindicar primeiro vira o dono para todo mundo do servidor.", 0));
            var claim = new Button { Content = "Virar o dono deste servidor", Style = (Style)Application.Current.FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            claim.Click += (_, _) =>
            {
                if (!ConfirmDialog.Ask(window, "Virar o dono?", "Você passa a poder tudo neste servidor: criar cargos, expulsar e banir. Quem já está nele vê você como dono em alguns segundos.", "Virar o dono")) return;
                report(server.ClaimOwnership());
            };
            panel.Children.Add(claim);
        }
        else
        {
            var who = server.IsOwner ? "Você é o dono deste servidor." : $"O dono é {NameOf(server, state.Owner!.Value)}.";
            panel.Children.Add(new TextBlock { Text = who, Style = (Style)Application.Current.FindResource("Body"), TextWrapping = TextWrapping.Wrap });
            if (state.Charter is { } charter)
                panel.Children.Add(Caption($"Código da chave do dono: {charter.OwnerFingerprint}. Se alguém disser que é o dono, confira este código com ele."));
        }
        if (governance?.Conflict is { Count: > 0 } conflict)
        {
            var warning = Caption($"Alguém do servidor diz que o dono é outra pessoa (chave {conflict[^1].OwnerFingerprint}). O ScreenFlow continua com o dono que já conhecia. Aceite só se o dono confirmar que trocou de PC ou reinstalou.", 12);
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Amber");
            panel.Children.Add(warning);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var accept = new Button { Content = "Aceitar o outro dono", MinWidth = 150, Margin = new Thickness(0, 0, 10, 0) };
            accept.Click += (_, _) =>
            {
                if (!ConfirmDialog.Ask(window, "Aceitar o outro dono?", "Os cargos passam a seguir o outro dono. Faça isso só se ele confirmou o código da chave.", "Aceitar", danger: true)) return;
                if (!server.AcceptOtherOwner()) report("Não deu para trocar: o outro dono não vale mais.");
            };
            var keep = new Button { Content = "Manter o atual", MinWidth = 120 };
            keep.Click += (_, _) => governance.DismissConflict();
            row.Children.Add(accept);
            row.Children.Add(keep);
            panel.Children.Add(row);
        }

        // Nome, foto e cor do servidor, iguais para todo mundo.
        panel.Children.Add(Label("Como o servidor aparece para todos", 22));
        var canEdit = state.HasOwner && server.Can(SpacePermission.ManageServer);
        var profile = state.Profile;
        var photo = new Border { Width = 64, Height = 64, CornerRadius = new CornerRadius(18), ClipToBounds = true, VerticalAlignment = VerticalAlignment.Top };
        photo.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        byte[]? newIcon = null;
        void ShowPhoto(ImageSource? image)
        {
            photo.Child = image is null
                ? new TextBlock { Text = Initial(server.SharedName), FontSize = 24, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                : new Image { Source = image, Stretch = Stretch.UniformToFill };
        }
        ShowPhoto(server.Icon);
        var nameBox = new TextBox { MaxLength = RoomSpace.MaxNameLength, Text = profile?.Name ?? server.DisplayName, IsEnabled = canEdit };
        var color = profile?.Color ?? 0;
        var swatches = SwatchRow(color, chosen => color = chosen, canEdit);
        var choose = new Button { Content = "Escolher a foto…", MinWidth = 130, Margin = new Thickness(0, 0, 10, 0), IsEnabled = canEdit };
        var remove = new Button { Content = "Tirar a foto", MinWidth = 110, IsEnabled = canEdit && profile?.Icon is not null };
        choose.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Escolha a foto do servidor", Filter = ImageTools.FileFilter };
            if (dialog.ShowDialog(window) != true) return;
            try
            {
                var image = ImageTools.LoadFile(dialog.FileName, ImageTools.AvatarSide * 3, limitShortSide: true);
                newIcon = ImageTools.MakeAvatar(image);
                ShowPhoto(ImageTools.Decode(newIcon, ImageTools.AvatarSide));
                remove.IsEnabled = true;
            }
            catch (System.IO.InvalidDataException exception) { report(exception.Message); }
            catch (Exception exception)
            {
                Log.Warn($"Foto do servidor: {exception}");
                report("Não deu para usar essa imagem como foto do servidor.");
            }
        };
        remove.Click += (_, _) =>
        {
            newIcon = [];
            ShowPhoto(null);
            remove.IsEnabled = false;
        };
        var photoButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        photoButtons.Children.Add(choose);
        photoButtons.Children.Add(remove);
        var fields = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        fields.Children.Add(nameBox);
        fields.Children.Add(swatches);
        fields.Children.Add(photoButtons);
        var profileRow = new DockPanel();
        DockPanel.SetDock(photo, Dock.Left);
        profileRow.Children.Add(photo);
        profileRow.Children.Add(fields);
        panel.Children.Add(profileRow);
        if (canEdit)
        {
            var save = new Button { Content = "Salvar para todos", Style = (Style)Application.Current.FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0), MinWidth = 140 };
            save.Click += (_, _) =>
            {
                var name = RoomSpace.CleanName(nameBox.Text);
                var problem = server.SetProfile(name, newIcon, color);
                report(problem);
                if (problem is null) newIcon = null;
            };
            panel.Children.Add(save);
            panel.Children.Add(Caption("O nome que você deu ao servidor na sua lista continua o seu; este é o que aparece para quem entra."));
        }
        else
        {
            panel.Children.Add(Caption(state.HasOwner
                ? "Só o dono e quem tem um cargo com \"Gerenciar o servidor\" mudam a foto e o nome."
                : "Depois que o servidor tiver dono, ele muda a foto e o nome para todo mundo.", 10));
        }
        if (server.IsOwner) AddPublicToggle(panel, server, report);
        return panel;
    }

    /// <summary>(1.7.0) Só o dono: deixar o servidor público (aparece em "Descobrir servidores" para quem está na mesma rede).</summary>
    private static void AddPublicToggle(StackPanel panel, RoomServer server, Action<string?> report)
    {
        panel.Children.Add(Label("Servidor público", 18));
        var toggle = new CheckBox
        {
            Content = "Mostrar este servidor para quem está na mesma rede",
            IsChecked = server.IsPublic,
            Style = (Style)Application.Current.FindResource("Switch"),
            Margin = new Thickness(0, 6, 0, 0),
        };
        toggle.Click += (_, _) =>
        {
            var on = toggle.IsChecked == true;
            if (on && !ConfirmDialog.Ask(Window.GetWindow(toggle), "Deixar o servidor público?",
                    "Quem estiver na mesma rede que você (Radmin, Tailscale ou rede local) vai ver o nome do servidor em \"Descobrir servidores\" e poderá pedir para entrar. " +
                    "O ScreenFlow responde sozinho com o convite, enquanto estiver aberto; a chave do servidor nunca vai no anúncio. Quem entrar passa a ler e escrever no servidor, e você pode expulsar ou banir depois.",
                    "Deixar público"))
            {
                toggle.IsChecked = false;
                return;
            }
            var problem = server.SetPublic(on);
            if (problem is not null) toggle.IsChecked = server.IsPublic;
            report(problem);
        };
        panel.Children.Add(toggle);
        panel.Children.Add(Caption("Desligado por padrão. Só você, o dono, escolhe. Quem já entrou continua no servidor se você desligar (use Pessoas para expulsar)."));
    }

    // ───────────────────────── Cargos ─────────────────────────

    private static FrameworkElement RolesPanel(RoomServer server, Action<string?> report, StrongBox<string?> selected, Action rerender)
    {
        var state = server.Rules;
        var self = server.SelfId;
        var myRank = state.RankOf(self);
        var myPermissions = state.PermissionsOf(self);
        var canManage = state.HasOwner && server.Can(SpacePermission.ManageRoles);
        var panel = new StackPanel();
        if (!state.HasOwner)
        {
            panel.Children.Add(Caption("O servidor ainda não tem dono: os cargos começam a valer quando alguém virar o dono (em Servidor).", 0));
            return panel;
        }
        if (!canManage) panel.Children.Add(Caption("Só o dono e quem tem um cargo com \"Gerenciar cargos\" mudam os cargos. Você vê como estão.", 0));

        var roles = state.OrderedRoles;
        var list = new ListBox { MinHeight = 260, Width = 190, Margin = new Thickness(0, 8, 16, 0), VerticalAlignment = VerticalAlignment.Top };
        foreach (var role in roles)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Tag = role.Id };
            row.Children.Add(new Ellipse { Width = 10, Height = 10, Margin = new Thickness(0, 0, 8, 0), Fill = role.Color == 0 ? Brushes.Gray : new SolidColorBrush(ToColor(role.Color)) });
            row.Children.Add(new TextBlock { Text = role.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            list.Items.Add(new ListBoxItem { Content = row, Tag = role.Id });
        }
        var editor = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var layout = new DockPanel();
        DockPanel.SetDock(list, Dock.Left);
        layout.Children.Add(list);
        layout.Children.Add(editor);
        panel.Children.Add(layout);

        if (canManage)
        {
            var add = new Button { Content = "Novo cargo", MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            add.Click += (_, _) =>
            {
                // Logo abaixo do seu cargo (ou no topo, para o dono), sem nenhuma permissão: você escolhe depois.
                var top = roles.Where(r => !r.IsEveryone && r.Position < myRank).Select(r => r.Position).DefaultIfEmpty(0).Max();
                var position = Math.Min(top + 1, myRank == int.MaxValue ? SpaceRole.MaxPosition : myRank - 1);
                if (position < 1)
                {
                    report("Seu cargo não deixa criar outro abaixo dele.");
                    return;
                }
                var problem = server.SaveRole(null, new RoleDefinition("Novo cargo", 0, SpacePermission.None, position));
                report(problem);
                if (problem is null) rerender();
            };
            panel.Children.Add(add);
        }

        void Edit(SpaceRole role)
        {
            editor.Children.Clear();
            var editable = canManage && (state.IsOwner(self) || role.Position < myRank);
            var nameBox = new TextBox { MaxLength = SpaceRole.MaxNameLength, Text = role.Name, IsEnabled = editable && !role.IsEveryone };
            editor.Children.Add(Label("Nome"));
            editor.Children.Add(nameBox);
            var color = role.Color;
            if (!role.IsEveryone)
            {
                editor.Children.Add(SwatchRow(color, chosen => color = chosen, editable));
                editor.Children.Add(Label("Altura (1 a 9999: quem está mais alto manda em quem está mais baixo)", 12));
            }
            var positionBox = new TextBox { Text = role.Position.ToString(System.Globalization.CultureInfo.InvariantCulture), MaxLength = 4, Width = 90, HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = editable };
            if (!role.IsEveryone) editor.Children.Add(positionBox);
            editor.Children.Add(Label(role.IsEveryone ? "O que todo mundo do servidor pode" : "O que quem tem este cargo pode", 14));
            var boxes = new List<(SpacePermission Permission, CheckBox Box)>();
            foreach (var (permission, name, description) in SpacePermissions.Catalog)
            {
                var box = new CheckBox
                {
                    Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap },
                    ToolTip = description,
                    IsChecked = role.Permissions.HasFlag(permission),
                    // Ninguém dá o que não tem (o próprio registro seria recusado nos outros PCs).
                    IsEnabled = editable && (myPermissions & permission) == permission,
                    Margin = new Thickness(0, 4, 0, 0),
                };
                boxes.Add((permission, box));
                editor.Children.Add(box);
            }
            if (!editable) return;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var save = new Button { Content = "Salvar o cargo", Style = (Style)Application.Current.FindResource("PrimaryButton"), MinWidth = 130, Margin = new Thickness(0, 0, 10, 0) };
            save.Click += (_, _) =>
            {
                var position = role.IsEveryone ? 0 : int.TryParse(positionBox.Text, out var typed) ? typed : -1;
                if (!role.IsEveryone && (position < 1 || position > SpaceRole.MaxPosition))
                {
                    report("A altura vai de 1 a 9999.");
                    return;
                }
                var permissions = SpacePermission.None;
                foreach (var (permission, box) in boxes) if (box.IsChecked == true) permissions |= permission;
                var problem = server.SaveRole(role.IsEveryone ? SpaceRole.EveryoneId : role.Id,
                    new RoleDefinition(role.IsEveryone ? SpaceRole.EveryoneName : nameBox.Text, color, permissions, position));
                report(problem);
                if (problem is null) rerender();
            };
            buttons.Children.Add(save);
            if (!role.IsEveryone)
            {
                var delete = new Button { Content = "Apagar o cargo", Style = (Style)Application.Current.FindResource("DangerButton"), MinWidth = 120 };
                delete.Click += (_, _) =>
                {
                    if (!ConfirmDialog.Ask(Window.GetWindow(editor), $"Apagar {role.Name}?", "Quem tem este cargo perde os poderes dele em todos os PCs do servidor.", "Apagar", danger: true)) return;
                    var problem = server.DeleteRole(role.Id);
                    report(problem);
                    if (problem is null)
                    {
                        selected.Value = null;
                        rerender();
                    }
                };
                buttons.Children.Add(delete);
            }
            editor.Children.Add(buttons);
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not ListBoxItem { Tag: string id } || !state.Roles.TryGetValue(id, out var role)) return;
            selected.Value = id;
            Edit(role);
        };
        var initial = roles.FirstOrDefault(r => r.Id == selected.Value) ?? roles[0];
        list.SelectedItem = list.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string)i.Tag == initial.Id);
        return panel;
    }

    // ───────────────────────── Pessoas ─────────────────────────

    private sealed record Person(Guid Id, string Name, bool Online, bool KeyChanged);

    private static FrameworkElement PeoplePanel(Window window, RoomServer server, Action<string?> report)
    {
        var state = server.Rules;
        var self = server.SelfId;
        var now = DateTimeOffset.UtcNow;
        var panel = new StackPanel();
        if (!state.HasOwner)
        {
            panel.Children.Add(Caption("O servidor ainda não tem dono: dar cargos e expulsar começam a valer quando alguém virar o dono (em Servidor).", 0));
            return panel;
        }
        var people = new Dictionary<Guid, Person>();
        foreach (var known in server.KnownMembers?.All ?? []) people[known.Id] = new Person(known.Id, known.Name, false, known.KeyChanged);
        foreach (var row in server.People) people[row.Id] = new Person(row.Id, row.Name, true, people.TryGetValue(row.Id, out var p) && p.KeyChanged);
        foreach (var id in state.Members.Keys.Concat(state.Sanctions.Keys))
            if (!people.ContainsKey(id)) people[id] = new Person(id, NameOf(server, id), false, false);
        people.Remove(self);
        if (people.Count == 0)
        {
            panel.Children.Add(Caption("Ninguém passou pelo servidor ainda. Quem entrar aparece aqui (mesmo depois de sair).", 0));
            return panel;
        }
        var assignable = state.OrderedRoles.Where(r => !r.IsEveryone).ToList();
        foreach (var person in people.Values.OrderByDescending(p => p.Online).ThenByDescending(p => state.RankOf(p.Id)).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var card = new Border { Padding = new Thickness(14, 10, 14, 12), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8) };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            var body = new StackPanel();
            card.Child = body;
            var title = new TextBlock { Text = person.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            if (state.ColorOf(person.Id) is { } color) title.Foreground = new SolidColorBrush(ToColor(color));
            body.Children.Add(title);
            var status = new List<string> { person.Online ? "online" : "offline" };
            if (state.IsOwner(person.Id)) status.Add("dono");
            else if (state.RolesOf(person.Id) is { Count: > 0 } has) status.Add(string.Join(", ", has.Select(r => r.Name)));
            if (state.ActiveSanction(person.Id, now) is { } sanction)
                status.Add(sanction.IsPermanent ? "banido" : $"expulso até {DateTimeOffset.FromUnixTimeMilliseconds(sanction.Until).ToLocalTime():dd/MM HH:mm}");
            body.Children.Add(Caption(string.Join(" · ", status), 2));
            if (person.KeyChanged)
            {
                var changed = Caption("A chave desta pessoa mudou desde a primeira vez (outro PC, reinstalou, ou alguém se passando por ela). Os cargos continuam com a chave antiga. Confira com a pessoa antes de aceitar a nova.", 4);
                changed.SetResourceReference(TextBlock.ForegroundProperty, "Amber");
                body.Children.Add(changed);
                if (person.Online && server.CanActOn(person.Id, SpacePermission.ManageRoles))
                {
                    var accept = new Button { Content = "Aceitar a chave nova", MinHeight = 30, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                    var who = person.Id;
                    accept.Click += (_, _) =>
                    {
                        report(server.AcceptMemberKey(who));
                    };
                    body.Children.Add(accept);
                }
            }
            if (state.IsOwner(person.Id)) { panel.Children.Add(card); continue; }

            // Cargos: marca e desmarca (só os que estão abaixo de você e que você pode dar).
            var canRoles = server.CanActOn(person.Id, SpacePermission.ManageRoles);
            if (canRoles && assignable.Count > 0)
            {
                var myRank = state.RankOf(self);
                var mine = state.PermissionsOf(self);
                var current = state.RoleIdsOf(person.Id).ToHashSet(StringComparer.Ordinal);
                var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var role in assignable)
                {
                    var allowed = state.IsOwner(self) || (role.Position < myRank && (SpacePermissions.Expand(role.Permissions) & ~mine) == 0);
                    var box = new CheckBox { Content = role.Name, IsChecked = current.Contains(role.Id), IsEnabled = allowed, Margin = new Thickness(0, 4, 14, 0) };
                    var id = role.Id;
                    box.Click += (_, _) =>
                    {
                        var next = state.RoleIdsOf(person.Id).ToList();
                        if (box.IsChecked == true) { if (!next.Contains(id)) next.Add(id); }
                        else next.Remove(id);
                        var problem = server.SetMemberRoles(person.Id, next);
                        if (problem is not null) box.IsChecked = !box.IsChecked;
                        report(problem);
                    };
                    wrap.Children.Add(box);
                }
                body.Children.Add(wrap);
            }
            else if (canRoles)
            {
                body.Children.Add(Caption("Crie um cargo em Cargos para dar a alguém.", 6));
            }

            var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var active = state.ActiveSanction(person.Id, now);
            if (active is not null && (server.CanActOn(person.Id, SpacePermission.Kick) || server.CanActOn(person.Id, SpacePermission.Ban)))
                actions.Children.Add(ActionButton("Deixar voltar", () => report(server.Sanction(person.Id, TimeSpan.Zero, null))));
            if (active is null && (server.CanActOn(person.Id, SpacePermission.Kick) || server.CanActOn(person.Id, SpacePermission.Ban)))
            {
                actions.Children.Add(ActionButton("Expulsar por 1 hora", () => Exclude(window, server, person, TimeSpan.FromHours(1), report)));
                actions.Children.Add(ActionButton("Expulsar por 24 horas", () => Exclude(window, server, person, TimeSpan.FromHours(24), report)));
            }
            if (active is not { IsPermanent: true } && server.CanActOn(person.Id, SpacePermission.Ban))
                actions.Children.Add(ActionButton("Banir", () => Exclude(window, server, person, null, report), danger: true));
            if (server.IsOwner && person.Online)
                actions.Children.Add(ActionButton("Passar o servidor", () =>
                {
                    if (!ConfirmDialog.Ask(window, $"Passar o servidor para {person.Name}?", "Essa pessoa vira a dona e pode tudo, inclusive tirar os seus poderes. Não dá para desfazer sem ela passar de volta.", "Passar", danger: true)) return;
                    report(server.TransferOwnership(person.Id));
                }, danger: true));
            if (actions.Children.Count > 0) body.Children.Add(actions);
            panel.Children.Add(card);
        }
        panel.Children.Add(Caption("Num servidor pela rede do Radmin, quem foi banido ainda sabe a senha da rede: o app de todo mundo deixa de mostrar o que ele manda e as transmissões só para membros recusam ele, mas trocar a senha da rede é o único jeito de tirar a chave dele.", 6));
        return panel;
    }

    private static void Exclude(Window window, RoomServer server, Person person, TimeSpan? duration, Action<string?> report)
    {
        var what = duration is null ? "Banir" : "Expulsar";
        if (!ConfirmDialog.Ask(window, $"{what} {person.Name}?",
                duration is null
                    ? "A pessoa sai na hora e não volta até alguém deixar. Todos os PCs do servidor passam a ignorar o que ela manda."
                    : $"A pessoa sai na hora e só volta depois de {(duration.Value.TotalHours >= 24 ? "24 horas" : "1 hora")}.",
                what, danger: true)) return;
        report(server.Sanction(person.Id, duration, null));
    }

    // ───────────────────────── Peças ─────────────────────────

    private static string NameOf(RoomServer server, Guid id)
        => server.People.FirstOrDefault(p => p.Id == id)?.Name
           ?? server.KnownMembers?.Find(id)?.Name
           ?? (id == server.SelfId ? "você" : $"alguém ({id.ToString("N")[..6]})");

    private static string Initial(string name) => name.Trim() is { Length: > 0 } clean ? char.ToUpperInvariant(clean[0]).ToString() : "?";

    private static Color ToColor(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static FrameworkElement SwatchRow(int current, Action<int> chosen, bool enabled)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var rings = new List<Border>();
        foreach (var swatch in Swatches)
        {
            var ring = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 6, 0), BorderThickness = new Thickness(2),
                Background = swatch == 0 ? Brushes.Transparent : new SolidColorBrush(ToColor(swatch)),
                ToolTip = swatch == 0 ? "Sem cor" : null,
                Cursor = enabled ? Cursors.Hand : null,
                IsEnabled = enabled,
            };
            ring.SetResourceReference(Border.BorderBrushProperty, swatch == current ? "Text" : "Border");
            var value = swatch;
            ring.MouseLeftButtonUp += (_, _) =>
            {
                chosen(value);
                foreach (var other in rings) other.SetResourceReference(Border.BorderBrushProperty, other == ring ? "Text" : "Border");
            };
            rings.Add(ring);
            row.Children.Add(ring);
        }
        return row;
    }

    private static Button ActionButton(string text, Action click, bool danger = false)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), MinHeight = 30, Padding = new Thickness(12, 2, 12, 2) };
        if (danger) button.Style = (Style)Application.Current.FindResource("DangerButton");
        button.Click += (_, _) => click();
        return button;
    }

    // ───────────────────────── Emojis ─────────────────────────

    private static FrameworkElement EmojisPanel(Window window, RoomServer server, Action<string?> report, Action rerender)
    {
        var canEdit = server.Can(SpacePermission.ManageEmojis);
        var panel = new StackPanel();
        panel.Children.Add(Label("Emojis do servidor"));
        panel.Children.Add(Caption(canEdit
            ? $"Imagens que todo mundo do servidor usa no chat (escrevendo :nome:, ou pelo botão de emojis) e nas reações. Até {SpaceEmojis.MaxPerServer} emojis."
            : "Imagens que todo mundo do servidor usa no chat (escrevendo :nome:, ou pelo botão de emojis) e nas reações. Quem tem o poder de Gerenciar emojis manda os novos.", 0));
        var emojis = server.Emojis;
        if (emojis.Count == 0) panel.Children.Add(Caption("Este servidor ainda não tem emojis.", 12));
        foreach (var emoji in emojis)
        {
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var picture = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 12, 0) };
            picture.SetResourceReference(Border.BackgroundProperty, "SurfaceSunken");
            picture.Child = server.EmojiImage(emoji) is { } image
                ? new Image { Source = image, Margin = new Thickness(3), Stretch = Stretch.Uniform }
                : new TextBlock { Text = "…", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(picture, Dock.Left);
            row.Children.Add(picture);
            if (canEdit)
            {
                var remove = new Button { Content = "Apagar", MinWidth = 80, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(remove, Dock.Right);
                var slot = emoji.Slot;
                remove.Click += (_, _) =>
                {
                    if (server.RemoveEmoji(slot) is { } problem) report(problem);
                    else rerender();
                };
                row.Children.Add(remove);
            }
            row.Children.Add(new TextBlock { Text = emoji.Code, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(row);
        }
        if (canEdit)
        {
            panel.Children.Add(Label("Mandar um emoji novo", 20));
            var nameBox = new TextBox { MaxLength = SpaceEmojis.MaxNameLength, Tag = "nome (letras minúsculas, números e _)" };
            panel.Children.Add(nameBox);
            var choose = new Button { Content = "Escolher a imagem e mandar…", MinWidth = 190, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            choose.Click += (_, _) =>
            {
                var name = SpaceEmojis.CleanName(nameBox.Text);
                if (name.Length < SpaceEmojis.MinNameLength)
                {
                    report($"Dê um nome ao emoji ({SpaceEmojis.MinNameLength} a {SpaceEmojis.MaxNameLength} letras minúsculas, números ou _).");
                    return;
                }
                var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Escolha a imagem do emoji", Filter = ImageTools.FileFilter };
                if (dialog.ShowDialog(window) != true) return;
                try
                {
                    var image = ImageTools.LoadFile(dialog.FileName, ImageTools.EmojiSide * 4);
                    var problem = server.AddEmoji(name, ImageTools.MakeEmoji(image));
                    if (problem is not null) report(problem);
                    else rerender();
                }
                catch (System.IO.InvalidDataException exception) { report(exception.Message); }
                catch (Exception exception)
                {
                    Log.Warn($"Emoji do servidor: {exception}");
                    report("Não deu para usar essa imagem como emoji.");
                }
            };
            panel.Children.Add(choose);
        }
        return panel;
    }

    private static RadioButton Segment(string text)
        => new() { Style = (Style)Application.Current.FindResource("Segment"), Content = text, GroupName = "server-roles-section" };

    private static TextBlock Label(string text, double top = 0)
    {
        var label = new TextBlock { Text = text, Style = (Style)Application.Current.FindResource("Label"), TextWrapping = TextWrapping.Wrap };
        label.Margin = new Thickness(0, top, 0, 6);
        return label;
    }

    private static TextBlock Caption(string text, double top = 6)
        => new() { Text = text, Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, top, 0, 0), TextWrapping = TextWrapping.Wrap };

    private static TextBlock ErrorText()
    {
        var error = new TextBlock { Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        error.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        return error;
    }

    private static void ShowError(TextBlock error, string text)
    {
        error.Text = text;
        error.Visibility = Visibility.Visible;
    }
}
