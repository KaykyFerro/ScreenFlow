using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.7.0) O chat como na prévia do novo layout: reações com emoji, mensagens fixadas (só neste PC), busca no servidor,
/// respostas de uma mensagem (o "tópico"), menções com @ e GIFs.
/// </summary>
public partial class ChatPage
{
    // ───────────────────────── Reações ─────────────────────────

    /// <summary>A mensagem da linha onde o elemento está.</summary>
    private static ChatRow? RowOf(DependencyObject? element)
    {
        for (; element is not null; element = ParentOf(element))
            if (element is FrameworkElement { DataContext: ChatRow row } && element is Grid) return row;
        return null;
    }

    private void Reaction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ReactionChip chip || RowOf(sender as DependencyObject) is not { } row) return;
        React(row, chip.Index);
    }

    private void AddReaction_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender as DependencyObject) is not { } row) return;
        var menu = new ContextMenu { PlacementTarget = sender as UIElement };
        for (var i = 0; i < ChatReactionSet.Emojis.Count; i++)
        {
            var index = i;
            menu.Items.Add(MenuItemFor(ChatReactionSet.Emojis[i], "", () => React(row, index)));
        }
        AddServerEmojiItems(menu.Items, row);
        menu.IsOpen = true;
    }

    /// <summary>(1.7.0) Os emojis do servidor entram nas reações, depois dos comuns.</summary>
    private void AddServerEmojiItems(ItemCollection items, ChatRow row)
    {
        if (_socialServer is not { IsSpace: true } server || row.Emojis is null) return;
        var emojis = server.Emojis;
        if (emojis.Count == 0) return;
        items.Add(new Separator());
        foreach (var emoji in emojis)
        {
            var reaction = emoji.ReactionIndex;
            var item = new MenuItem { Header = emoji.Code };
            if (server.EmojiImage(emoji) is { } image) item.Icon = new Image { Source = image, Width = 20, Height = 20 };
            item.Click += (_, _) => React(row, reaction);
            items.Add(item);
        }
    }

    // ───────────────────────── Emojis do servidor ─────────────────────────

    private Popup? _emojiPopup;

    private void EmojiButton_Click(object sender, RoutedEventArgs e)
    {
        if (_socialServer is not { IsSpace: true } server || server.Emojis.Count == 0) return;
        var grid = new WrapPanel { Width = 300, Margin = new Thickness(8) };
        _emojiPopup = new Popup { PlacementTarget = EmojiButton, Placement = PlacementMode.Top, StaysOpen = false, AllowsTransparency = true };
        foreach (var emoji in server.Emojis)
        {
            var picked = emoji;
            var content = server.EmojiImage(emoji) is { } image
                ? (UIElement)new Image { Source = image, Width = 28, Height = 28 }
                : new TextBlock { Text = emoji.Code, FontSize = 11 };
            var button = new Button { Content = content, Style = (Style)FindResource("GhostButton"), Width = 40, Height = 40, Padding = new Thickness(2), ToolTip = emoji.Code };
            button.Click += (_, _) =>
            {
                _emojiPopup!.IsOpen = false;
                var caret = Composer.CaretIndex;
                var code = picked.Code + " ";
                if (Composer.Text.Length + code.Length > Composer.MaxLength) return;
                Composer.Text = Composer.Text.Insert(caret, code);
                Composer.CaretIndex = caret + code.Length;
                Composer.Focus();
            };
            grid.Children.Add(button);
        }
        var card = new Border { Child = grid, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Margin = new Thickness(10) };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        _emojiPopup.Child = card;
        _emojiPopup.IsOpen = true;
    }

    /// <summary>O botão de emojis só aparece num servidor que tem emojis (e não no privado).</summary>
    private void UpdateEmojiButton()
        => EmojiButton.Visibility = !DirectMode && _socialServer is { IsSpace: true } server && server.Emojis.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void ReplyHover_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender as DependencyObject) is { } row) StartReply(row);
    }

    private void React(ChatRow row, int emoji)
    {
        if (_socialServer?.React(row, emoji) is { } problem) _shell.Toast(problem, ToastKind.Warning);
    }

    /// <summary>Itens do menu da mensagem que são deste recurso: reagir, fixar e ver as respostas.</summary>
    private void AddExtraMenuItems(ContextMenu menu, ChatRow message)
    {
        var server = _socialServer;
        if (server is null || !message.CanReact) return;
        var reactions = new MenuItem { Header = "Reagir" };
        for (var i = 0; i < ChatReactionSet.Emojis.Count; i++)
        {
            var index = i;
            reactions.Items.Add(MenuItemFor(ChatReactionSet.Emojis[i], "", () => React(message, index)));
        }
        AddServerEmojiItems(reactions.Items, message);
        menu.Items.Add(reactions);
        menu.Items.Add(MenuItemFor(message.IsPinned ? "Soltar a mensagem" : "Fixar a mensagem", "", () => TogglePin(message)));
        if (server.RepliesTo(message).Count > 0) menu.Items.Add(MenuItemFor("Ver as respostas", "", () => ShowReplies(message)));
    }

    // ───────────────────────── Fixadas ─────────────────────────

    private void TogglePin(ChatRow message)
    {
        if (_socialServer is not { } server) return;
        var pinned = server.TogglePin(message);
        _shell.Toast(pinned ? "Mensagem fixada. Ela aparece no botão do alfinete, só neste PC." : "Mensagem solta.", ToastKind.Info);
    }

    private void PinsButton_Click(object sender, RoutedEventArgs e)
    {
        if (DirectMode || _socialServer is not { } server) return;
        ShowInfo("Mensagens fixadas", "Só você vê as que fixou (no menu da mensagem, \"Fixar a mensagem\"). Aparecem aqui as que ainda estão na tela.",
            server.PinnedMessages());
    }

    // ───────────────────────── Busca ─────────────────────────

    private DispatcherTimer? _searchTimer;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick -= SearchTick;
        _searchTimer.Tick += SearchTick;
        _searchTimer.Stop();
        if (SearchBox.Text.Trim().Length >= 2) _searchTimer.Start();
        else if (InfoTitle.Text == "Resultados da busca") InfoPopup.IsOpen = false;
    }

    private void SearchTick(object? sender, EventArgs e)
    {
        _searchTimer?.Stop();
        RunSearch();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RunSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchBox.Clear();
            InfoPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void RunSearch()
    {
        if (DirectMode || _socialServer is not { } server) return;
        var query = SearchBox.Text.Trim();
        if (query.Length < 2) return;
        var found = server.Search(query);
        ShowInfo("Resultados da busca",
            found.Count == 0 ? "Nada encontrado nas mensagens que estão na tela deste servidor." : $"{found.Count} mensagem(ns). Clique para abrir o canal.", found,
            keepFocusOn: SearchBox);
    }

    // ───────────────────────── Respostas (tópico) ─────────────────────────

    /// <summary>(1.7.1) 🧵 no cabeçalho: as mensagens que têm respostas (clicar abre a conversa nelas).</summary>
    private void ThreadsButton_Click(object sender, RoutedEventArgs e)
    {
        if (DirectMode || _socialServer is not { } server) return;
        ShowInfo("Tópicos", "Mensagens com respostas neste servidor (responda uma mensagem para abrir um tópico).", server.Threads());
    }

    /// <summary>(1.7.1) 🔔 no cabeçalho: os avisos deste canal (todas, só menções ou nenhum), só neste PC.</summary>
    private void NotifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (DirectMode) return;
        var channel = AppServices.Room.CurrentText;
        var menu = new ContextMenu { PlacementTarget = NotifyButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var mode in new[] { ChannelNotifyMode.All, ChannelNotifyMode.MentionsOnly, ChannelNotifyMode.Muted })
        {
            var picked = mode;
            var item = new MenuItem { Header = ChannelNotifications.Label(mode), ToolTip = ChannelNotifications.Description(mode), IsCheckable = true, IsChecked = channel.NotifyMode == mode };
            item.Click += (_, _) =>
            {
                AppServices.Room.Active.SetChannelNotify(channel, picked);
                UpdateNotifyButton();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void UpdateNotifyButton()
    {
        var mode = DirectMode ? ChannelNotifyMode.All : AppServices.Room.CurrentText.NotifyMode;
        NotifyButton.Content = mode == ChannelNotifyMode.Muted ? "\uE7ED" : "\uEA8F";
        NotifyButton.ToolTip = $"Avisos deste canal: {ChannelNotifications.Label(mode)}";
        var server = !DirectMode;
        NotifyButton.Visibility = ThreadsButton.Visibility = PinsButton.Visibility = SearchBox.Visibility = server ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowReplies(ChatRow message)
    {
        if (_socialServer is not { } server) return;
        ShowInfo($"Respostas a {message.Author}", $"\"{message.Snippet}\"", server.RepliesTo(message));
    }

    // ───────────────────────── Painel de lista ─────────────────────────

    private void ShowInfo(string title, string hint, IReadOnlyList<ChatRow> rows, UIElement? keepFocusOn = null)
    {
        InfoTitle.Text = title;
        InfoHint.Text = rows.Count == 0 && hint.Length > 0 && title != "Resultados da busca" ? hint + " Nenhuma por aqui ainda." : hint;
        InfoList.ItemsSource = rows;
        InfoPopup.StaysOpen = keepFocusOn is not null;
        InfoPopup.HorizontalOffset = 0;
        InfoPopup.VerticalOffset = ConversationCard.ActualHeight - 56;
        InfoPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        InfoPopup.IsOpen = true;
    }

    private void InfoItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ChatRow row) return;
        InfoPopup.IsOpen = false;
        AppServices.Room.SelectText(row.ChannelName);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            _stickToBottom = false;
            if (MessageList.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container) container.BringIntoView();
        });
    }

    // ───────────────────────── GIF ─────────────────────────

    private void Gif_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Escolha um GIF para mandar",
            Filter = "GIFs e imagens animadas|*.gif;*.webp;*.apng|Todos os arquivos|*.*",
            Multiselect = false,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        AttachFiles([dialog.FileName]);
    }

    // ───────────────────────── Menções com @ ─────────────────────────

    private sealed record MentionChoice(string Name)
    {
        public override string ToString() => "@" + Name;
    }

    /// <summary>Digitou "@…": mostra quem dá para chamar (as pessoas do servidor e "todos").</summary>
    private void UpdateMentions()
    {
        if (DirectMode || _socialServer is not { } server)
        {
            MentionPopup.IsOpen = false;
            return;
        }
        var at = ChatMentions.Partial(Composer.Text, Composer.CaretIndex, out var typed);
        if (at < 0)
        {
            MentionPopup.IsOpen = false;
            return;
        }
        var names = server.People.Select(p => p.Name).Append(ChatMentions.Everyone)
            .Where(n => n.Length > 0 && n.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase))
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Take(8).Select(n => new MentionChoice(n)).ToList();
        MentionList.ItemsSource = names;
        if (names.Count == 0)
        {
            MentionPopup.IsOpen = false;
            return;
        }
        MentionList.SelectedIndex = 0;
        MentionPopup.HorizontalOffset = 0;
        MentionPopup.VerticalOffset = 0;
        MentionPopup.IsOpen = true;
    }

    private bool MentionKey(KeyEventArgs e)
    {
        if (!MentionPopup.IsOpen || MentionList.Items.Count == 0) return false;
        switch (e.Key)
        {
            case Key.Down:
                MentionList.SelectedIndex = Math.Min(MentionList.Items.Count - 1, MentionList.SelectedIndex + 1);
                return true;
            case Key.Up:
                MentionList.SelectedIndex = Math.Max(0, MentionList.SelectedIndex - 1);
                return true;
            case Key.Tab:
            case Key.Enter:
                AcceptMention();
                return true;
            case Key.Escape:
                MentionPopup.IsOpen = false;
                return true;
            default:
                return false;
        }
    }

    private void AcceptMention()
    {
        if (MentionList.SelectedItem is not MentionChoice choice) return;
        var at = ChatMentions.Partial(Composer.Text, Composer.CaretIndex, out _);
        MentionPopup.IsOpen = false;
        if (at < 0) return;
        var text = Composer.Text;
        var caret = Composer.CaretIndex;
        var inserted = "@" + choice.Name + " ";
        Composer.Text = text[..at] + inserted + text[caret..];
        Composer.CaretIndex = at + inserted.Length;
    }

    private void Composer_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // O clique na lista de menções leva o foco para ela: a lista fica aberta para o clique escolher o nome.
        if (e.NewFocus is DependencyObject target && (MentionList == target || MentionList.IsAncestorOf(target))) return;
        MentionPopup.IsOpen = false;
    }

    private void MentionList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        AcceptMention();
        Composer.Focus();
    }
}
