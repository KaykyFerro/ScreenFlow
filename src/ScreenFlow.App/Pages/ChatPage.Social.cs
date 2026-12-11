using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.6.0) O chat além das mensagens: responder, excluir, cancelar o envio, "fulano está digitando…", o botão de convite
/// e as enquetes para expulsar alguém.
/// </summary>
public partial class ChatPage
{
    private ChatReply? _reply;
    private RoomServer? _socialServer;
    private bool _typingAnimating;

    // ───────────────────────── Ligação com o servidor aberto ─────────────────────────

    /// <summary>Passa a ouvir o servidor aberto (quem está digitando e as enquetes).</summary>
    private void BindSocial()
    {
        var server = AppServices.Room.Active;
        if (ReferenceEquals(server, _socialServer)) return;
        if (_socialServer is { } old)
        {
            old.TypingChanged -= UpdateTyping;
            old.Polls.CollectionChanged -= OnPollsChanged;
            old.AdminPolls.CollectionChanged -= OnPollsChanged;
            old.GovernanceChanged -= UpdateEmojiButton;
            old.GovernanceChanged -= UpdateRestrictions;
        }
        _socialServer = server;
        server.TypingChanged += UpdateTyping;
        server.Polls.CollectionChanged += OnPollsChanged;
        server.AdminPolls.CollectionChanged += OnPollsChanged;
        server.GovernanceChanged += UpdateEmojiButton;
        server.GovernanceChanged += UpdateRestrictions;
        UpdateEmojiButton();
        PollList.ItemsSource = server.Polls;
        AdminPollList.ItemsSource = server.AdminPolls;
        StartRestrictionTimer();
        // O timer só roda com a página na tela (fora dela não há o que atualizar).
        Unloaded += (_, _) => _restrictionTimer?.Stop();
        Loaded += (_, _) => StartRestrictionTimer();
        ClearReply();
        UpdateTyping();
        UpdatePolls();
    }

    private void OnPollsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdatePolls();

