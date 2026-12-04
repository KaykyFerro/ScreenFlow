using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.5.0) As figurinhas no chat: o painel ao lado da caixa de escrever (as recentes, as favoritas, os pacotes, procurar,
/// criar e importar), a figurinha preparada antes de mandar (Enter manda, Esc tira) e o que dá para fazer com as
/// figurinhas das mensagens (tocar o som, favoritar, guardar num pacote).
/// </summary>
public partial class ChatPage
{
    /// <summary>O painel com a margem da sombra (o Border dentro do Popup: 456 de largura, mais 14 de cada lado).</summary>
    private const double StickerPanelWidth = 484;
    /// <summary>A caixa da imagem na grade (98 menos a margem de 8 dos dois lados).</summary>
    private const double StickerCellBox = 82;
    private const int StickerCoverSide = 96;
    /// <summary>Quanto o mouse fica numa figurinha até a prévia de baixo mudar (passar por cima indo até o botão do som não troca).</summary>
    private static readonly TimeSpan StickerHoverDelay = TimeSpan.FromMilliseconds(140);
    private static readonly CultureInfo StickerCulture = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly HashSet<string> ReservedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private readonly System.Collections.ObjectModel.ObservableCollection<StickerTab> _stickerTabs = [];
    private List<StickerCell> _stickerCells = [];
    /// <summary>A aba aberta: "recentes", "favoritas" ou o id do pacote (null: ainda não escolheu).</summary>
    private string? _stickerTabKey;
    /// <summary>A figurinha escolhida no painel, esperando o Enter.</summary>
    private StickerInfo? _stickerDraft;
    /// <summary>A prévia de baixo do painel (a última figurinha com o mouse em cima).</summary>
    private StickerItem? _stickerPreview;
    private StickerCell? _stickerHoverCell;
    private DispatcherTimer? _stickerHoverTimer;
    private long _stickerPopupClosedAt;
    private bool _stickerClosedOnButton;
    private int _stickerRefreshQueued;

    private static StickerService Stickers => AppServices.Stickers;

    private void InitializeStickers()
    {
        StickerTabList.ItemsSource = _stickerTabs;
        Stickers.Problem += message => _shell.Toast(message, ToastKind.Warning);
        Stickers.Library.Changed += OnStickerLibraryChanged;
    }

    /// <summary>Dá para mandar agora: a caixa de escrever está ligada e (no privado) tem uma conversa aberta.</summary>
    private bool CanSendSticker => Composer.IsEnabled && (!DirectMode || AppServices.Direct.Current is not null);

    /// <summary>A biblioteca mudou (de qualquer thread): o painel aberto e a figurinha preparada acompanham.</summary>
    private void OnStickerLibraryChanged()
    {
        if (Interlocked.Exchange(ref _stickerRefreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Volatile.Write(ref _stickerRefreshQueued, 0);
            if (_stickerDraft is { } draft && !Stickers.Library.Has(draft.Id)) SetStickerDraft(null);
            if (StickerPopup.IsOpen) RefreshStickerPanel(keepScroll: true);
        });
    }

    // ───────────────────────── Abrir e fechar o painel ─────────────────────────

    private void StickerButton_Click(object sender, RoutedEventArgs e)
    {
        // O clique no próprio botão com o painel aberto fecha o painel (e não abre de novo em seguida).
        if (_stickerClosedOnButton && Environment.TickCount64 - _stickerPopupClosedAt < 1000)
        {
            _stickerClosedOnButton = false;
            return;
        }
        OpenStickerPanel();
    }

    /// <summary>(1.7.1) "Pacotes de figurinhas" no Início: o mesmo painel (criar, importar e organizar), ao lado da coluna.</summary>
    internal void OpenStickerPacks(UIElement anchor)
    {
        StickerPopup.PlacementTarget = anchor;
        StickerPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        StickerPopup.HorizontalOffset = 8;
        StickerPopup.VerticalOffset = -40;
        _stickerClosedOnButton = false;
        RefreshStickerPanel(keepScroll: false);
        StickerPopup.IsOpen = true;
    }

    private void OpenStickerPanel()
    {
        if (!StickerButton.IsEnabled || ComposerBox.Visibility != Visibility.Visible || !IsVisible) return;
        // Em cima da caixa de escrever, com a borda direita junto da dela.
        StickerPopup.PlacementTarget = ComposerRow;
        StickerPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        StickerPopup.HorizontalOffset = ComposerRow.ActualWidth - StickerPanelWidth + 14;
        StickerPopup.VerticalOffset = 12;
        _stickerClosedOnButton = false;
        RefreshStickerPanel(keepScroll: false);
        StickerPopup.IsOpen = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!StickerPopup.IsOpen) return;
            StickerSearch.Focus();
            StickerSearch.SelectAll();
        });
    }

    private void CloseStickerPanel(bool focusComposer)
    {
        StickerPopup.IsOpen = false;
        if (focusComposer && Composer.IsEnabled && !AppServices.DemoMode) Composer.Focus();
    }

    private void StickerPopup_Closed(object? sender, EventArgs e)
    {
        _stickerPopupClosedAt = Environment.TickCount64;
        var point = Mouse.GetPosition(StickerButton);
        _stickerClosedOnButton = Mouse.LeftButton == MouseButtonState.Pressed && point.X >= 0 && point.Y >= 0
            && point.X < StickerButton.ActualWidth && point.Y < StickerButton.ActualHeight;
        StickerPopup.StaysOpen = false;
        _stickerHoverTimer?.Stop();
        _stickerHoverCell = null;
        SetStickerPreview(null);
        // A grade sai da memória (as miniaturas continuam guardadas para abrir rápido de novo).
        _stickerCells = [];
        StickerGrid.ItemsSource = null;
    }

    /// <summary>
    /// Um diálogo com o painel fechado (o painel fica por cima de tudo) e o painel aberto de novo depois, se estava aberto.
    /// </summary>
    private T WithStickerPanelClosed<T>(Func<T> dialog)
    {
        var reopen = StickerPopup.IsOpen;
        StickerPopup.IsOpen = false;
        try { return dialog(); }
        finally
        {
            if (reopen) OpenStickerPanel();
        }
    }

    /// <summary>O menu do botão direito é outra janelinha: com o painel fechando ao clicar fora, ele fecharia o painel junto.</summary>
    private void OpenStickerMenu(ContextMenu menu)
    {
        StickerPopup.StaysOpen = true;
        menu.Closed += (_, _) => StickerPopup.StaysOpen = false;
        menu.IsOpen = true;
    }

    // ───────────────────────── Abas, busca e grade ─────────────────────────

    /// <summary>Monta as abas (recentes, favoritas e cada pacote com a capa) e mostra a aba aberta ou a busca.</summary>
    private void RefreshStickerPanel(bool keepScroll)
    {
        var library = Stickers.Library;
        var packs = library.Packs;
        _stickerTabs.Clear();
        _stickerTabs.Add(new StickerTab(StickerTabKind.Recents));
        _stickerTabs.Add(new StickerTab(StickerTabKind.Favorites));
        foreach (var pack in packs)
        {
            var tab = new StickerTab(StickerTabKind.Pack, pack);
            if (pack.CoverId is { } cover) tab.Cover = Stickers.LibraryThumbnail(cover, StickerCoverSide, image => tab.Cover = image);
            _stickerTabs.Add(tab);
        }
        // A aba de antes; sem ela (o pacote foi apagado), as recentes, ou o primeiro pacote quando ainda não usou nenhuma.
        if (_stickerTabKey is null || _stickerTabs.All(t => t.Key != _stickerTabKey))
            _stickerTabKey = library.Recents.Count == 0 && packs.Count > 0 ? packs[0].Id.ToString("N") : "recentes";
        ShowStickerContent(keepScroll);
    }

    /// <summary>As figurinhas da aba aberta, ou as da busca quando tem alguma coisa escrita nela.</summary>
    private void ShowStickerContent(bool keepScroll)
    {
        var library = Stickers.Library;
        var query = StickerSearch.Text.Trim();
        IReadOnlyList<StickerInfo> stickers;
        Guid? packId = null;
        string title;
        (string Title, string Text) empty;
        if (query.Length > 0)
        {
            stickers = library.Search(query);
            title = $"{Count(stickers.Count, "figurinha", "figurinhas")} para “{query}”";
            empty = ("Nada encontrado", $"Nenhuma figurinha tem “{query}” no nome, nas etiquetas ou no nome do pacote.");
        }
        else
        {
            var tab = _stickerTabs.FirstOrDefault(t => t.Key == _stickerTabKey) ?? _stickerTabs[0];
            switch (tab.Kind)
            {
                case StickerTabKind.Recents:
                    stickers = library.Recents;
                    title = "Usadas por último";
                    empty = library.Packs.Count == 0 && library.Favorites.Count == 0
                        ? ("Você ainda não tem figurinhas",
                            "Crie a primeira com uma imagem, um GIF, um WebP ou um vídeo (botão Criar), ou importe um pacote (.sfpack) que alguém mandou.")
                        : ("Nenhuma figurinha usada ainda", "As que você mandar aparecem aqui, para achar rápido.");
                    break;
                case StickerTabKind.Favorites:
                    stickers = library.Favorites;
                    title = "Favoritas";
                    empty = ("Nenhuma favorita ainda", "Clique com o botão direito numa figurinha (aqui ou numa mensagem) e escolha Favoritar.");
                    break;
                default:
                    var pack = tab.Pack!;
                    packId = pack.Id;
                    stickers = library.InPack(pack.Id);
                    title = tab.Hint;
                    empty = ("O pacote está vazio", "Crie uma figurinha com o botão Criar: com este pacote aberto, ela já vem para cá.");
                    break;
            }
        }
        foreach (var tab in _stickerTabs) tab.IsSelected = query.Length == 0 && tab.Key == _stickerTabKey;
        StickerSectionTitle.Text = title.ToUpper(StickerCulture);
        var side = StickerThumbSide();
        var cells = new List<StickerCell>(stickers.Count);
        foreach (var info in stickers)
        {
            var cell = new StickerCell(info, packId);
            cell.Thumbnail = Stickers.LibraryThumbnail(info.Id, side, image => cell.Thumbnail = image);
            cells.Add(cell);
        }
        // Uma lista nova de uma vez (a grade monta tudo numa passada, sem um aviso por figurinha).
        _stickerCells = cells;
        StickerGrid.ItemsSource = cells;
        var none = cells.Count == 0;
        StickerEmpty.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        StickerScroll.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        StickerEmptyTitle.Text = empty.Title;
        StickerEmptyText.Text = empty.Text;
        if (!keepScroll) StickerScroll.ScrollToTop();
        if (_stickerPreview is { } preview && cells.All(c => c.Info.Id != preview.Sticker.Id)) SetStickerPreview(null);
    }

    /// <summary>O lado das miniaturas em pixels: a caixa da grade com a escala do Windows (96, 128 ou 192).</summary>
    private int StickerThumbSide()
    {
        var pixels = StickerCellBox * VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return pixels <= 96 ? 96 : pixels <= 128 ? 128 : 192;
    }

    private static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    private void StickerTab_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StickerTab tab) return;
        e.Handled = true;
        _stickerTabKey = tab.Key;
        if (StickerSearch.Text.Length > 0) StickerSearch.Clear(); // a busca some e a aba aparece
        else ShowStickerContent(keepScroll: false);
    }

    /// <summary>A roda do mouse anda pelas abas (elas ficam numa fileira só).</summary>
    private void StickerTabs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroll) return;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta / 2.0);
        e.Handled = true;
    }

    private void StickerSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (StickerPopup.IsOpen) ShowStickerContent(keepScroll: false);
    }

    /// <summary>Esc limpa a busca (e, vazia, fecha o painel); Enter prepara a primeira figurinha que apareceu.</summary>
    private void StickerSearch_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (StickerSearch.Text.Length > 0) StickerSearch.Clear();
            else CloseStickerPanel(focusComposer: true);
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (_stickerCells.FirstOrDefault() is { } first) PrepareSticker(first.Info);
        }
    }

    // ───────────────────────── Figurinhas do painel ─────────────────────────

    private static StickerCell? CellOf(object sender) => (sender as FrameworkElement)?.DataContext as StickerCell;

    private void StickerCell_MouseEnter(object sender, MouseEventArgs e)
    {
        if (CellOf(sender) is not { } cell) return;
        _stickerHoverCell = cell;
        if (_stickerPreview is null)
        {
            SetStickerPreview(cell);
            return;
        }
        if (_stickerHoverTimer is null)
        {
            _stickerHoverTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = StickerHoverDelay };
            _stickerHoverTimer.Tick += (_, _) =>
            {
                _stickerHoverTimer.Stop();
                // Só se o mouse ainda está nela (passando por cima a caminho de outra coisa, a prévia fica como estava).
                if (_stickerHoverCell is { } hovered && Mouse.DirectlyOver is FrameworkElement { DataContext: StickerCell over } && over == hovered)
                    SetStickerPreview(hovered);
            };
        }
        _stickerHoverTimer.Stop();
        _stickerHoverTimer.Start();
    }

    private void StickerCell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (CellOf(sender) is not { } cell) return;
        e.Handled = true;
        PrepareSticker(cell.Info);
    }

    private void StickerCell_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not StickerCell cell) return;
        e.Handled = true;
        SetStickerPreview(cell);
        var info = cell.Info;
        var library = Stickers.Library;
        var menu = new ContextMenu { PlacementTarget = element };
        var send = MenuItemFor("Mandar agora", "", () => SendStickerFromPanel(info));
        send.IsEnabled = CanSendSticker;
        menu.Items.Add(send);
        menu.Items.Add(MenuItemFor("Preparar para mandar", "", () => PrepareSticker(info)));
        if (_stickerPreview is { HasSound: true } preview)
            menu.Items.Add(MenuItemFor(preview.IsPlaying ? "Parar o som" : $"Tocar o som ({preview.SoundText})", preview.IsPlaying ? "" : "",
                () => Stickers.ToggleSound(preview)));
        menu.Items.Add(new Separator());
        var favorite = library.IsFavorite(info.Id);
        menu.Items.Add(MenuItemFor(favorite ? "Tirar das favoritas" : "Favoritar", favorite ? "" : "", () => library.SetFavorite(info.Id, !favorite)));
        menu.Items.Add(MenuItemFor("Mudar o nome…", "", () => RenameSticker(info)));
        menu.Items.Add(PackMenu("Colocar em outro pacote", info.Id, cell.PackId, pack => AddStickerToPack(info, pack)));
        if (cell.PackId is { } packId && library.FindPack(packId) is { } current)
        {
            var index = current.Stickers.IndexOf(info.Id);
            menu.Items.Add(new Separator());
            if (current.CoverId != info.Id) menu.Items.Add(MenuItemFor("Usar como capa do pacote", "", () => library.SetCover(packId, info.Id)));
            if (index > 0) menu.Items.Add(MenuItemFor("Mover para antes", "", () => library.Move(packId, info.Id, index - 1)));
            if (index >= 0 && index < current.Stickers.Count - 1) menu.Items.Add(MenuItemFor("Mover para depois", "", () => library.Move(packId, info.Id, index + 1)));
            menu.Items.Add(MenuItemFor("Tirar deste pacote", "", () => RemoveStickerFromPack(info, current)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor("Apagar a figurinha…", "", () => DeleteSticker(info), danger: true));
        OpenStickerMenu(menu);
    }

    /// <summary>A prévia de baixo: a figurinha animando, o nome, os detalhes e o botão do som (quando tem som de verdade).</summary>
    private void SetStickerPreview(StickerCell? cell)
    {
        if (cell is not null && _stickerPreview?.Sticker.Id == cell.Info.Id) return;
        if (_stickerPreview is { } old)
        {
            old.PropertyChanged -= OnStickerPreviewChanged;
            if (old.IsPlaying) Stickers.StopSound();
        }
        _stickerPreview = cell is null ? null : Stickers.LibraryItem(cell.Info);
        StickerPreviewView.Item = _stickerPreview;
        if (cell is null || _stickerPreview is null)
        {
            StickerPreviewPanel.Visibility = Visibility.Hidden;
            return;
        }
        _stickerPreview.PropertyChanged += OnStickerPreviewChanged;
        StickerPreviewName.Text = cell.Info.Name.Length > 0 ? cell.Info.Name : "Sem nome";
        StickerPreviewInfo.Text = cell.Details;
        StickerPreviewPanel.Visibility = Visibility.Visible;
        UpdateStickerPreviewSound();
    }

    private void OnStickerPreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == _stickerPreview && e.PropertyName is nameof(StickerItem.SoundGlyph) or nameof(StickerItem.SoundHint) or nameof(StickerItem.HasSound))
            UpdateStickerPreviewSound();
    }

    private void UpdateStickerPreviewSound()
    {
        if (_stickerPreview is not { } item) return;
        StickerPreviewSound.Visibility = item.HasSound ? Visibility.Visible : Visibility.Collapsed;
        StickerPreviewSoundGlyph.Text = item.SoundGlyph;
        StickerPreviewSound.ToolTip = item.SoundHint;
    }

    private void StickerPreviewSound_Click(object sender, RoutedEventArgs e)
    {
        if (_stickerPreview is { } item) Stickers.ToggleSound(item);
    }

    /// <summary>Um submenu com os pacotes (os cheios e os que já têm a figurinha ficam apagados) e "Novo pacote…".</summary>
    private MenuItem PackMenu(string header, string? stickerId, Guid? except, Action<StickerPack> choose)
    {
        var parent = new MenuItem { Header = header, Tag = "" };
        foreach (var pack in Stickers.Library.Packs.Where(p => p.Id != except))
        {
            var has = stickerId is not null && pack.Stickers.Contains(stickerId);
            var item = MenuItemFor(pack.Name, has ? "" : string.Empty, () => choose(pack));
            item.IsEnabled = !has && pack.Stickers.Count < StickerLimits.MaxStickersPerPack;
            parent.Items.Add(item);
        }
        if (parent.Items.Count > 0) parent.Items.Add(new Separator());
        parent.Items.Add(MenuItemFor("Novo pacote…", "", () =>
        {
            if (AskNewStickerPack() is { } created) choose(created);
        }));
        return parent;
    }

    private StickerPack? AskNewStickerPack()
    {
        var name = WithStickerPanelClosed(() => NameDialog.Ask(Window.GetWindow(this), "Novo pacote de figurinhas",
            "Dê um nome para o pacote. Dá para mudar depois e mandar o pacote inteiro para alguém.", null, "ex.: Memes da call",
            StickerLimits.MaxPackNameLength, "Criar pacote"));
        return name is null ? null : Stickers.CreatePack(name);
    }

    private void AddStickerToPack(StickerInfo info, StickerPack pack)
    {
        if (Stickers.Library.AddToPack(pack.Id, info.Id)) _shell.Toast($"Figurinha colocada em {pack.Name}.", ToastKind.Success);
        else _shell.Toast($"Não deu para colocar em {pack.Name} (o pacote pode estar cheio, com {StickerLimits.MaxStickersPerPack}).", ToastKind.Warning);
    }

    private void RemoveStickerFromPack(StickerInfo info, StickerPack pack)
    {
        var library = Stickers.Library;
        // Fora de outro pacote, das favoritas e das recentes, ela some deste PC: pergunta antes.
        var elsewhere = library.Packs.Any(p => p.Id != pack.Id && p.Stickers.Contains(info.Id)) || library.IsFavorite(info.Id)
            || library.Recents.Any(r => r.Id == info.Id);
        if (!elsewhere && !WithStickerPanelClosed(() => ConfirmDialog.Ask(Window.GetWindow(this), "Tirar a figurinha do pacote?",
                "Ela não está em outro pacote, nas favoritas nem nas recentes, então some deste PC.", "Tirar e apagar", danger: true)))
            return;
        library.RemoveFromPack(pack.Id, info.Id);
    }

    private void RenameSticker(StickerInfo info)
    {
        var name = WithStickerPanelClosed(() => NameDialog.Ask(Window.GetWindow(this), "Mudar o nome da figurinha",
            "O nome ajuda a achar a figurinha na busca e vai junto quando você manda.", info.Name, "ex.: gato dançando",
            ChatSticker.MaxNameLength, "Salvar"));
        if (name is not null) Stickers.Library.Rename(info.Id, name);
    }

    private void DeleteSticker(StickerInfo info)
    {
        var title = info.Name.Length > 0 ? $"Apagar a figurinha “{info.Name}”?" : "Apagar a figurinha?";
        if (!WithStickerPanelClosed(() => ConfirmDialog.Ask(Window.GetWindow(this), title,
                "Ela sai de todos os pacotes, das favoritas e das recentes, e o arquivo some deste PC. Quem já recebeu continua com a dela.",
                "Apagar", danger: true)))
            return;
        Stickers.Library.Delete(info.Id);
    }

    // ───────────────────────── Pacotes ─────────────────────────

    private void StickerTab_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not StickerTab { Pack: { } pack }) return;
        e.Handled = true;
        var library = Stickers.Library;
        var packs = library.Packs.ToList();
        var index = packs.FindIndex(p => p.Id == pack.Id);
        var empty = pack.Stickers.Count == 0;
        var menu = new ContextMenu { PlacementTarget = element };
        menu.Items.Add(MenuItemFor("Mudar o nome…", "", () => RenameStickerPack(pack)));
        var share = MenuItemFor("Mandar o pacote nesta conversa", "", () => _ = ShareStickerPackAsync(pack));
        share.IsEnabled = !empty && CanSendSticker;
        menu.Items.Add(share);
        var export = MenuItemFor("Exportar para um arquivo…", "", () => _ = ExportStickerPackAsync(pack));
        export.IsEnabled = !empty;
        menu.Items.Add(export);
        if (packs.Count > 1) menu.Items.Add(new Separator());
        if (index > 0) menu.Items.Add(MenuItemFor("Mover para a esquerda", "", () => library.MovePack(pack.Id, index - 1)));
        if (index >= 0 && index < packs.Count - 1) menu.Items.Add(MenuItemFor("Mover para a direita", "", () => library.MovePack(pack.Id, index + 1)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor("Apagar o pacote…", "", () => DeleteStickerPack(pack), danger: true));
        OpenStickerMenu(menu);
    }

    private void RenameStickerPack(StickerPack pack)
    {
        var name = WithStickerPanelClosed(() => NameDialog.Ask(Window.GetWindow(this), "Mudar o nome do pacote",
            "O nome novo vale aqui e para quem receber o pacote daqui para frente.", pack.Name, "ex.: Memes da call",
            StickerLimits.MaxPackNameLength, "Salvar"));
        if (name is not null && !Stickers.Library.RenamePack(pack.Id, name)) _shell.Toast("Esse pacote não existe mais.", ToastKind.Warning);
    }

    private void DeleteStickerPack(StickerPack pack)
    {
        var message = pack.Stickers.Count switch
        {
            0 => "O pacote está vazio.",
            1 => "A figurinha dele some deste PC, a não ser que esteja em outro pacote, nas favoritas ou nas recentes.",
            var n => $"As {n} figurinhas dele somem deste PC, a não ser as que estão em outro pacote, nas favoritas ou nas recentes.",
        };
        if (!WithStickerPanelClosed(() => ConfirmDialog.Ask(Window.GetWindow(this), $"Apagar o pacote {pack.Name}?",
                message + " Quem já recebeu o pacote continua com ele.", "Apagar", danger: true)))
            return;
        Stickers.Library.DeletePack(pack.Id);
    }

    private async Task ExportStickerPackAsync(StickerPack pack)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar o pacote de figurinhas",
            FileName = SafeFileName(pack.Name) + StickerLibrary.PackExtension,
            Filter = "Pacote de figurinhas do ScreenFlow|*" + StickerLibrary.PackExtension,
            DefaultExt = StickerLibrary.PackExtension,
            AddExtension = true,
        };
        if (WithStickerPanelClosed(() => dialog.ShowDialog(Window.GetWindow(this))) != true) return;
        var path = dialog.FileName;
        try { await Task.Run(() => WritePackFile(pack.Id, path)); }
        catch (InvalidOperationException exception)
        {
            _shell.Toast(exception.Message, ToastKind.Warning);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Pacote de figurinhas não foi exportado: {exception.Message}");
            _shell.Toast("Não deu para gravar o pacote nessa pasta.", ToastKind.Warning);
            return;
        }
        _shell.Toast($"Pacote {pack.Name} exportado.", ToastKind.Success, "Mostrar na pasta", () => ShowFileInFolder(path));
    }

    /// <summary>Grava o pacote num arquivo temporário e troca no fim (sem deixar um arquivo pela metade).</summary>
    private static void WritePackFile(Guid packId, string path)
    {
        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                Stickers.Library.ExportPack(packId, stream);
            File.Move(temp, path, overwrite: true);
        }
        finally { DeleteQuietly(temp); }
    }

    /// <summary>Grava o pacote e anexa na caixa de escrever: vai como um arquivo, e quem recebe importa com um clique.</summary>
    private async Task ShareStickerPackAsync(StickerPack pack)
    {
        string path;
        try { path = await Task.Run(() => ExportForChat(pack)); }
        catch (InvalidOperationException exception)
        {
            _shell.Toast(exception.Message, ToastKind.Warning);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Pacote de figurinhas não foi preparado para mandar: {exception.Message}");
            _shell.Toast("Não deu para preparar o arquivo do pacote.", ToastKind.Warning);
            return;
        }
        CloseStickerPanel(focusComposer: false);
        AttachFiles([path]);
        _shell.Toast($"O pacote {pack.Name} está anexado: aperte Enter para mandar.", ToastKind.Info);
    }

    /// <summary>
    /// O arquivo do pacote para mandar no chat, em "figurinhas/mandados/&lt;SHA-256&gt;/&lt;nome&gt;.sfpack": o mesmo pacote sem
    /// mudanças dá o mesmo arquivo (não duplica), e quem recebe vê só o nome do pacote.
    /// </summary>
    private static string ExportForChat(StickerPack pack)
    {
        var root = Path.Combine(Stickers.Library.Folder, "mandados");
        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            string hash;
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                Stickers.Library.ExportPack(pack.Id, stream);
                stream.Position = 0;
                hash = Convert.ToHexString(SHA256.HashData(stream))[..16].ToLowerInvariant();
            }
            var folder = Path.Combine(root, hash);
            var path = Path.Combine(folder, SafeFileName(pack.Name) + StickerLibrary.PackExtension);
            if (File.Exists(path)) return path;
            Directory.CreateDirectory(folder);
            File.Move(temp, path);
            return path;
        }
        finally { DeleteQuietly(temp); }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Log.Debug($"Arquivo temporário ficou: {exception.Message}"); }
    }

    /// <summary>Um nome de arquivo que o Windows aceita (sem os caracteres proibidos nem os nomes reservados).</summary>
    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (clean.Length == 0) return "figurinhas";
        return ReservedFileNames.Contains(clean) ? "_" + clean : clean;
    }

    private static void ShowFileInFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception exception) { Log.Debug($"A pasta do pacote não abriu: {exception.Message}"); }
    }

    // ───────────────────────── Criar e importar ─────────────────────────

    private void StickerCreate_Click(object sender, RoutedEventArgs e) => OpenStickerEditor();

    private void StickerImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importar figurinhas",
            Filter = $"Pacotes, imagens, GIFs e vídeos|*{StickerLibrary.PackExtension};{StickerImaging.SourcePatterns}"
                + $"|Pacotes de figurinhas do ScreenFlow|*{StickerLibrary.PackExtension}|{StickerImaging.FileFilter}",
        };
        if (WithStickerPanelClosed(() => dialog.ShowDialog(Window.GetWindow(this))) != true) return;
        var path = dialog.FileName;
        if (string.Equals(Path.GetExtension(path), StickerLibrary.PackExtension, StringComparison.OrdinalIgnoreCase)) _ = ImportStickerPackAsync(path);
        else OpenStickerEditor(path);
    }

    /// <summary>O "Importar figurinhas" de um pacote que chegou como arquivo no chat (já baixado) ou que você mandou.</summary>
    private void FileImportStickers_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { LocalPath: { } path }) _ = ImportStickerPackAsync(path);
    }

    /// <summary>Importa um .sfpack (conferido figurinha por figurinha) e abre o painel nele.</summary>
    private async Task ImportStickerPackAsync(string path)
    {
        StickerImportResult result;
        try
        {
            result = await Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return Stickers.Library.ImportPack(stream);
            });
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            _shell.Toast(exception.Message, ToastKind.Warning);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Pacote de figurinhas não abriu: {exception.Message}");
            _shell.Toast("O Windows não abriu esse arquivo de pacote.", ToastKind.Warning);
            return;
        }
        var pack = result.Pack;
        var message = result.Merged
            ? result.Added switch
            {
                0 => $"Você já tinha todas as figurinhas de {pack.Name}.",
                1 => $"{pack.Name} ganhou 1 figurinha nova.",
                var n => $"{pack.Name} ganhou {n} figurinhas novas.",
            }
            : $"Pacote {pack.Name} importado, com {Count(pack.Stickers.Count, "figurinha", "figurinhas")}.";
        if (result.Skipped > 0)
            message += result.Skipped == 1 ? " 1 ficou de fora (não abriu ou passou do limite do pacote)." : $" {result.Skipped} ficaram de fora (não abriram ou passaram do limite do pacote).";
        _shell.Toast(message, ToastKind.Success);
        _stickerTabKey = pack.Id.ToString("N");
        StickerSearch.Clear();
        OpenStickerPanel();
    }

    /// <summary>Abre o criador (no pacote aberto no painel). Guardou sem mandar: o painel abre no pacote dela.</summary>
    private void OpenStickerEditor(string? path = null)
    {
        Guid? packId = _stickerTabKey is { } key && Guid.TryParseExact(key, "N", out var id) ? id : null;
        StickerPopup.IsOpen = false;
        var send = CanSendSticker ? new Func<StickerInfo, string?>(SendStickerNow) : null;
        var editor = new StickerEditorWindow(Window.GetWindow(this), send, packId, path);
        editor.ShowDialog();
        if (editor.Sent)
        {
            if (Composer.IsEnabled && !AppServices.DemoMode) Composer.Focus();
            return;
        }
        if (editor.Saved is { } saved && Stickers.Library.Packs.FirstOrDefault(p => p.Stickers.Contains(saved.Id)) is { } pack)
            _stickerTabKey = pack.Id.ToString("N");
        StickerSearch.Clear();
        OpenStickerPanel();
    }

    // ───────────────────────── A figurinha preparada ─────────────────────────

    /// <summary>Põe a figurinha na caixa de escrever (Enter manda, Esc tira) e fecha o painel.</summary>
    private void PrepareSticker(StickerInfo info)
    {
        SetStickerDraft(info);
        CloseStickerPanel(focusComposer: true);
    }

    private void SetStickerDraft(StickerInfo? info)
    {
        _stickerDraft = info;
        StickerDraftView.Item = info is null ? null : Stickers.LibraryItem(info);
        StickerDraftPanel.Visibility = info is null ? Visibility.Collapsed : Visibility.Visible;
        if (info is not null)
        {
            StickerDraftTitle.Text = info.Name.Length > 0 ? info.Name : "Figurinha pronta para mandar";
            StickerDraftInfo.Text = $"{info.Description} · Enter manda · Esc tira";
        }
        UpdateComposer();
    }

    private void RemoveStickerDraft_Click(object sender, RoutedEventArgs e)
    {
        SetStickerDraft(null);
        if (Composer.IsEnabled && !AppServices.DemoMode) Composer.Focus();
    }

    private void SendStickerFromPanel(StickerInfo info)
    {
        if (SendStickerNow(info) is { } problem)
        {
            _shell.Toast(problem, ToastKind.Warning);
            return;
        }
        CloseStickerPanel(focusComposer: true);
    }

    /// <summary>Manda a figurinha agora no canal ou na conversa privada aberta. O motivo, em português, quando não foi.</summary>
    private string? SendStickerNow(StickerInfo info)
    {
        string? problem;
        try
        {
            if (!DirectMode) problem = Stickers.Send(info, null);
            else problem = AppServices.Direct.Current?.Id is { } peer ? Stickers.Send(info, peer) : "Escolha uma conversa.";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warn($"Figurinha não foi enviada: {exception.Message}");
            problem = "A figurinha não foi enviada.";
        }
        if (problem is null) _stickToBottom = true;
        return problem;
    }

    // ───────────────────────── Figurinhas das mensagens ─────────────────────────

    private static StickerItem? StickerItemOf(object sender) => (sender as FrameworkElement)?.DataContext as StickerItem;

    private void StickerSound_Click(object sender, RoutedEventArgs e)
    {
        if (StickerItemOf(sender) is { } item) Stickers.ToggleSound(item);
    }

    private void StickerRetry_Click(object sender, RoutedEventArgs e)
    {
        if (StickerItemOf(sender) is { } item) Stickers.Retry(item);
    }

    private async void StickerFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (StickerItemOf(sender) is not { } item) return;
        var favorite = !item.IsFavorite;
        if (await Stickers.ToggleFavorite(item))
            _shell.Toast(favorite ? "Figurinha guardada nas favoritas." : "Figurinha tirada das favoritas.", ToastKind.Success);
    }

    private void StickerCopyName_Click(object sender, RoutedEventArgs e)
    {
        if (StickerItemOf(sender) is { HasName: true } item) CopyText(item.Name, "Nome copiado.");
    }

    /// <summary>"Salvar num pacote": os seus pacotes (montados na hora de abrir) e "Novo pacote…".</summary>
    private void StickerSaveMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) || sender is not MenuItem menu || menu.DataContext is not StickerItem item) return;
        menu.Items.Clear();
        foreach (var pack in Stickers.Library.Packs)
        {
            var has = item.Sticker.Key is null && pack.Stickers.Contains(item.Sticker.Id);
            var choice = MenuItemFor(pack.Name, has ? "" : string.Empty, () => _ = SaveChatSticker(item, pack));
            choice.IsEnabled = !has && pack.Stickers.Count < StickerLimits.MaxStickersPerPack;
            menu.Items.Add(choice);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor("Novo pacote…", "", () =>
        {
            if (AskNewStickerPack() is { } created) _ = SaveChatSticker(item, created);
        }));
    }

    private async Task SaveChatSticker(StickerItem item, StickerPack pack)
    {
        if (await Stickers.SaveAsync(item, pack.Id) is not null) _shell.Toast($"Figurinha guardada em {pack.Name}.", ToastKind.Success);
    }

    // ───────────────────────── Capturas de tela ─────────────────────────

    /// <summary>
    /// Capturas do CI: o painel aberto na aba <paramref name="tabKey"/> com a prévia de <paramref name="previewName"/>, e uma
    /// figurinha preparada na caixa de escrever. Com <paramref name="open"/> false, fecha tudo de novo.
    /// </summary>
    internal FrameworkElement? ShowStickerDemo(bool open, string? tabKey = null, string? previewName = null, string? draftName = null)
    {
        if (!open)
        {
            StickerPopup.IsOpen = false;
            StickerPopup.StaysOpen = false;
            SetStickerDraft(null);
            return null;
        }
        var library = Stickers.Library;
        SetStickerDraft(library.Search(draftName ?? string.Empty).FirstOrDefault());
        _stickerTabKey = tabKey ?? _stickerTabKey;
        StickerSearch.Clear();
        // Sem a janela ativa (a do CI fica fora da tela) o painel não pegaria o mouse: fica aberto mesmo assim.
        StickerPopup.StaysOpen = true;
        OpenStickerPanel();
        if (previewName is not null && _stickerCells.FirstOrDefault(c => c.Info.Name == previewName) is { } cell) SetStickerPreview(cell);
        return StickerPopup.Child as FrameworkElement;
    }
}
