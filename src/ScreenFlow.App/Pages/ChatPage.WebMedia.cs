using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Chat;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.7.2) O painel de emojis, GIFs e figurinhas da web, em cima da caixa de escrever: os emojis do padrão Unicode
/// (guardados no app) e os GIFs e figurinhas do KLIPY (com a chave grátis da pessoa). O GIF escolhido é baixado e anexado
/// como um arquivo comum, então quem recebe vê mesmo sem internet. As figurinhas próprias (pacotes, criar e importar)
/// continuam no painel de figurinhas, aberto pelo link do rodapé.
/// </summary>
public partial class ChatPage
{
    private enum WebTab { Emojis, Gifs, Stickers }

    private const int MaxEmojiResults = 240;

    private static IReadOnlyList<EmojiEntry>? _emojis;

    private Popup? _webPopup;
    private WebTab _webTab = WebTab.Emojis;
    private string _emojiGroup = string.Empty;
    private TextBox? _webSearch;
    private ScrollViewer? _webScroll;
    private WrapPanel? _webGrid;
    private StackPanel? _webGroups;
    private TextBlock? _webStatus;
    private TextBlock? _webCredit;
    private Button? _webOwnStickers;
    private Button? _webChangeKey;
    private readonly Dictionary<WebTab, RadioButton> _webTabs = [];
    private CancellationTokenSource? _webSearchCancel;
    private readonly DispatcherTimer _webDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private int _webPage;
    private bool _webHasNext;
    private bool _webLoading;
    private bool _webBusy;

    private static IReadOnlyList<EmojiEntry> Emojis
    {
        get
        {
            if (_emojis is not null) return _emojis;
            try
            {
                var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/emoji.txt"));
                using var reader = new StreamReader(resource!.Stream);
                _emojis = EmojiCatalog.Parse(reader.ReadToEnd());
            }
            catch (Exception exception)
            {
                Log.Warn($"A lista de emojis não abriu: {exception.Message}");
                _emojis = [];
            }
            return _emojis;
        }
    }

    /// <summary>O botão de GIF: abre o painel nos GIFs.</summary>
    private void Gif_Click(object sender, RoutedEventArgs e) => OpenWebPicker(WebTab.Gifs, GifButton);

    /// <summary>O botão de emoji (a carinha): abre o painel nos emojis.</summary>
    private void StickerButton_Click(object sender, RoutedEventArgs e) => OpenWebPicker(WebTab.Emojis, StickerButton);

