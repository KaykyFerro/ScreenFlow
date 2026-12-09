using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.8.0) A janela da chamada: aparece no canto da tela quando alguém liga (Atender, Recusar, Silenciar o toque), enquanto
/// você liga (Cancelar) e durante a chamada (estado, duração, quem está na chamada e quem fala, mudo, convidar e remover na
/// sala privada, desligar). Não rouba o foco: quem está num jogo em tela cheia continua com o teclado nele; os botões
/// funcionam com o mouse. Quando a chamada acaba mostra o resultado por alguns segundos e some.
/// </summary>
public sealed class CallWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    private static readonly TimeSpan EndedStays = TimeSpan.FromSeconds(5);
    private readonly MainWindow _shell;
    private readonly AvatarView _avatar = new() { Width = 52, Height = 52, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _title = new() { FontSize = 15, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _state = new() { FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _lock = new() { FontSize = 11, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _people = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly WrapPanel _buttons = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly Dictionary<Guid, Border> _speakingMarks = [];
    private readonly DispatcherTimer _hide = new() { Interval = EndedStays };
    private string _peopleSignature = string.Empty;
    private string _buttonsSignature = string.Empty;
    private Guid _shownCall;

    public CallWindow(MainWindow shell)
    {
        _shell = shell;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 360;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        SetResourceReference(FontFamilyProperty, "FontUi");
        SetResourceReference(ForegroundProperty, "Text");

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var text = new StackPanel { Margin = new Thickness(14, 2, 0, 0) };
        text.Children.Add(_title);
        text.Children.Add(_state);
        Grid.SetColumn(text, 1);
        header.Children.Add(_avatar);
        header.Children.Add(text);
        System.Windows.Documents.TextElement.SetFontSize(_avatar, 21);
        _state.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        _lock.SetResourceReference(TextBlock.ForegroundProperty, "TextSubtle");
        _lock.Text = "🔒 Sinais e áudio cifrados. Só quem foi convidado ouve.";

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(_people);
        stack.Children.Add(_buttons);
        stack.Children.Add(_lock);
        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18),
            Margin = new Thickness(10),
            Child = stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 5, Direction = 270, Opacity = 0.45, Color = Colors.Black },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        Content = card;

        SourceInitialized += (_, _) =>
        {
            // Sem ativar: a janela aparece por cima, mas o foco (e o jogo em tela cheia) fica onde estava.
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLongW(hwnd, GwlExStyle, GetWindowLongW(hwnd, GwlExStyle) | WsExToolWindow | WsExNoActivate);
        };
        SizeChanged += (_, _) => Place();
        _hide.Tick += (_, _) =>
        {
            _hide.Stop();
            if (AppServices.Call.InCall) return;
            _shownCall = Guid.Empty;
            Hide();
        };
    }

    private static CallService Calls => AppServices.Call;

    /// <summary>Atualiza o que aparece (e mostra ou esconde a janela). Chamado a cada mudança da chamada.</summary>
    public void Refresh()
    {
        if (Calls.Current is { Machine.IsLive: true } session)
        {
            _hide.Stop();
            _shownCall = session.Id;
            ShowSession(session);
            if (!IsVisible) Show();
            Place();
            return;
        }
        if (_shownCall != Guid.Empty)
        {
            // A chamada acabou: mostra o resultado por alguns segundos (se o registro ainda não chegou, espera por ele).
            if (Calls.LastEnded is not { } ended || ended.CallId != _shownCall) return;
            ShowEnded(ended);
            if (!IsVisible) Show();
            Place();
            _hide.Stop();
            _hide.Start();
            return;
        }
        if (IsVisible) Hide();
    }

    private void ShowSession(CallSession session)
    {
        var incoming = session.Machine.Direction == CallDirection.Incoming;
        _title.Text = session.Kind == CallKind.Room ? (string.IsNullOrEmpty(session.Title) ? "Sala privada de voz" : $"Sala privada: {session.Title}") : session.PeerName;
        _state.Text = Calls.StateText(session);
        var contact = AppServices.Direct.Find(session.Peer);
        _avatar.Colors = AvatarColors.For(session.Peer);
        _avatar.Initial = AvatarColors.Initial(session.Kind == CallKind.Room ? session.Title ?? "S" : session.PeerName);
        _avatar.Photo = contact?.Photo;
        _lock.Visibility = Visibility.Visible;
        UpdatePeople(session);
        UpdateButtons(session, incoming);
    }

    private void ShowEnded(CallRecord record)
    {
        _state.Text = record.Summary;
        _people.Children.Clear();
        _peopleSignature = string.Empty;
        _buttons.Children.Clear();
        _buttonsSignature = string.Empty;
        _lock.Visibility = Visibility.Collapsed;
    }

    private void UpdatePeople(CallSession session)
    {
        var people = session.State is CallState.Ringing or CallState.Calling && session.Kind == CallKind.Direct ? [] : Calls.People();
        var signature = string.Join('|', people.Select(p => $"{p.Id:N}:{p.State}:{p.Muted}:{p.CanRemove}"));
        if (signature != _peopleSignature)
        {
            _peopleSignature = signature;
            _people.Children.Clear();
            _speakingMarks.Clear();
            foreach (var person in people) _people.Children.Add(PersonRow(person));
        }
        foreach (var person in people)
            if (_speakingMarks.TryGetValue(person.Id, out var mark)) mark.Opacity = person.Speaking ? 1 : 0;
    }

    private UIElement PersonRow(CallPersonInfo person)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        var avatar = new AvatarView { Width = 28, Height = 28, Colors = AvatarColors.For(person.Id), Initial = AvatarColors.Initial(person.Name), Photo = AppServices.Room.PhotoFor(AppServices.Room.AvatarOf(person.Id)) };
        System.Windows.Documents.TextElement.SetFontSize(avatar, 12);
        // O anel verde em volta de quem está falando (o nível vem no próprio pacote de voz).
        var ring = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(2), Padding = new Thickness(1), Child = avatar, Opacity = 0 };
        ring.SetResourceReference(Border.BorderBrushProperty, "Success");
        _speakingMarks[person.Id] = ring;
        DockPanel.SetDock(ring, Dock.Left);
        row.Children.Add(ring);
        if (person.CanRemove)
        {
            var remove = new Button { Content = "Remover", Padding = new Thickness(8, 0, 8, 0), Height = 26, MinHeight = 26, FontSize = 11.5, ToolTip = $"Tirar {person.Name} da sala (o segredo da sala muda)" };
            remove.Click += (_, _) => Calls.RemoveParticipant(person.Id);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
        }
        var text = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = person.Muted ? $"{person.Name} 🔇" : person.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var state = new TextBlock { Text = person.State, FontSize = 11 };
        state.SetResourceReference(TextBlock.ForegroundProperty, "TextSubtle");
        text.Children.Add(state);
        row.Children.Add(text);
        return row;
    }

    private void UpdateButtons(CallSession session, bool incoming)
    {
        var mode = incoming && session.State == CallState.Ringing ? "in" : session.State is CallState.Calling or CallState.Ringing ? "out" : "live";
        var signature = $"{mode}:{session.Kind}:{session.IsHost}:{Calls.RingtoneSilenced}:{AppServices.Room.MicrophoneOff}";
        if (signature == _buttonsSignature) return;
        _buttonsSignature = signature;
        _buttons.Children.Clear();
        switch (mode)
        {
            case "in":
                _buttons.Children.Add(MakeButton("Atender", "PrimaryButton", () => Calls.Accept()));
                _buttons.Children.Add(MakeButton("Recusar", "DangerButton", () => Calls.Decline()));
                if (!Calls.RingtoneSilenced) _buttons.Children.Add(MakeButton("Silenciar toque", null, () => Calls.SilenceRingtone()));
                break;
            case "out":
                _buttons.Children.Add(MakeButton("Cancelar", "DangerButton", () => Calls.Hangup()));
                break;
            default:
                _buttons.Children.Add(MakeButton(AppServices.Room.MicrophoneOff ? "Ligar microfone" : "Silenciar microfone", null, () => Calls.ToggleMute()));
                if (session is { Kind: CallKind.Room, IsHost: true }) _buttons.Children.Add(MakeButton("Convidar", null, null, ShowInviteMenu));
                _buttons.Children.Add(MakeButton("Abrir chamada", null, () => _shell.ShowCallPage()));
                _buttons.Children.Add(MakeButton(session is { Kind: CallKind.Room, IsHost: true } ? "Encerrar para todos" : session.Kind == CallKind.Room ? "Sair da sala" : "Desligar", "DangerButton", () => Calls.Hangup()));
                break;
        }
    }

    private Button MakeButton(string text, string? style, Action? click, Action<Button>? withButton = null)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8), MinWidth = 90, Padding = new Thickness(12, 0, 12, 0), Focusable = false };
        if (style is not null) button.Style = (Style)Application.Current.FindResource(style);
        button.Click += (_, _) =>
        {
            click?.Invoke();
            withButton?.Invoke(button);
        };
        return button;
    }

    /// <summary>O menu "Convidar": os amigos online que ainda não estão na sala.</summary>
    private void ShowInviteMenu(Button anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var friends = Calls.InvitableFriends();
        if (friends.Count == 0)
            menu.Items.Add(new MenuItem { Header = "Nenhum amigo online para convidar agora", IsEnabled = false });
        foreach (var (id, name) in friends)
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                if (Calls.Invite(id, name) is { } problem) _shell.Toast(problem, ToastKind.Warning);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>No canto de cima, à direita, da área de trabalho do monitor principal.</summary>
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 8;
        Top = area.Top + 8;
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
}