    private void UpdatePolls()
    {
        PollList.Visibility = !DirectMode && _socialServer?.Polls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AdminPollList.Visibility = !DirectMode && _socialServer?.AdminPolls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ───────────────────────── Castigos por enquete (1.8.3) ─────────────────────────

    private System.Windows.Threading.DispatcherTimer? _restrictionTimer;
    private bool _restrictionApplied;

    /// <summary>Confere a cada 2 s se um castigo (silêncio no chat, chat proibido) começou ou acabou.</summary>
    private void StartRestrictionTimer()
    {
        if (_restrictionTimer is null)
        {
            _restrictionTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _restrictionTimer.Tick += (_, _) => UpdateRestrictions();
        }
        _restrictionTimer.Start();
        UpdateRestrictions();
    }

    /// <summary>
    /// Quem foi proibido de escrever fica sem a caixa de mensagem; quem foi proibido de ver o chat não vê as mensagens. Os
    /// outros PCs também deixam de ler quem está proibido de escrever.
    /// </summary>
    private void UpdateRestrictions()
    {
        if (!IsLoaded || _socialServer is not { } server) return;
        if (DirectMode || !server.IsSpace)
        {
            if (_restrictionApplied) ClearRestrictions();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var rules = server.Rules;
        var banned = rules.IsChatBanned(server.SelfId, now);
        var muted = rules.IsChatMuted(server.SelfId, now);
        // (1.8.3) Canal travado por enquete: só o dono e quem gerencia o servidor escrevem nele.
        var channel = server.CurrentText.IsDefaultText ? null : server.CurrentText.Name;
        var locked = !banned && !muted && rules.IsChannelLocked(channel, now) && !rules.IsOwner(server.SelfId) && !rules.Can(server.SelfId, SpacePermission.ManageServer);
        if (!banned && !muted && !locked)
        {
            // Modo lento e ensurdecer não tiram o chat: só avisam.
            var slowed = rules.IsChatSlowed(server.SelfId, now);
            var deaf = rules.IsDeafened(server.SelfId, now);
            if (_restrictionApplied) ClearRestrictions();
            if (slowed || deaf)
            {
                RestrictionText.Text = slowed && deaf
                    ? $"Uma enquete do servidor deixou você em modo lento ({AdminPolls.SlowChatSeconds} s entre mensagens) e sem ouvir a chamada, por um tempo."
                    : slowed
                        ? $"Uma enquete do servidor deixou você em modo lento: uma mensagem a cada {AdminPolls.SlowChatSeconds} segundos, por um tempo."
                        : "Uma enquete do servidor deixou você sem ouvir a chamada por um tempo.";
                RestrictionBanner.Visibility = Visibility.Visible;
            }
            else RestrictionBanner.Visibility = Visibility.Collapsed;
            return;
        }
        _restrictionApplied = true;
        var key = banned ? AdminAction.BanChat : AdminAction.MuteChat;
        var until = locked
            ? (rules.Decrees.TryGetValue((AdminPolls.ArgOf(AdminAction.LockChannel, channel ?? RoomChannels.DefaultTextName), AdminAction.LockChannel), out var lockDecree) ? DateTimeOffset.FromUnixTimeMilliseconds(lockDecree.Until) : now)
            : rules.Decrees.TryGetValue((server.SelfId, key), out var decree) ? DateTimeOffset.FromUnixTimeMilliseconds(decree.Until) : now;
        var left = until - now;
        var time = left.TotalMinutes >= 1 ? $"{Math.Ceiling(left.TotalMinutes):0} min" : $"{Math.Max(1, (int)left.TotalSeconds)} s";
        RestrictionText.Text = locked
            ? $"Uma enquete do servidor travou este canal por mais {time}: só o dono e quem gerencia o servidor escrevem nele. Você ainda lê."
            : banned
                ? $"Uma enquete do servidor tirou o chat de você por mais {time}: você não vê nem escreve mensagens."
                : $"Uma enquete do servidor proibiu você de escrever por mais {time}. Você ainda lê o chat.";
        RestrictionBanner.Visibility = Visibility.Visible;
        Composer.IsEnabled = false;
        AttachButton.IsEnabled = false;
        MicButton.IsEnabled = false;
        StickerButton.IsEnabled = false;
        SendButton.IsEnabled = false;
        MessageList.Visibility = banned ? Visibility.Collapsed : Visibility.Visible;
        if (banned) NoMessages.Visibility = Visibility.Collapsed;
    }

    private void ClearRestrictions()
    {
        _restrictionApplied = false;
        RestrictionBanner.Visibility = Visibility.Collapsed;
        MessageList.Visibility = Visibility.Visible;
        NoMessages.Visibility = _messages is { Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
        var open = _socialServer?.HasNoTextChannel != true;
        Composer.IsEnabled = open;
        AttachButton.IsEnabled = open;
        MicButton.IsEnabled = open;
        StickerButton.IsEnabled = open;
        UpdateComposer();
    }

    private void AdminPollYes_Click(object sender, RoutedEventArgs e) => AdminVote(sender, yes: true);

    private void AdminPollNo_Click(object sender, RoutedEventArgs e) => AdminVote(sender, yes: false);

    private void AdminVote(object sender, bool yes)
    {
        if ((sender as FrameworkElement)?.Tag is not AdminPollRow poll || _socialServer is not { } server) return;
        if (server.VoteAdminPoll(poll, yes) is { } problem) _shell.Toast(problem, ToastKind.Warning);
    }

    /// <summary>Abre uma enquete de administração sobre <paramref name="person"/>: pergunta o que fazer e por quanto tempo.</summary>
    internal void StartAdminPoll(Guid person, string name)
    {
        var server = AppServices.Room.Active;
        if (AdminPollDialog.Ask(Window.GetWindow(this), name, server.AdminChoices(person), server.GiveableRoles()) is not { } request) return;
        Report(server.StartAdminPoll(request.Action, person, request.Seconds, request.Text));
    }

    /// <summary>(1.8.4) "Criar enquete" do botão "+": escolhe a ação, quem e quanto tempo, e abre. Sem poder, diz o motivo.</summary>
    internal void StartNewPoll()
    {
        var server = AppServices.Room.Active;
        if (DirectMode || !server.IsSpace) { _shell.Toast("Enquetes só existem dentro de um servidor. Abra um servidor para criar uma.", ToastKind.Info); return; }
        if (server.PollRefusal() is { } refusal)
        {
            if (server.IsSpace && !server.Rules.HasOwner && server.Space?.Secret is not null)
                _shell.Toast(refusal, ToastKind.Info, "Cargos", () => ServerRolesWindow.Show(Window.GetWindow(this), server));
            else _shell.Toast(refusal, ToastKind.Info);
            return;
        }
        if (NewPollDialog.Ask(Window.GetWindow(this), server) is not { } request) return;
        Report(server.StartAdminPoll(request.Action, request.Target, request.Seconds, request.Text));
    }

    /// <summary>(1.8.3) Abre uma enquete do servidor: renomear, travar um canal ou limpar um chat.</summary>
    internal void StartServerPoll(RoomServer server)
    {
        if (ServerPollDialog.Ask(Window.GetWindow(this), server.DisplayName, server.PollableChannels()) is not { } request) return;
        Report(server.StartAdminPoll(request.Action, Guid.Empty, request.Seconds, request.Text));
    }

    /// <summary>(1.8.3) Abre uma enquete para fixar a mensagem para todo mundo.</summary>
    internal void StartPinPoll(ChatRow row)
    {
        if (ServerPollDialog.AskPinDuration(Window.GetWindow(this)) is not { } seconds) return;
        Report(AppServices.Room.Active.StartPinPoll(row, seconds));
    }

    private void Report(string? problem)
    {
        if (problem is not null) _shell.Toast(problem, ToastKind.Warning);
        else _shell.Toast("Enquete aberta. Quem pode votar já está vendo (1 minuto).", ToastKind.Success);
    }

    // ───────────────────────── Digitando ─────────────────────────

    private void UpdateTyping()
    {
        var server = _socialServer;
        var text = !DirectMode && server is not null ? server.TypingText : string.Empty;
        TypingText.Text = text;
        var recording = text.Length > 0 && server?.SomeoneRecording == true;
        TypingMic.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        TypingDots.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        TypingBar.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (text.Length > 0) StartTypingAnimation(recording);
        else StopTypingAnimation();
    }

    /// <summary>As três bolinhas sobem e descem uma depois da outra (ou o microfone pulsa, se é áudio).</summary>
    private void StartTypingAnimation(bool recording)
    {
        if (_typingAnimating) return;
        _typingAnimating = true;
        if (recording)
        {
            TypingMic.BeginAnimation(OpacityProperty, Pulse(0));
            return;
        }
        TypingMic.BeginAnimation(OpacityProperty, null);
        var delay = 0;
        foreach (var dot in new[] { Dot1, Dot2, Dot3 })
        {
            dot.BeginAnimation(OpacityProperty, Pulse(delay));
            delay += 160;
        }
    }

    private static DoubleAnimation Pulse(int delayMs) => new(0.25, 1, TimeSpan.FromMilliseconds(420))
    {
        AutoReverse = true,
        RepeatBehavior = RepeatBehavior.Forever,
        BeginTime = TimeSpan.FromMilliseconds(delayMs),
        EasingFunction = new SineEase(),
    };

    private void StopTypingAnimation()
    {
        if (!_typingAnimating) return;
        _typingAnimating = false;
        foreach (var dot in new UIElement[] { Dot1, Dot2, Dot3, TypingMic }) dot.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>Quem escreve avisa a sala (a cada tecla; o aviso só sai quando muda e de poucos em poucos segundos).</summary>
    private void NotifyTyping()
    {
        if (DirectMode || AppServices.DemoMode || _socialServer is not { } server) return;
        server.SetActivity(string.IsNullOrWhiteSpace(Composer.Text) ? ChatActivity.None : ChatActivity.Typing);
    }

    /// <summary>Gravando uma mensagem de voz: avisa (e para de avisar quando acaba).</summary>
    private void NotifyRecording(bool recording)
    {
        if (DirectMode || AppServices.DemoMode || _socialServer is not { } server) return;
        server.SetActivity(recording ? ChatActivity.Recording : string.IsNullOrWhiteSpace(Composer.Text) ? ChatActivity.None : ChatActivity.Typing);
    }

    // ───────────────────────── Responder ─────────────────────────

    private void StartReply(ChatRow row)
    {
        if (_socialServer?.ReplyTo(row) is not { } reply) return;
        _reply = reply;
        ReplyTitle.Text = $"Respondendo a {reply.AuthorName}";
        ReplyText.Text = reply.Snippet.Length > 0 ? reply.Snippet : "Mensagem sem texto";
        ReplyBar.Visibility = Visibility.Visible;
        if (!AppServices.DemoMode) Composer.Focus();
    }

    private void ClearReply()
    {
        _reply = null;
        ReplyBar.Visibility = Visibility.Collapsed;
    }

    private void CancelReply_Click(object sender, RoutedEventArgs e)
    {
        ClearReply();
        Composer.Focus();
    }

    // ───────────────────────── Menu da mensagem ─────────────────────────

    private void Message_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement row || row.DataContext is not ChatRow message || e.Handled) return;
        // A imagem e o cartão do arquivo têm menu próprio, e um texto selecionado usa o menu de copiar do próprio texto.
        for (var element = e.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, row); element = ParentOf(element))
        {
            if (element is FrameworkElement { ContextMenu: not null }) return;
            if (element is TextBox { SelectionLength: > 0 }) return;
        }
        e.Handled = true;
        var server = _socialServer;
        var menu = new ContextMenu { PlacementTarget = row };
        if (message.DirectPeer is null && server is not null)
        {
            if (!DirectMode) menu.Items.Add(MenuItemFor("Responder", "", () => StartReply(message)));
        }
        AddExtraMenuItems(menu, message);
        if (message.Text.Length > 0) menu.Items.Add(MenuItemFor("Copiar o texto", "", () => CopyText(message.Text, "Texto copiado.")));
        if (message.Invite is { } invite) menu.Items.Add(MenuItemFor("Copiar o convite", "", () => CopyText(invite.Code, "Convite copiado.")));
        if (server is not null && message.DirectPeer is null)
        {
            if (server.CanCancelSend(message)) menu.Items.Add(MenuItemFor("Cancelar o envio", "", () => CancelSend(message), danger: true));
            else if (server.CanDelete(message)) menu.Items.Add(MenuItemFor("Excluir a mensagem", "", () => DeleteMessage(message), danger: true));
        }
        if (menu.Items.Count == 0) return;
        menu.IsOpen = true;
    }

    /// <summary>O pai na árvore visual (ou na lógica, para os pedaços de texto, como um link, que não são visuais).</summary>
    private static DependencyObject? ParentOf(DependencyObject element)
        => element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    private void DeleteMessage(ChatRow row)
    {
        var server = _socialServer;
        if (server is null) return;
        var others = !row.IsMine;
        if (!ConfirmDialog.Ask(Window.GetWindow(this), "Excluir a mensagem?",
                others ? $"A mensagem de {row.Author} some para todo mundo do servidor."
                       : "A mensagem some para todo mundo. Quem já leu continua sabendo o que dizia.",
                "Excluir", danger: true)) return;
        if (server.Delete(row) is { } problem) _shell.Toast(problem, ToastKind.Warning);
    }

    private void CancelSend(ChatRow row)
    {
        var server = _socialServer;
        if (server is null) return;
        var file = row.Transfer is { CanStopSharing: true };
        if (!ConfirmDialog.Ask(Window.GetWindow(this), "Cancelar o envio?",
                file ? "O arquivo deixa de ser compartilhado e a mensagem some para todo mundo. Quem já baixou fica com a cópia."
                     : "A mensagem some para todo mundo, inclusive para quem ainda não recebeu.",
                "Cancelar o envio", danger: true)) return;
        if (server.CancelSend(row) is { } problem) _shell.Toast(problem, ToastKind.Warning);
    }

    // ───────────────────────── Convite ─────────────────────────

    private ChatRow? _playingRow;

    /// <summary>(1.6.4) Toca o link dentro da própria mensagem (um player por vez; o anterior volta a ser cartão).</summary>
    private void WatchEmbed_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ChatRow { Embed: not null } row) return;
        if (!ReferenceEquals(_playingRow, row)) _playingRow?.StopEmbed();
        _playingRow = row;
        row.PlayEmbed();
    }

    private void CloseEmbed_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ChatRow row) return;
        row.StopEmbed();
        if (ReferenceEquals(_playingRow, row)) _playingRow = null;
    }

    /// <summary>Passa o player para uma janela maior (e fecha o da mensagem, para não tocar duas vezes).</summary>
    private void PopOutEmbed_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ChatRow { PlayingEmbed: { } embed } row) return;
        CloseEmbed_Click(sender, e);
        EmbedPlayerWindow.Show(Window.GetWindow(this), embed);
    }

    private void JoinInvite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ChatRow { Invite: { } found }) return;
        var room = AppServices.Room;
        // Já está nele: só abre.
        if (room.FindServerByInvite(found.Invite) is { } existing)
        {
            room.ShowServer(existing);
            _shell.Toast($"Você já está em {existing.DisplayName}. Abri o servidor.", ToastKind.Info);
            return;
        }
        if (!ConfirmDialog.Ask(Window.GetWindow(this), "Entrar no servidor?",
                $"Você vai entrar em \"{found.Invite.Name}\". Quem tem o convite lê e escreve nele; as conversas ficam cifradas com a chave do servidor.",
                "Entrar no servidor")) return;
        var (server, problem) = room.JoinInviteServer(found.Code, null, null, []);
        if (server is null) _shell.Toast(problem ?? "Não deu para entrar no servidor.", ToastKind.Warning);
        else _shell.Toast($"Você entrou em {server.DisplayName}. Quem estiver nele aparece em alguns segundos.", ToastKind.Success);
    }

    // ───────────────────────── Enquete ─────────────────────────

    private void PollYes_Click(object sender, RoutedEventArgs e) => Vote(sender, yes: true);

    private void PollNo_Click(object sender, RoutedEventArgs e) => Vote(sender, yes: false);

    private void Vote(object sender, bool yes)
    {
        if ((sender as FrameworkElement)?.Tag is not PollRow poll || _socialServer is not { } server) return;
        if (server.VotePoll(poll, yes) is { } problem) _shell.Toast(problem, ToastKind.Warning);
    }

    /// <summary>Abre a enquete para expulsar <paramref name="person"/> (menu da pessoa), depois de confirmar.</summary>
    internal void StartKickPoll(Guid person, string name)
    {
        var server = AppServices.Room.Active;
        if (!ConfirmDialog.Ask(Window.GetWindow(this), "Abrir enquete de expulsão?",
                $"Todo mundo que pode votar vê a pergunta \"Expulsar {name}?\" por 2 minutos. Se passar de metade dos votos, {name} fica fora do servidor por 1 hora.",
                "Abrir a enquete", danger: true)) return;
        if (server.StartKickPoll(person) is { } problem) _shell.Toast(problem, ToastKind.Warning);
        else _shell.Toast("Enquete aberta. Quem pode votar já está vendo.", ToastKind.Success);
    }
}
