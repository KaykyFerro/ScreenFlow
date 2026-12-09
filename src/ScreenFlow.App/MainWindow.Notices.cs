using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ScreenFlow.App.Pages;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Notifications;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App;

/// <summary>
/// (1.7.9) A central de notificações na janela principal: transforma os eventos (mensagem, menção, amizade, pessoa ao vivo,
/// arquivo, pedido de controle, chamada) em registros da central, decide som e pop-up (política, limite, foco, tela cheia),
/// mostra a notificação do Windows em segundo plano e abre o destino ao clicar. Os eventos chegam de threads de rede: tudo
/// que mexe na tela vai para a thread da janela antes.
/// </summary>
public partial class MainWindow
{
    private readonly PopupLimiter _limiter = new();
    private readonly ObservableCollection<NoticeItem> _noticeItems = [];
    private int _noticeChangePending;

    private void InitNotifications()
    {
        NoticeList.ItemsSource = _noticeItems;
        if (!AppServices.DemoMode) Notifications.Start();
        // Muitas mudanças seguidas (30 mensagens de uma vez) viram uma atualização só da tela.
        Notifications.Changed += () =>
        {
            if (Interlocked.Exchange(ref _noticeChangePending, 1) == 0) Dispatcher.BeginInvoke(OnNoticesChanged);
        };
        Notifications.Posted += (record, outcome) => Dispatcher.BeginInvoke(() => OnNoticePosted(record, outcome));
        NativeToast.Clicked += id => Dispatcher.BeginInvoke(() => OnNativeToastClicked(id));
        AppServices.Direct.FriendAccepted += OnFriendAccepted;
        InitCriticalNotices();
        UpdateBell();
    }

    private void OnNoticesChanged()
    {
        Interlocked.Exchange(ref _noticeChangePending, 0);
        if (_cleanedUp) return;
        UpdateBell();
        if (NotificationsPopup.IsOpen) Notifications.Fill(_noticeItems);
        UpdateTray();
    }

    // ───────────────────────── Sininho ─────────────────────────

    private void UpdateBell()
    {
        var unread = Notifications.Unread;
        BellBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        BellCount.Text = unread > 9 ? "9+" : unread.ToString();
        var empty = Notifications.Center.Count == 0;
        NoNotices.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        NoticeActions.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        MarkRead.IsEnabled = unread > 0;
    }

    private void Bell_Click(object sender, RoutedEventArgs e)
    {
        if (!NotificationsPopup.IsOpen) Notifications.Fill(_noticeItems);
        NotificationsPopup.IsOpen = !NotificationsPopup.IsOpen;
    }

    private void MarkRead_Click(object sender, RoutedEventArgs e) => Notifications.MarkAllRead();

    private void ClearNotices_Click(object sender, RoutedEventArgs e) => Notifications.Center.Clear();