    private void OpenWebPicker(WebTab tab, UIElement button)
    {
        if (ComposerBox.Visibility != Visibility.Visible || !IsVisible) return;
        if (_webPopup is { IsOpen: true } && _webTab == tab)
        {
            _webPopup.IsOpen = false;
            return;
        }
        _webPopup ??= BuildWebPicker();
        _webPopup.PlacementTarget = ComposerRow;
        _webPopup.Placement = PlacementMode.Top;
        _webPopup.HorizontalOffset = Math.Max(0, ComposerRow.ActualWidth - 440 + 14);
        _webPopup.VerticalOffset = 12;
        _webPopup.IsOpen = true;
        _webTabs[tab].IsChecked = true;
        ShowWebTab(tab);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _webSearch?.Focus());
    }

    private Popup BuildWebPicker()
    {
        var root = new DockPanel();
        // As abas.
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var (tab, label) in new[] { (WebTab.Emojis, "Emojis"), (WebTab.Gifs, "GIFs"), (WebTab.Stickers, "Figurinhas") })
        {
            var button = new RadioButton { Content = label, GroupName = "webMedia", Margin = new Thickness(0, 0, 6, 0) };
            button.SetResourceReference(StyleProperty, "Chip");
            button.Checked += (_, _) => ShowWebTab(tab);
            _webTabs[tab] = button;
            tabs.Children.Add(button);
        }
        DockPanel.SetDock(tabs, Dock.Top);
        root.Children.Add(tabs);

        _webSearch = new TextBox { Height = 36, MinHeight = 36, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        _webSearch.TextChanged += (_, _) =>
        {
            _webDebounce.Stop();
            _webDebounce.Start();
        };
        _webSearch.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _webPopup is not null) _webPopup.IsOpen = false;
        };
        _webDebounce.Tick += (_, _) =>
        {
            _webDebounce.Stop();
            RefreshWebContent();
        };
        DockPanel.SetDock(_webSearch, Dock.Top);
        root.Children.Add(_webSearch);

        // Os grupos dos emojis (uma carinha por grupo).
        _webGroups = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(_webGroups, Dock.Top);
        root.Children.Add(_webGroups);

        // Rodapé: crédito do KLIPY, figurinhas próprias e a chave.
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        _webCredit = new TextBlock { Text = "Powered by KLIPY", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _webCredit.SetResourceReference(TextBlock.ForegroundProperty, "TextSubtle");
        footer.Children.Add(_webCredit);
        _webChangeKey = new Button { Content = "Usar a chave do ScreenFlow", FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0) };
        _webChangeKey.SetResourceReference(StyleProperty, "LinkButton");
        _webChangeKey.Click += (_, _) =>
        {
            KlipyService.ForgetKey();
            ShowWebTab(_webTab);
        };
        DockPanel.SetDock(_webChangeKey, Dock.Right);
        footer.Children.Add(_webChangeKey);
        _webOwnStickers = new Button { Content = "Minhas figurinhas", FontSize = 11.5 };
        _webOwnStickers.SetResourceReference(StyleProperty, "LinkButton");
        _webOwnStickers.Click += (_, _) =>
        {
            if (_webPopup is not null) _webPopup.IsOpen = false;
            OpenStickerPanel();
        };
        DockPanel.SetDock(_webOwnStickers, Dock.Right);
        footer.Children.Add(_webOwnStickers);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        _webStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 2, 4, 6), FontSize = 12.5, Visibility = Visibility.Collapsed };
        _webStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        DockPanel.SetDock(_webStatus, Dock.Top);
        root.Children.Add(_webStatus);

        _webGrid = new WrapPanel();
        _webScroll = new ScrollViewer { Content = _webGrid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _webScroll.ScrollChanged += (_, e) =>
        {
            // Perto do fim: a próxima página do KLIPY.
            if (_webTab != WebTab.Emojis && _webHasNext && !_webLoading && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 160)
                _ = LoadKlipyAsync(append: true);
        };
        root.Children.Add(_webScroll);

        var card = new Border
        {
            Width = 440,
            Height = 470,
            Margin = new Thickness(14, 4, 14, 20),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Child = root,
            Effect = new DropShadowEffect { BlurRadius = 32, ShadowDepth = 8, Direction = 270, Opacity = 0.45, Color = Colors.Black },
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceRaised");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        // O popup herda a fonte do botão (de ícones): o texto precisa da fonte normal.
        card.SetResourceReference(TextElement.FontFamilyProperty, "FontUi");
        card.SetResourceReference(TextElement.ForegroundProperty, "Text");
        return new Popup { StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade, Child = card };
    }

    private void ShowWebTab(WebTab tab)
    {
        if (_webSearch is null) return;
        var changed = tab != _webTab;
        _webTab = tab;
        var klipy = tab != WebTab.Emojis;
        // As regras do KLIPY pedem "Search KLIPY" na caixa de busca.
        _webSearch.Tag = klipy ? KlipyApi.SearchPlaceholder : "Buscar emoji (em inglês: smile, heart, cat…)";
        if (changed) _webSearch.Text = string.Empty;
        _webCredit!.Visibility = klipy ? Visibility.Visible : Visibility.Collapsed;
        _webChangeKey!.Visibility = klipy && KlipyService.HasOwnKey ? Visibility.Visible : Visibility.Collapsed;
        _webOwnStickers!.Visibility = tab == WebTab.Stickers || tab == WebTab.Emojis ? Visibility.Visible : Visibility.Collapsed;
        _webSearch.Visibility = klipy && !KlipyService.HasKey ? Visibility.Collapsed : Visibility.Visible;
        RefreshWebContent();
    }

    private void RefreshWebContent()
    {
        if (_webTab == WebTab.Emojis) ShowEmojis();
        else if (!KlipyService.HasKey) ShowKeyForm();
        else _ = LoadKlipyAsync(append: false);
    }

    private void SetWebStatus(string? text)
    {
        _webStatus!.Text = text ?? string.Empty;
        _webStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ───────────────────────── Emojis ─────────────────────────

    private void ShowEmojis()
    {
        _webSearchCancel?.Cancel();
        var all = Emojis;
        var groups = all.Select(e => e.Group).Distinct().ToList();
        if (_emojiGroup.Length == 0 && groups.Count > 0) _emojiGroup = groups[0];
        _webGroups!.Children.Clear();
        _webGroups.Visibility = Visibility.Visible;
        foreach (var group in groups)
        {
            var first = all.First(e => e.Group == group).Emoji;
            var name = group;
            var button = new Button { Content = first, ToolTip = group, Width = 38, Height = 32, Padding = new Thickness(0), FontSize = 17, FontFamily = new FontFamily("Segoe UI Emoji") };
            button.SetResourceReference(StyleProperty, "GhostButton");
            if (group == _emojiGroup) button.SetResourceReference(BackgroundProperty, "AccentSoft");
            button.Click += (_, _) =>
            {
                _emojiGroup = name;
                _webSearch!.Text = string.Empty;
                ShowEmojis();
            };
            _webGroups.Children.Add(button);
        }
        var query = _webSearch!.Text.Trim();
        var list = query.Length > 0 ? EmojiCatalog.Search(all, query).Take(MaxEmojiResults).ToList() : all.Where(e => e.Group == _emojiGroup).ToList();
        SetWebStatus(query.Length > 0 && list.Count == 0 ? "Nenhum emoji com esse nome (a busca é pelos nomes em inglês)." : null);
        _webGrid!.Children.Clear();
        foreach (var entry in list)
        {
            var emoji = entry.Emoji;
            var cell = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, ToolTip = entry.Name, Background = Brushes.Transparent };
            cell.Child = new TextBlock { Text = emoji, FontFamily = new FontFamily("Segoe UI Emoji"), FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            cell.MouseEnter += (_, _) => cell.SetResourceReference(Border.BackgroundProperty, "SurfaceHover");
            cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
            cell.MouseLeftButtonUp += (_, _) => InsertInComposer(emoji);
            _webGrid.Children.Add(cell);
        }
        _webScroll!.ScrollToTop();
    }

    /// <summary>Põe o emoji onde está o cursor (a janela fica aberta para escolher mais de um, como no Discord com Shift).</summary>
    private void InsertInComposer(string text)
    {
        var caret = Composer.CaretIndex;
        if (Composer.Text.Length + text.Length > Composer.MaxLength) return;
        Composer.Text = Composer.Text.Insert(caret, text);
        Composer.CaretIndex = caret + text.Length;
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _webPopup is not null) _webPopup.IsOpen = false;
        Composer.Focus();
    }

    // ───────────────────────── KLIPY ─────────────────────────

    private void ShowKeyForm()
    {
        _webSearchCancel?.Cancel();
        _webGroups!.Visibility = Visibility.Collapsed;
        SetWebStatus(null);
        _webGrid!.Children.Clear();
        var form = new StackPanel { Width = 400, Margin = new Thickness(4, 6, 4, 0) };
        var title = new TextBlock { Text = "GIFs e figurinhas da web", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        form.Children.Add(title);
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Text = "Os GIFs e figurinhas vêm do KLIPY, uma biblioteca pública e grátis. Ela pede uma chave, que é de graça: crie uma conta de desenvolvedor no KLIPY, crie um app e copie a chave (API key). Cole aqui uma vez só; ela fica só neste PC. Quem recebe o GIF não precisa de chave.",
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        form.Children.Add(text);
        var open = new Button { Content = "Pegar a chave grátis no KLIPY", Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        open.SetResourceReference(StyleProperty, "LinkButton");
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(KlipyApi.KeyPage) { UseShellExecute = true }); }
            catch (Exception exception) { Log.Warn($"Não deu para abrir o site do KLIPY: {exception.Message}"); }
        };
        form.Children.Add(open);
        var box = new TextBox { Tag = "Cole a chave do KLIPY aqui", Height = 38, MinHeight = 38, Padding = new Thickness(12, 0, 12, 0), VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        form.Children.Add(box);
        var problem = new TextBlock { FontSize = 12, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        problem.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        form.Children.Add(problem);
        var save = new Button { Content = "Salvar a chave", Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 0, 18, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        void Save()
        {
            if (!KlipyService.SaveKey(box.Text))
            {
                problem.Text = "Isso não parece uma chave do KLIPY (só letras, números, - e _, sem espaços).";
                problem.Visibility = Visibility.Visible;
                return;
            }
            ShowWebTab(_webTab);
        }
        save.Click += (_, _) => Save();
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Save();
        };
        form.Children.Add(save);
        _webGrid.Children.Add(form);
    }

    private async Task LoadKlipyAsync(bool append)
    {
        if (_webGrid is null || _webSearch is null) return;
        var kind = _webTab == WebTab.Stickers ? KlipyKind.Stickers : KlipyKind.Gifs;
        if (!append)
        {
            _webSearchCancel?.Cancel();
            _webPage = 0;
            _webHasNext = false;
            _webGrid.Children.Clear();
            _webScroll!.ScrollToTop();
        }
        _webGroups!.Visibility = Visibility.Collapsed;
        _webSearchCancel ??= new CancellationTokenSource();
        if (_webSearchCancel.IsCancellationRequested) _webSearchCancel = new CancellationTokenSource();
        var token = _webSearchCancel.Token;
        var query = _webSearch.Text.Trim();
        _webLoading = true;
        if (!append) SetWebStatus(query.Length > 0 ? "Buscando…" : "Carregando os mais usados…");
        try
        {
            var page = await KlipyService.SearchAsync(kind, query, _webPage + 1, token);
            if (token.IsCancellationRequested) return;
            _webPage++;
            _webHasNext = page.HasNext && page.Items.Count > 0;
            SetWebStatus(page.Items.Count == 0 && _webGrid.Children.Count == 0 ? (query.Length > 0 ? "Nada encontrado. Tente outra palavra." : "Nada por aqui agora.") : null);
            foreach (var item in page.Items) _webGrid.Children.Add(KlipyCell(item, kind, token));
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException problem)
        {
            if (!token.IsCancellationRequested) SetWebStatus(problem.Message);
        }
        finally { _webLoading = false; }
    }

    private FrameworkElement KlipyCell(KlipyItem item, KlipyKind kind, CancellationToken token)
    {
        var sticker = kind == KlipyKind.Stickers;
        var width = sticker ? 96 : 134;
        var height = sticker ? 96 : 100;
        var image = new Image { Stretch = sticker ? Stretch.Uniform : Stretch.UniformToFill };
        var cell = new Border
        {
            Width = width,
            Height = height,
            Margin = new Thickness(0, 0, 4, 4),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            ToolTip = item.Title.Length > 0 ? item.Title : null,
            Child = image,
        };
        cell.SetResourceReference(Border.BackgroundProperty, sticker ? "SurfaceRaised" : "Surface");
        cell.MouseLeftButtonUp += async (_, _) => await PickKlipyAsync(item);
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try { image.Source = await KlipyService.ThumbnailAsync(item.Preview, token); }
            catch (OperationCanceledException) { }
        });
        return cell;
    }

    /// <summary>Baixa o GIF (ou a figurinha) e anexa na mensagem: é só apertar Enter para mandar (com texto junto, se quiser).</summary>
    private async Task PickKlipyAsync(KlipyItem item)
    {
        if (_webBusy) return;
        _webBusy = true;
        SetWebStatus("Baixando…");
        try
        {
            var path = await KlipyService.DownloadForChatAsync(item, CancellationToken.None);
            if (_webPopup is not null) _webPopup.IsOpen = false;
            SetWebStatus(null);
            AttachFiles([path]);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Net.Http.HttpRequestException or IOException or TaskCanceledException)
        {
            Log.Warn($"KLIPY: não deu para baixar o arquivo ({exception.GetType().Name}).");
            SetWebStatus("Não deu para baixar esse. Tente outro.");
        }
        finally { _webBusy = false; }
    }

    /// <summary>
    /// Para as capturas de tela: abre o painel nos emojis (<paramref name="emojis"/>) ou na tela da chave do KLIPY (sem ir
    /// à internet), ou fecha (null). Devolve o cartão do painel.
    /// </summary>
    internal FrameworkElement? ShowWebPickerDemo(bool? emojis)
    {
        if (emojis is null)
        {
            if (_webPopup is not null) _webPopup.IsOpen = false;
            return null;
        }
        OpenWebPicker(emojis.Value ? WebTab.Emojis : WebTab.Gifs, emojis.Value ? StickerButton : GifButton);
        if (!emojis.Value)
        {
            _webSearch!.Visibility = Visibility.Collapsed;
            _webChangeKey!.Visibility = Visibility.Collapsed;
            ShowKeyForm();
        }
        return _webPopup?.Child as FrameworkElement;
    }
}
