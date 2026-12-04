using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.7.0) A chamada, no centro da janela: a grade com as transmissões que você assiste e quem está na voz (clique num
/// quadro para pôr em foco), o chat ao lado, e a barra de botões (microfone, câmera, tela, festa, controle remoto e
/// sair). Num canal chamado "Palco" quem fala é quem está com o microfone ligado; os outros ouvem.
/// </summary>
public partial class CallView : UserControl
{
    private readonly MainWindow _shell;
    private readonly PlayerPane _pane;
    private readonly Dictionary<Guid, VoiceTile> _tiles = [];
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly HashSet<ChatRow> _chatRows = [];
    private System.Collections.ObjectModel.ObservableCollection<ChatRow>? _chatSource;
    private DateTime? _connectedSince;
    private string? _lastChannelKey;
    private bool _refreshQueued;

    public CallView(MainWindow shell, PlayerPane pane)
    {
        _shell = shell;
        _pane = pane;
        InitializeComponent();
        PaneHost.Children.Add(pane);
        pane.FocusChanged += OnFocusChanged;
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    /// <summary>A grade sai daqui (a tela cheia põe ela por cima da janela toda).</summary>
    public PlayerPane TakePane()
    {
        PaneHost.Children.Remove(_pane);
        return _pane;
    }

    public void ReturnPane()
    {
        if (!PaneHost.Children.Contains(_pane)) PaneHost.Children.Add(_pane);
    }

    private static RoomService Room => AppServices.Room;

    // ───────────────────────── Ligações ─────────────────────────

    private void Attach()
    {
        Room.Changed += QueueRefresh;
        Room.StageChanged += QueueRefresh;
        Room.ActiveServerChanged += OnActiveServerChanged;
        Room.CurrentTextChanged += BindChat;
        Room.VoiceMembers.CollectionChanged += OnVoiceMembersChanged;
        // (1.7.6) Alguém começou ou parou de transmitir (você inclusive): o botão Assistir do quadro dela se atualiza na hora.
        _shell.LiveStateChanged += QueueRefresh;
        _clock.Tick += Clock_Tick;
        _clock.Start();
        BindChat();
        Refresh();
    }

    private void Detach()
    {
        Room.Changed -= QueueRefresh;
        Room.StageChanged -= QueueRefresh;
        Room.ActiveServerChanged -= OnActiveServerChanged;
        Room.CurrentTextChanged -= BindChat;
        Room.VoiceMembers.CollectionChanged -= OnVoiceMembersChanged;
        _shell.LiveStateChanged -= QueueRefresh;
        _clock.Tick -= Clock_Tick;
        _clock.Stop();
        if (_chatSource is not null) _chatSource.CollectionChanged -= OnChatChanged;
        _chatSource = null;
    }

    private void OnActiveServerChanged() => Dispatcher.BeginInvoke(() =>
    {
        BindChat();
        Refresh();
    });

    private void OnVoiceMembersChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _refreshQueued = false;
            Refresh();
        }, DispatcherPriority.Background);
    }

    /// <summary>Chamado de fora (os players mudaram, a transmissão começou ou acabou).</summary>
    public void RefreshNow() => QueueRefresh();

    private void Clock_Tick(object? sender, EventArgs e)
    {
        UpdateInfo();
        // (1.7.6) Rede de segurança: o botão Assistir confere se a pessoa está ao vivo a cada segundo, mesmo que nenhum aviso tenha chegado.
        foreach (var tile in _tiles.Values) tile.RefreshWatch();
    }

    // ───────────────────────── Estado da tela ─────────────────────────

    private string? VoiceChannelKey
        => Room.VoiceServer is { VoiceChannel: { } channel } server ? server.VoiceChannelName(channel) : null;

    /// <summary>
    /// Canal chamado "Palco": quem tem o microfone ligado fala; os outros ouvem. (1.7.0) Num servidor com dono, só quem
    /// modera pode falar (<see cref="StageRules"/>): a voz dos outros não toca no ScreenFlow 1.7.
    /// </summary>
    private bool IsStage => StageRules.IsStage(VoiceChannelKey);

    /// <summary>(1.7.0) A pessoa pode falar no Palco (fora do Palco, sempre).</summary>
    private static bool CanSpeak(Guid member) => Room.VoiceServer?.CanBeHeard(member) ?? true;

    private static bool SelfCanSpeak => CanSpeak(AppServices.Room.SelfId);

    private void Refresh()
    {
        var inVoice = Room.InVoice;
        if (inVoice) _connectedSince ??= DateTime.UtcNow;
        else _connectedSince = null;

        // (1.7.1) Quem você está assistindo aparece só uma vez: o quadro da pessoa é a própria transmissão (como na prévia).
        var watched = new HashSet<Guid>();
        foreach (var view in _pane.Views)
        {
            if (view.PersonId is not { } id) continue;
            watched.Add(id);
            var person = Room.FindPerson(id);
            var self = id == Room.SelfId;
            var name = self ? "Você" : person?.Name ?? view.Session.HostName;
            var what = (self ? _shell.TransmitPage.LiveMode : person?.LiveMode) switch { StreamMode.Camera => "câmera", StreamMode.AudioOnly => "festa de música", StreamMode.Screen => "tela", _ => null };
            view.SetTileInfo(what is null ? name : $"{name} · {what}", self ? _shell.TransmitPage.Viewers : person?.Viewers ?? 0);
        }

        // Um quadrinho para cada pessoa que está no canal de voz.
        var present = new HashSet<Guid>();
        foreach (var member in Room.VoiceMembers.ToList())
        {
            if (watched.Contains(member.Id)) continue;
            present.Add(member.Id);
            if (_tiles.TryGetValue(member.Id, out var existing))
            {
                // A mesma pessoa noutra linha (trocou de servidor ou de canal com alguém em comum, ou você saiu e entrou):
                // o quadro antigo ficaria preso à linha velha (sem o anel de quem fala nem o microfone).
                if (existing.Member == member) continue;
                _pane.RemoveTile(existing);
                existing.Dispose();
            }
            var tile = new VoiceTile(member, this);
            _tiles[member.Id] = tile;
            _pane.AddTile(tile);
        }
        foreach (var id in _tiles.Keys.Where(id => !present.Contains(id)).ToList())
        {
            _pane.RemoveTile(_tiles[id]);
            _tiles[id].Dispose();
            _tiles.Remove(id);
        }
        foreach (var tile in _tiles.Values) tile.Refresh(IsStage);
        // (1.7.0) No Palco sem permissão de falar: o microfone fica desligado (os outros nem tocariam a sua voz).
        if (inVoice && IsStage && !SelfCanSpeak && !Room.MicrophoneOff) Room.SetMuted(true);

        // Entrou no Palco agora: entra mudo, como ouvinte (o botão do microfone sobe ao palco).
        var key = inVoice ? VoiceChannelKey : null;
        if (!string.Equals(key, _lastChannelKey, StringComparison.Ordinal))
        {
            _lastChannelKey = key;
            if (inVoice && IsStage && !Room.MicrophoneOff) Room.SetMuted(true);
        }
        if (IsStage) FocusStageSpeaker();

        var empty = !inVoice && _pane.TileCount == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        PaneHost.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyJoin.IsEnabled = Room.IsAvailable && !Room.IsJoining;
        EmptyJoin.Content = $"Entrar em {Room.SuggestedVoiceChannel}";

        ChannelText.Text = IsStage ? "Palco" : inVoice ? Room.VoiceChannel ?? "Chamada" : "Chamada";
        UpdateInfo();
        UpdateDock();
        UpdateFocusButton();
        if (ChatDrawer.Visibility == Visibility.Visible) UpdateChatHeader();
    }

    private void UpdateInfo()
    {
        var voice = Room.VoiceMembers.Count;
        var streams = _pane.Count + (_shell.IsTransmitting ? 1 : 0);
        var parts = new List<string>();
        if (IsStage)
        {
            var speaking = Room.VoiceMembers.Count(m => !m.Muted && !m.Deafened && CanSpeak(m.Id));
            parts.Add(speaking == 0 ? "ninguém no palco" : speaking == 1 ? "1 no palco" : $"{speaking} no palco");
            parts.Add($"{Math.Max(0, voice - speaking)} ouvindo");
        }
        else
        {
            parts.Add(voice == 1 ? "1 pessoa na sala" : $"{voice} pessoas na sala");
            if (streams > 0) parts.Add(streams == 1 ? "1 transmissão" : $"{streams} transmissões");
        }
        if (_connectedSince is { } since)
        {
            var elapsed = DateTime.UtcNow - since;
            parts.Add($"conectado há {(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
        }
        InfoText.Text = string.Join(" · ", parts);
    }

    private void UpdateDock()
    {
        var inVoice = Room.InVoice;
        var off = Room.MicrophoneOff;
        var stageListener = IsStage && !SelfCanSpeak;
        MicButton.IsEnabled = inVoice && !(stageListener && off);
        // (1.7.0) Ouvinte do Palco: em vez de subir sozinho, levanta a mão e quem modera dá a palavra.
        var canAsk = inVoice && stageListener && Room.VoiceServer is { IsSpace: true };
        HandButton.Visibility = canAsk ? Visibility.Visible : Visibility.Collapsed;
        var raised = Room.VoiceServer?.HandRaised == true;
        HandButton.Content = raised ? "✋ Baixar a mão" : "✋ Pedir para falar";
        HandButton.ToolTip = raised ? "Você pediu a palavra: quem modera o Palco vê a sua mão levantada. Clique para baixar a mão." : "Levantar a mão: o dono ou quem pode expulsar neste servidor aceita e você passa a falar";
        SetState(HandButton, raised ? DockState.On : DockState.Normal);
        SetState(MicButton, inVoice && off ? DockState.Off : DockState.Normal);
        MicButton.Content = off ? "" : "";
        MicButton.ToolTip = stageListener ? "No Palco deste servidor só fala quem modera (o dono, ou quem tem um cargo que pode expulsar)"
            : IsStage ? (off ? "Subir ao palco (ligar o microfone)" : "Descer do palco (desligar o microfone)")
            : off ? (Room.Deafened ? "Ligar o som e o microfone" : "Ligar o microfone") : "Desligar o microfone";

        var transmit = _shell.TransmitPage;
        var live = transmit.IsRunning;
        var mode = transmit.LiveMode;
        SetState(ScreenButton, live && mode == StreamMode.Screen ? DockState.On : DockState.Normal);
        ScreenButton.ToolTip = live && mode == StreamMode.Screen ? "Parar de transmitir a tela" : "Transmitir a tela";
        SetState(CameraButton, live && (mode == StreamMode.Camera || transmit.LiveCamera) ? DockState.On : DockState.Normal);
        CameraButton.ToolTip = live && mode == StreamMode.Screen ? (transmit.LiveCamera ? "Tirar a câmera de junto da tela" : "Mandar a câmera junto da tela")
            : live && mode == StreamMode.Camera ? "Desligar a câmera" : "Ligar a câmera";
        SetState(PartyButton, live && mode == StreamMode.AudioOnly ? DockState.On : DockState.Normal);
        SetState(EffectsButton, transmit.CameraEffectChoice is "blur" or "image" ? DockState.On : DockState.Normal);
        PartyButton.ToolTip = live && mode == StreamMode.AudioOnly ? "Parar a festa de música" : "Começar uma festa de música";

        var control = _pane.Views.FirstOrDefault(v => v.CanRemoteControl);
        RemoteButton.IsEnabled = control is not null;
        RemoteButton.ToolTip = control is null ? "Controle remoto: assista a uma tela de alguém que libere o controle" : "Pedir, usar ou largar o controle remoto desta transmissão";
        LeaveButton.IsEnabled = inVoice || Room.IsJoining;
    }

    private enum DockState { Normal, On, Off }

    private static void SetState(Button button, DockState state)
    {
        var (background, foreground, border) = state switch
        {
            DockState.On => ("Accent", "OnAccent", "Accent"),
            DockState.Off => ("Danger", "Text", "Danger"),
            _ => ("SurfaceRaised", "Text", "Border"),
        };
        button.SetResourceReference(Control.BackgroundProperty, background);
        button.SetResourceReference(Control.ForegroundProperty, foreground);
        button.SetResourceReference(Control.BorderBrushProperty, border);
    }

    // ───────────────────────── Foco ─────────────────────────

    /// <summary>Clique num quadro: ele passa para a área grande; clicar no que já está em foco volta para a grade.</summary>
    public void ToggleFocus(UIElement tile)
    {
        if (_pane.TileCount < 2) return;
        _pane.Focused = ReferenceEquals(_pane.Focused, tile) ? null : tile;
    }

    /// <summary>Um player foi clicado: põe em foco (o que já está em foco fica como está, para os botões dele funcionarem).</summary>
    public void OnPlayerClicked(PlayerView view)
    {
        if (_pane.TileCount < 2 || ReferenceEquals(_pane.Focused, view)) return;
        _pane.Focused = view;
    }

    private void OnFocusChanged()
    {
        UpdateFocusButton();
        foreach (var tile in _tiles.Values) tile.SetFocused(ReferenceEquals(_pane.Focused, tile));
    }

    /// <summary>(1.7.1) O botão ▣ do cabeçalho: põe a transmissão em foco, ou volta para a grade.</summary>
    private void UpdateFocusButton()
    {
        var focused = _pane.Focused is not null && _pane.TileCount > 1;
        UnfocusButton.IsEnabled = _pane.TileCount > 1;
        UnfocusButton.SetResourceReference(Control.ForegroundProperty, focused ? "AccentText" : "TextMuted");
        UnfocusButton.ToolTip = focused ? "Voltar para a grade (todos do mesmo tamanho)" : "Focar uma transmissão (ela fica grande e os outros ao lado)";
    }

    private void Unfocus_Click(object sender, RoutedEventArgs e)
    {
        if (_pane.Focused is not null) _pane.Focused = null;
        else if (_pane.TileCount > 1) _pane.Focused = (UIElement?)_pane.Views.FirstOrDefault() ?? _tiles.Values.FirstOrDefault(t => t.Speaking) ?? _tiles.Values.FirstOrDefault();
    }

    /// <summary>(1.7.1) O botão ✨: o fundo da câmera (sem efeito, desfocado ou uma imagem), na hora.</summary>
    private void Effects_Click(object sender, RoutedEventArgs e)
    {
        var transmit = _shell.TransmitPage;
        var current = transmit.CameraEffectChoice;
        var menu = new ContextMenu { PlacementTarget = EffectsButton, Placement = PlacementMode.Top };
        foreach (var (value, label) in new[] { ("none", "Sem efeito"), ("blur", "Desfocar o fundo"), ("image", "Trocar o fundo por uma imagem…") })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = current == value };
            item.Click += (_, _) =>
            {
                transmit.ChooseCameraEffect(value);
                QueueRefresh();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var hint = new MenuItem { Header = "O recorte é feito neste PC e vale para a câmera sozinha e junto da tela", IsEnabled = false };
        menu.Items.Add(hint);
        menu.IsOpen = true;
    }

    /// <summary>No Palco quem fala vai para a área grande, para todo mundo ver quem está falando.</summary>
    private void FocusStageSpeaker()
    {
        if (_pane.Focused is PlayerView) return; // quem escolheu uma tela não perde ela
        var speaker = _tiles.Values.FirstOrDefault(t => t.Speaking) ?? _tiles.Values.FirstOrDefault(t => !t.Silent && CanSpeak(t.Id));
        if (speaker is not null && !ReferenceEquals(_pane.Focused, speaker) && (_pane.Focused is not VoiceTile current || current.Silent || speaker.Speaking))
            _pane.Focused = speaker;
    }

    // ───────────────────────── Botões da barra ─────────────────────────

    // (1.7.1) Os mesmos botões ficam na "Voz conectada" embaixo dos canais, como na prévia.
    internal void DockScreen() => Screen_Click(this, new RoutedEventArgs());
    internal void DockCamera() => Camera_Click(this, new RoutedEventArgs());
    internal void DockParty() => Party_Click(this, new RoutedEventArgs());
    internal void DockRemote() => Remote_Click(this, new RoutedEventArgs());
    /// <summary>Tem alguma transmissão aberta na chamada que libera o controle remoto.</summary>
    internal bool CanRemoteControl => _pane.Views.Any(v => v.CanRemoteControl);

    private void Mic_Click(object sender, RoutedEventArgs e)
    {
        if (Room.Deafened) Room.SetDeafened(false);
        else if (IsStage && !SelfCanSpeak && Room.MicrophoneOff) return; // ouvinte do Palco não sobe sem permissão
        else Room.ToggleMute();
        QueueRefresh();
    }

    private void Hand_Click(object sender, RoutedEventArgs e)
    {
        if (Room.VoiceServer is not { } server) return;
        if (server.SetHand(!server.HandRaised) is { } problem) _shell.Toast(problem, ToastKind.Info);
        QueueRefresh();
    }

    private async void Screen_Click(object sender, RoutedEventArgs e)
    {
        var transmit = _shell.TransmitPage;
        if (transmit.IsRunning && transmit.LiveMode == StreamMode.Screen) await transmit.StopAsync(Pages.TransmitPage.StopKind.Ended);
        else if (transmit.IsRunning) await SwitchTo(StreamMode.Screen);
        else await transmit.StartWithPickerAsync(StreamMode.Screen);
        _shell.NotifyLiveStateChanged();
        QueueRefresh();
    }

    private async void Camera_Click(object sender, RoutedEventArgs e)
    {
        var transmit = _shell.TransmitPage;
        if (transmit.IsRunning && transmit.LiveMode == StreamMode.Camera) await transmit.StopAsync(Pages.TransmitPage.StopKind.Ended);
        else if (transmit.IsRunning && transmit.LiveMode == StreamMode.Screen) await transmit.ToggleCameraWithScreenAsync();
        else if (transmit.IsRunning) await SwitchTo(StreamMode.Camera);
        else await transmit.StartWithPickerAsync(StreamMode.Camera);
        _shell.NotifyLiveStateChanged();
        QueueRefresh();
    }

    private async void Party_Click(object sender, RoutedEventArgs e)
    {
        var transmit = _shell.TransmitPage;
        if (transmit.IsRunning && transmit.LiveMode == StreamMode.AudioOnly) await transmit.StopAsync(Pages.TransmitPage.StopKind.Ended);
        else if (transmit.IsRunning) await SwitchTo(StreamMode.AudioOnly);
        else await transmit.StartWithPickerAsync(StreamMode.AudioOnly);
        _shell.NotifyLiveStateChanged();
        QueueRefresh();
    }

    /// <summary>
    /// Troca o que está sendo transmitido sem derrubar quem assiste (eles esperam alguns segundos). (1.7.3) Primeiro a
    /// pessoa escolhe o que vai no lugar; cancelando, nada muda.
    /// </summary>
    private async Task SwitchTo(StreamMode mode)
    {
        var transmit = _shell.TransmitPage;
        if (transmit.Pick(mode) is not { } choice) return;
        await transmit.StopAsync(Pages.TransmitPage.StopKind.Switching, mode);
        await transmit.StartWithChoiceAsync(choice);
    }

    private void Remote_Click(object sender, RoutedEventArgs e)
    {
        var view = _pane.Focused as PlayerView is { CanRemoteControl: true } focused ? focused : _pane.Views.FirstOrDefault(v => v.CanRemoteControl);
        view?.ToggleRemoteControl();
        QueueRefresh();
    }

    private async void Leave_Click(object sender, RoutedEventArgs e)
    {
        await Room.LeaveVoiceAsync();
        _pane.Focused = null;
        QueueRefresh();
    }

    private async void EmptyJoin_Click(object sender, RoutedEventArgs e)
    {
        EmptyJoin.IsEnabled = false;
        var error = await Room.JoinVoiceAsync();
        if (error is not null) _shell.Toast(error, ToastKind.Warning);
        QueueRefresh();
    }

    // ───────────────────────── Chat ao lado da chamada ─────────────────────────

    /// <summary>Para as capturas: deixa o chat aberto ao lado da chamada.</summary>
    internal void ShowChatForCapture()
    {
        if (ChatDrawer.Visibility != Visibility.Visible) ChatToggle_Click(this, new RoutedEventArgs());
    }

    private void ChatToggle_Click(object sender, RoutedEventArgs e)
    {
        var show = ChatDrawer.Visibility != Visibility.Visible;
        ChatDrawer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ChatColumn.Width = show ? new GridLength(320) : new GridLength(0);
        ChatToggle.SetResourceReference(Control.ForegroundProperty, show ? "AccentText" : "TextMuted");
        if (show)
        {
            BindChat();
            UpdateChatHeader();
            ChatBox.Focus();
        }
    }

    private void UpdateChatHeader()
    {
        var server = Room.Active;
        ChatTitle.Text = $"# {server.CurrentText.DisplayName}";
        ChatSubtitle.Text = server.IsSpace ? server.DisplayName : "Sala da rede";
        ChatBox.Tag = $"Mensagem para #{server.CurrentText.DisplayName}";
    }

    private void BindChat()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(BindChat);
            return;
        }
        var source = Room.Messages;
        if (ReferenceEquals(source, _chatSource)) return;
        if (_chatSource is not null) _chatSource.CollectionChanged -= OnChatChanged;
        _chatSource = source;
        _chatSource.CollectionChanged += OnChatChanged;
        RebuildChat();
        if (ChatDrawer.Visibility == Visibility.Visible) UpdateChatHeader();
    }

    private void OnChatChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { } added && ChatStack.Children.Count + added.Count <= 200)
        {
            foreach (ChatRow row in added) AddChatRow(row);
            ScrollChatToEnd();
        }
        else RebuildChat();
    }

    private void RebuildChat()
    {
        ChatStack.Children.Clear();
        _chatRows.Clear();
        if (_chatSource is null) return;
        foreach (var row in _chatSource.Skip(Math.Max(0, _chatSource.Count - 100))) AddChatRow(row);
        ScrollChatToEnd();
    }

    private void ScrollChatToEnd() => Dispatcher.BeginInvoke(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);

    private void AddChatRow(ChatRow row)
    {
        if (!_chatRows.Add(row)) return;
        var line = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var avatar = new AvatarView { Width = 30, Height = 30, Colors = row.Avatar, Initial = row.Initial, Photo = row.Photo, VerticalAlignment = VerticalAlignment.Top };
        System.Windows.Documents.TextElement.SetFontSize(avatar, 12);
        line.Children.Add(avatar);
        var body = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        Grid.SetColumn(body, 1);
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        var author = new TextBlock { Text = row.AuthorText, FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 };
        var time = new TextBlock { Text = row.Time.LocalDateTime.ToString("HH:mm"), FontSize = 11, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextSubtle");
        head.Children.Add(author);
        head.Children.Add(time);
        body.Children.Add(head);
        var text = row.HasText ? row.Text : row.HasVoice ? "🎙 Mensagem de voz" : row.HasFile ? "📎 Arquivo" : row.Image is not null ? "🖼 Imagem" : "…";
        var content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 2, 0, 0) };
        content.SetResourceReference(TextBlock.ForegroundProperty, row.HasText ? "Text" : "TextMuted");
        body.Children.Add(content);
        line.Children.Add(body);
        ChatStack.Children.Add(line);
        while (ChatStack.Children.Count > 200) ChatStack.Children.RemoveAt(0);
    }

    private void ChatBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        SendChat();
    }

    private void ChatSend_Click(object sender, RoutedEventArgs e) => SendChat();

    private void SendChat()
    {
        var text = ChatBox.Text.Trim();
        if (text.Length == 0) return;
        if (!Room.Send(text))
        {
            _shell.Toast("Não deu para mandar agora: confira se a sala da rede está ligada.", ToastKind.Warning);
            return;
        }
        ChatBox.Clear();
        ScrollChatToEnd();
    }

    // ───────────────────────── Quadrinho de voz ─────────────────────────

    /// <summary>O quadro de alguém na voz: a foto grande, o nome, o microfone cortado e a borda verde quando fala.</summary>
    private sealed class VoiceTile : Border, IDisposable
    {
        private readonly VoiceMemberRow _member;
        private readonly CallView _owner;
        private readonly AvatarView _avatar = new() { Width = 84, Height = 84, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _name = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 };
        private readonly TextBlock _muteIcon = new() { FontFamily = Application.Current.TryFindResource("FontIcons") as FontFamily ?? new FontFamily("Segoe MDL2 Assets"), Text = "", FontSize = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        private readonly Border _badge = new() { CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10), Background = new SolidColorBrush(Color.FromArgb(0xA0, 0, 0, 0)) };
        private readonly TextBlock _stage = new() { FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10), Visibility = Visibility.Collapsed };
        private readonly Button _give = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed, Padding = new Thickness(16, 0, 16, 0), MinHeight = 32 };
        private readonly Button _watch = new() { Content = "Assistir", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed, Padding = new Thickness(16, 0, 16, 0), MinHeight = 32 };
        private bool _stageMode;

        public VoiceTile(VoiceMemberRow member, CallView owner)
        {
            _member = member;
            _owner = owner;
            System.Windows.Documents.TextElement.SetFontSize(_avatar, 30);
            SetResourceReference(BackgroundProperty, "Surface");
            CornerRadius = new CornerRadius(12);
            BorderThickness = new Thickness(2);
            Cursor = Cursors.Hand;
            ClipToBounds = true;
            // (1.7.6) Os quadros são 16:9 do tamanho que cabe: em quadros pequenos a foto encolhe para o botão Assistir e o nome caberem.
            SizeChanged += (_, _) => UpdateAvatarSize();
            var grid = new Grid();
            grid.Children.Add(_avatar);
            var stack = new StackPanel { Orientation = Orientation.Horizontal };
            stack.Children.Add(_name);
            stack.Children.Add(_muteIcon);
            _badge.Child = stack;
            grid.Children.Add(_badge);
            grid.Children.Add(_stage);
            _watch.SetResourceReference(StyleProperty, "PrimaryButton");
            _watch.Click += (_, e) =>
            {
                e.Handled = true;
                // (1.7.2) No seu quadro: ver a sua própria transmissão, como quem assiste vê.
                if (_member.IsMe) owner._shell.WatchPage.WatchSelf();
                else if (Room.FindPerson(_member.Id) is { IsLive: true } person) owner._shell.WatchPerson(person);
            };
            grid.Children.Add(_watch);
            _give.SetResourceReference(StyleProperty, "PrimaryButton");
            _give.Click += (_, e) =>
            {
                e.Handled = true;
                if (Room.VoiceServer is not { } server) return;
                if (server.GrantFloor(_member.Id, !server.HasStageFloor(_member.Id)) is { } problem) owner._shell.Toast(problem, ToastKind.Info);
            };
            grid.Children.Add(_give);
            Child = grid;
            MouseLeftButtonUp += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null) return;
                owner.ToggleFocus(this);
            };
            MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                VoiceMemberMenu.Open(this, _member, owner._shell);
            };
            _member.PropertyChanged += OnMemberChanged;
        }

        public VoiceMemberRow Member => _member;

        public bool Speaking => _member.Speaking;

        public Guid Id => _member.Id;

        /// <summary>No Palco: está de microfone cortado (ouvindo).</summary>
        public bool Silent => _member.Muted || _member.Deafened;

        /// <summary>A pessoa fala no Palco pelo cargo (dono ou quem pode expulsar), sem depender de a palavra ter sido dada.</summary>
        private static bool CanSpeakByRole(Guid member, RoomServer server) => !server.HasStageFloor(member) && server.CanBeHeard(member);

        private void OnMemberChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(() => Refresh(_stageMode));

        public void Refresh(bool stage)
        {
            _stageMode = stage;
            _avatar.Colors = _member.Avatar;
            _avatar.Initial = _member.Initial;
            _avatar.Photo = _member.Photo;
            _name.Text = _member.DisplayName;
            _muteIcon.Visibility = _member.Muted || _member.Deafened ? Visibility.Visible : Visibility.Collapsed;
            _muteIcon.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            _name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            if (_member.Speaking) SetResourceReference(BorderBrushProperty, "Success");
            else SetResourceReference(BorderBrushProperty, "Border");
            ToolTip = _member.Hint;
            var onStage = stage && !Silent && CanSpeak(_member.Id);
            _stage.Visibility = stage ? Visibility.Visible : Visibility.Collapsed;
            var server = Room.VoiceServer;
            var hand = stage && !onStage && server?.HasHandUp(_member.Id) == true;
            _stage.Text = onStage ? "NO PALCO" : hand ? "✋ QUER FALAR" : "OUVINDO";
            _stage.SetResourceReference(TextBlock.ForegroundProperty, onStage ? "AccentText" : "TextSubtle");
            Opacity = stage && !onStage && !hand ? 0.7 : 1;
            // Quem modera aceita o pedido (ou tira do palco quem recebeu a palavra) direto no quadro.
            var moderate = stage && !_member.IsMe && server is { CanGiveStageFloor: true } && !CanSpeakByRole(_member.Id, server);
            var granted = moderate && server!.HasStageFloor(_member.Id);
            _give.Visibility = moderate && (hand || granted) ? Visibility.Visible : Visibility.Collapsed;
            _give.Content = granted ? "Tirar do palco" : "Dar a palavra";
            RefreshWatch();
        }

        /// <summary>O botão Assistir (ou Ouvir, ou Ver a minha tela): aparece quando a pessoa está ao vivo.</summary>
        public void RefreshWatch()
        {
            // A pessoa da voz pode estar noutro servidor que não o aberto agora: procura em todos (a linha ao vivo vale).
            var person = Room.FindPerson(_member.Id);
            var selfLive = _member.IsMe && _owner._shell.TransmitPage is { IsRunning: true } transmit && transmit.LiveMode != StreamMode.AudioOnly;
            var visible = ((!_member.IsMe && person is { IsLive: true }) || selfLive) && _give.Visibility != Visibility.Visible;
            var shown = visible ? Visibility.Visible : Visibility.Collapsed;
            if (_watch.Visibility != shown) _watch.Visibility = shown;
            var text = selfLive ? "Ver a minha tela" : person?.ActionText ?? "Assistir";
            if (!Equals(_watch.Content, text)) _watch.Content = text;
        }

        private bool _focusedTile;

        public void SetFocused(bool focused)
        {
            _focusedTile = focused;
            UpdateAvatarSize();
        }

        private void UpdateAvatarSize()
        {
            var wanted = _focusedTile ? 140.0 : 84.0;
            // Deixa o espaço do botão Assistir (embaixo) e do nome: a foto nunca passa de 40% da altura do quadro.
            var size = ActualHeight > 0 ? Math.Clamp(ActualHeight * 0.4, 32, wanted) : wanted;
            _avatar.Width = _avatar.Height = size;
            System.Windows.Documents.TextElement.SetFontSize(_avatar, size * 0.35);
            var compact = ActualHeight > 0 && ActualHeight < 130;
            _watch.MinHeight = _give.MinHeight = compact ? 24 : 32;
            _watch.Margin = _give.Margin = new Thickness(0, 0, 0, compact ? 5 : 12);
            _watch.Padding = _give.Padding = new Thickness(compact ? 10 : 16, 0, compact ? 10 : 16, 0);
        }

        public void Dispose() => _member.PropertyChanged -= OnMemberChanged;

        private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
        {
            for (; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
                if (node is T match) return match;
            return null;
        }
    }
}