    private void NoticeRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NoticeItem item) return;
        NotificationsPopup.IsOpen = false;
        OpenNotice(item.Record);
    }

    private void NoticeRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NoticeItem item) return;
        Notifications.Remove(item.Id);
        NativeToast.Withdraw(item.Id);
    }

    private void OpenNotificationCenter()
    {
        ShowFromTray();
        Notifications.Fill(_noticeItems);
        NotificationsPopup.IsOpen = true;
    }

    // ───────────────────────── Abrir o destino ─────────────────────────

    /// <summary>
    /// O despachante único: clicar num aviso (na central, no pop-up ou na notificação do Windows) abre o destino dele e
    /// marca como lido. Conversa e canal também leem tudo o que era daquele destino.
    /// </summary>
    public void OpenNotice(NotificationRecord record)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OpenNotice(record));
            return;
        }
        if (_cleanedUp) return;
        Notifications.Center.MarkRead(record.Id);
        NativeToast.Withdraw(record.Id);
        if (Notifications.ActionOf(record.Id) is { } own)
        {
            ShowFromTray();
            own.Run();
            return;
        }
        switch (record.TargetType)
        {
            case NotificationTargetType.Direct when record.PeerId is { } peer:
                OpenConversation(peer);
                break;
            case NotificationTargetType.Channel:
                OpenChannel(record.ServerId, record.Channel);
                break;
            case NotificationTargetType.Friends:
                ShowFromTray();
                OpenFriends(record.Kind == NotificationKind.FriendAccepted ? HomeTab.Available : HomeTab.Pending);
                break;
            case NotificationTargetType.RemoteControl:
                ShowFromTray();
                RemoteControlDialog.Show(this);
                break;
            case NotificationTargetType.Call:
                ShowFromTray();
                OpenCall();
                break;
            case NotificationTargetType.Updates:
                ShowFromTray(UpdatesPage);
                break;
            default:
                ShowFromTray();
                break;
        }
        if (record.TargetType is NotificationTargetType.Direct or NotificationTargetType.Channel)
            Notifications.Center.MarkReadByTarget(record.Target);
    }

    private void OnNativeToastClicked(string id)
    {
        if (Notifications.Center.Get(id) is { } record) OpenNotice(record);
        else ShowFromTray();
    }

    // ───────────────────────── Eventos → registros ─────────────────────────

    private void OnDirectMessage(DirectArrival arrival)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnDirectMessage(arrival)); return; }
        var peer = arrival.Peer;
        Notifications.Post(new NotificationRecord
        {
            Id = $"dm:{peer:N}:{(arrival.MessageId != 0 ? arrival.MessageId.ToString() : Guid.NewGuid().ToString("N"))}",
            Kind = NotificationKind.DirectMessage,
            Title = $"{arrival.Name} · mensagem direta",
            Body = NotificationText.Body(arrival.Preview, Notifications.ShowPreview),
            SenderName = arrival.Name, SenderId = peer,
            TargetType = NotificationTargetType.Direct, PeerId = peer,
            GroupKey = $"dm:{peer:N}",
        });
    }

    /// <summary>
    /// Mensagem nova de canal (não de canal silenciado: esse nem chega aqui). Com a sala aberta e na frente, a bolinha do
    /// canal já avisa e nada é registrado.
    /// </summary>
    private void OnRoomMessage(ChatRow row)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnRoomMessage(row)); return; }
        if (AppServices.Room.IsChatInFront?.Invoke() == true) return;
        var preview = row.Transfer is { } file
            ? (row.HasText ? $"📎 {NotificationText.Preview(row.Text, 100)}" : $"📎 mandou {file.Name} ({file.File.SizeText})")
            : row.HasImage
                ? (row.HasText ? $"📷 {NotificationText.Preview(row.Text, 100)}" : "📷 mandou uma imagem")
                : NotificationText.Preview(row.Text, 110);
        // (1.5.0) Num servidor por rede, o aviso diz de qual servidor é (e o canal pelo nome que aparece).
        var channelName = RoomChannels.IsDefaultText(row.ChannelName) ? null : $"#{(row.ChannelDisplay is { Length: > 0 } shown ? shown : row.ChannelName)}";
        var where = (channelName, row.ServerName) switch
        {
            (null, null) => null,
            ({ } name, null) => name,
            (null, { } server) => server,
            ({ } name, { } server) => $"{name} · {server}",
        };
        var mention = row.MentionsMe;
        var place = where ?? "na sala da rede";
        var scope = $"{row.ServerId:N}:{row.ChannelName}";
        Notifications.Post(new NotificationRecord
        {
            Id = $"ch:{scope}:{row.AuthorId:N}:{row.MessageId}",
            Kind = mention ? NotificationKind.Mention : NotificationKind.ChannelMessage,
            Title = mention ? $"{row.Author} mencionou você em {place}" : where is null ? $"{row.Author} na sala da rede" : $"{row.Author} em {where}",
            Body = Notifications.ShowPreview ? preview : NotificationText.HiddenPreview,
            SenderName = row.Author, SenderId = row.AuthorId,
            TargetType = NotificationTargetType.Channel, ServerId = row.ServerId, Channel = row.ChannelName,
            GroupKey = $"{(mention ? "mention" : "ch")}:{scope}",
        });
    }

    /// <summary>Alguém pediu para ser seu amigo.</summary>
    private void OnFriendRequest(FriendRow row)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnFriendRequest(row)); return; }
        Notifications.Post(new NotificationRecord
        {
            Id = DirectService.FriendRequestNoticeId(row.Id),
            Kind = NotificationKind.FriendRequest,
            Title = $"{row.Name} quer ser seu amigo",
            Body = "Abra para aceitar ou recusar.",
            SenderName = row.Name, SenderId = row.Id,
            TargetType = NotificationTargetType.Friends, PeerId = row.Id,
        });
    }

    /// <summary>Alguém aceitou o seu pedido de amizade.</summary>
    private void OnFriendAccepted(FriendRow row)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnFriendAccepted(row)); return; }
        Notifications.Post(new NotificationRecord
        {
            Id = $"friend-ok:{row.Id:N}:{DateTime.UtcNow.Ticks}",
            Kind = NotificationKind.FriendAccepted,
            Title = $"{row.Name} aceitou seu pedido de amizade",
            Body = "Vocês agora são amigos.",
            SenderName = row.Name, SenderId = row.Id,
            TargetType = NotificationTargetType.Friends, PeerId = row.Id,
        });
    }

    private void OnPersonWentLive(RoomPersonRow person)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnPersonWentLive(person)); return; }
        var id = $"live:{person.Id:N}:{DateTime.UtcNow.Ticks}";
        Notifications.SetAction(id, person.ActionText, () => WatchPerson(person));
        Notifications.Post(new NotificationRecord
        {
            Id = id,
            Kind = NotificationKind.PersonLive,
            Title = $"{person.Name} está ao vivo",
            Body = $"Transmitindo {person.LiveDescription}.",
            SenderName = person.Name, SenderId = person.Id,
            GroupKey = $"live:{person.Id:N}",
        });
    }

    /// <summary>Um arquivo do chat terminou de baixar (conferido) ou parou de vez.</summary>
    private void OnFileFinished(FileTransferItem item)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnFileFinished(item)); return; }
        if (item.State == Core.Files.FileDownloadState.Completed)
        {
            var id = $"file:{DateTime.UtcNow.Ticks}";
            Notifications.SetAction(id, "Mostrar na pasta", () => AppServices.Files.ShowInFolder(item));
            Notifications.Post(new NotificationRecord
            {
                Id = id, Kind = NotificationKind.FileReceived,
                Title = $"\"{NotificationText.Preview(item.Name, 80)}\" baixado",
                Body = "Baixado e conferido.",
            });
        }
        else if (item.Error is { } problem)
            Toast($"\"{item.Name}\": {problem}", ToastKind.Warning);
    }

    // ───────────────────────── Som e pop-up ─────────────────────────

    /// <summary>
    /// Um aviso novo entrou na central (já está lá, haja o que houver): decide se toca som e se aparece pop-up. A política
    /// (Não perturbar e as preferências) e o limite só mexem nisso; o registro e o contador do sininho não dependem deles.
    /// </summary>
    private void OnNoticePosted(NotificationRecord record, NotificationPostOutcome outcome)
    {
        if (_cleanedUp || AppServices.DemoMode) return;
        if (NotificationPolicy.SourceOf(record.Kind) is not { } source) return; // versão nova, firewall...: só o sininho
        var decision = AppServices.Presence.Decide(source);
        var critical = record.Critical;
        var now = DateTimeOffset.UtcNow;
        if (decision.Sound && !decision.Quiet && _limiter.Allow(PopupChannel.Sound, critical, now))
            AppSoundPlayer.Shared.Play(SoundOf(record.Kind));
        if (!decision.Toast) return;

        if (IsInBackground)
        {
            // Em tela cheia de outro programa (jogo, vídeo): sem pop-up, para não atrapalhar. Fica o sininho e a dica da
            // bandeja. Pedido crítico ainda aparece (a notificação do Windows não rouba o foco).
            if (!critical && AppServices.Presence.ForegroundCoversMonitor()) return;
            if (!_limiter.Allow(PopupChannel.Native, critical, now)) return;
            ShowBackgroundNotice(record);
            return;
        }
        if (!_limiter.Allow(PopupChannel.InApp, critical, now)) return;
        ShowInAppNotice(record);
    }

    private void ShowInAppNotice(NotificationRecord record)
    {
        var text = record.Body.Length > 0 ? $"{record.Title}: {record.Body}" : record.Title;
        var own = Notifications.ActionOf(record.Id);
        var kind = record.Critical ? ToastKind.Warning : record.Kind is NotificationKind.FriendAccepted or NotificationKind.FileReceived ? ToastKind.Success : ToastKind.Info;
        Toast(text, kind, own?.Text ?? ActionLabel(record), () => OpenNotice(record));
    }

    private static string? ActionLabel(NotificationRecord record) => record.Kind switch
    {
        NotificationKind.DirectMessage => "Responder",
        NotificationKind.ChannelMessage or NotificationKind.Mention => "Responder",
        NotificationKind.FriendRequest => "Ver pedido",
        NotificationKind.FriendAccepted => "Ver amigos",
        NotificationKind.RemoteControlRequest => "Responder",
        NotificationKind.IncomingCall => "Atender",
        _ => null,
    };

    /// <summary>
    /// Janela em segundo plano: notificação nativa do Windows; se ela não puder aparecer (sem atalho com o AppUserModelID,
    /// política do Windows), o balão da bandeja leva o aviso. Sem os dois, o aviso fica no sininho e na dica da bandeja.
    /// </summary>
    private void ShowBackgroundNotice(NotificationRecord record)
    {
        if (NativeToast.TryShow(record, onFailed: () => Dispatcher.BeginInvoke(() => ShowBalloon(record)))) return;
        ShowBalloon(record);
    }

    /// <summary>
    /// O balão da bandeja de um aviso. Só existe um balão por vez: se o anterior ainda não foi clicado (ou este é um grupo),
    /// o clique abre a central de notificações, onde os dois estão, em vez de perder a ação do primeiro.
    /// </summary>
    private void ShowBalloon(NotificationRecord record)
    {
        if (_tray is null)
        {
            Log.Info("Aviso guardado só na central: sem notificação do Windows nem ícone da bandeja.");
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var pending = _balloonAction is not null && now - _balloonShownAt < TimeSpan.FromSeconds(30);
        var several = record.Count > 1 || (pending && _balloonRecord?.Id != record.Id);
        TrayNotify(record.Title, record.Body.Length > 0 ? record.Body : "Clique para abrir.", several ? OpenNotificationCenter : () => OpenNotice(record), quiet: true);
        _balloonRecord = record;
    }

    private static AppSound SoundOf(NotificationKind kind) => kind switch
    {
        NotificationKind.DirectMessage => AppSound.DirectMessage,
        NotificationKind.ChannelMessage or NotificationKind.Mention => AppSound.Message,
        _ => AppSound.Alert,
    };
}
