using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Media;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.5.0) O criador de figurinhas: escolhe a imagem, o GIF, o WebP ou o vídeo; recorta (quadrada ou livre), escolhe o
/// tamanho, tira o fundo de cor lisa; da animação e do vídeo, o trecho, os quadros por segundo e quantas vezes repete; o
/// som de um arquivo (ou do próprio vídeo), com o trecho e o atraso para ficar junto. A cada mudança a figurinha é montada
/// de novo fora da thread da interface (a anterior é cancelada), e a prévia mostra o arquivo de verdade, no tamanho final.
/// </summary>
public partial class StickerEditorWindow : Window
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private const string NewPackChoice = "＋ Novo pacote…";

    private readonly Func<StickerInfo, string?>? _send;
    private readonly DispatcherTimer _debounce;
    private StickerEditor? _editor;
    private CancellationTokenSource? _build;
    private CancellationTokenSource? _open;
    private StickerBuildResult? _result;
    private StickerItem? _resultItem;
    private string? _soundPath;
    private bool _soundFollowsVideo;
    private bool _quiet;
    private int _version;
    private int _shownStart = -1;
    private Guid? _lastPack;
    /// <summary>Onde a última versão guardada entrou, e se foi este criador que pôs ela lá (para tirar se mudar).</summary>
    private Guid? _savedPack;
    private bool _savedIntoPack;

    /// <param name="send">Manda a figurinha guardada na conversa aberta (devolve o motivo quando não deu). Null: só guardar.</param>
    /// <param name="packId">O pacote que já vem escolhido (o aberto no painel).</param>
    public StickerEditorWindow(Window? owner, Func<StickerInfo, string?>? send, Guid? packId = null, string? path = null)
    {
        InitializeComponent();
        Owner = Dialog.Usable(owner);
        if (Owner is null) WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _send = send;
        _lastPack = packId;
        if (send is null)
        {
            SendButton.Visibility = Visibility.Collapsed;
            SaveButton.Style = (Style)FindResource("PrimaryButton");
            SaveButton.IsDefault = true;
        }
        ResultChecker.Background = CropBox.Checker;
        _debounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Rebuild();
        };
        FillPacks(packId);
        UpdateLimits();
        UpdateLabels();
        SourceInitialized += (_, _) => ThemeManager.ApplyFrame(this);
        Closed += (_, _) =>
        {
            _debounce.Stop();
            _build?.Cancel();
            _open?.Cancel();
            if (_resultItem is not null) _resultItem.PropertyChanged -= OnResultItemChanged;
            AppServices.Stickers.StopSound();
        };
        if (path is not null) Loaded += (_, _) => _ = OpenAsync(path);
    }

    /// <summary>A figurinha guardada (null se a pessoa cancelou).</summary>
    public StickerInfo? Saved { get; private set; }

    /// <summary>Foi guardada e mandada na conversa aberta.</summary>
    public bool Sent { get; private set; }

    private static AppSettingsView Limits => new(AppServices.Settings.Current.StickerMaxKb, AppServices.Settings.Current.StickerMaxSeconds,
        AppServices.Settings.Current.StickerMaxAudioSeconds);

    private readonly record struct AppSettingsView(int MaxKb, int MaxSeconds, int MaxAudioSeconds);

    private void UpdateLimits()
    {
        var limits = Limits;
        LimitsText.Text = $"Até {limits.MaxKb} KB · animação de até {limits.MaxSeconds} s · som de até {limits.MaxAudioSeconds} s (Configurações › Voz e sala)";
        DurationSlider.Maximum = limits.MaxSeconds * 1000;
        SoundLengthSlider.Maximum = limits.MaxAudioSeconds * 1000;
    }

    // ───────────────────────── Origem ─────────────────────────

    private void PickSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Escolha a imagem, o GIF, o WebP ou o vídeo", Filter = StickerImaging.FileFilter };
        if (dialog.ShowDialog(this) == true) _ = OpenAsync(dialog.FileName);
    }

    private static string[]? DroppedFiles(DragEventArgs e)
        => e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files ? files : null;

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is null) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        if (DroppedFiles(e) is not { } files) return;
        e.Handled = true;
        _ = OpenAsync(files[0]);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            PickSource_Click(sender, e);
            e.Handled = true;
        }
    }

    private async Task OpenAsync(string path)
    {
        _open?.Cancel();
        _build?.Cancel();
        var open = _open = new CancellationTokenSource();
        EmptyState.Visibility = Visibility.Collapsed;
        LoadingState.Visibility = Visibility.Visible;
        LoadingText.Text = $"Abrindo {Path.GetFileName(path)}…";
        try
        {
            var editor = await StickerEditor.OpenAsync(path, open.Token);
            var frame = await editor.FrameAtAsync(0, open.Token);
            if (open != _open) return;
            Show(editor, frame);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (open != _open) return;
            Log.Warn($"Criador de figurinhas não abriu {Path.GetFileName(path)}: {exception.Message}");
            var message = exception is InvalidDataException ? exception.Message : "Não deu para abrir esse arquivo.";
            if (_editor is null) EmptyState.Visibility = Visibility.Visible;
            ShowProblem(message);
        }
        finally
        {
            if (open == _open) LoadingState.Visibility = Visibility.Collapsed;
        }
    }

    private void Show(StickerEditor editor, BgraFrame frame)
    {
        _editor = editor;
        _result = null;
        _shownStart = 0;
        var source = editor.Source;
        _quiet = true;
        try
        {
            Crop.Source = StickerImaging.ToBitmap(frame);
            Crop.Square = SquareToggle.IsChecked == true;
            Crop.Crop = SquareToggle.IsChecked == true ? StickerEditor.CenterSquare(frame.Width, frame.Height) : new Rect(0, 0, 1, 1);
            SourceName.Text = Path.GetFileName(source.Path);
            SourceName.ToolTip = source.Path;
            SourceInfo.Text = Describe(source);
            AnimationOptions.Visibility = source.Animated ? Visibility.Visible : Visibility.Collapsed;
            VideoSoundButton.Visibility = source is { Kind: StickerSourceKind.Video, HasAudio: true } ? Visibility.Visible : Visibility.Collapsed;
            if (source.Animated)
            {
                var max = Limits.MaxSeconds * 1000;
                var duration = Math.Max(100, source.DurationMs);
                StartSlider.Maximum = Math.Max(0, duration - 100);
                StartSlider.Value = 0;
                StartSlider.IsEnabled = duration > max;
                DurationSlider.Minimum = Math.Min(500, duration);
                DurationSlider.Maximum = Math.Max(DurationSlider.Minimum, Math.Min(max, duration));
                // GIF e WebP: a animação inteira (até o limite); vídeo: os 3 primeiros segundos.
                DurationSlider.Value = source.Kind == StickerSourceKind.Video ? Math.Min(3000, DurationSlider.Maximum) : DurationSlider.Maximum;
                DurationSlider.IsEnabled = DurationSlider.Maximum > DurationSlider.Minimum;
                LoopForever.IsChecked = source.Loops == 0 || source.Kind == StickerSourceKind.Video;
                if (source.Loops is >= 1 and <= 3 && source.Kind != StickerSourceKind.Video)
                    (source.Loops == 1 ? LoopOnce : source.Loops == 2 ? LoopTwice : LoopThrice).IsChecked = true;
            }
            if (_soundFollowsVideo) ClearSound();
            if (NameBox.Text.Trim().Length == 0) NameBox.Text = ChatStickers.CleanName(Path.GetFileNameWithoutExtension(source.Path));
            Options.IsEnabled = true;
            CropHint.Visibility = Visibility.Visible;
        }
        finally { _quiet = false; }
        UpdateLabels();
        Rebuild();
    }

    private static string Describe(StickerSource source)
    {
        var kind = source.Kind switch
        {
            StickerSourceKind.Gif => source.Animated ? "GIF animado" : "GIF",
            StickerSourceKind.WebP => source.Animated ? "WebP animado" : "WebP",
            StickerSourceKind.Video => source.HasAudio ? "Vídeo com som" : "Vídeo",
            _ => "Imagem",
        };
        var text = $"{kind} · {source.Width}×{source.Height}";
        return source.Animated ? $"{text} · {Seconds(source.DurationMs)}" : text;
    }

    private static string Seconds(double ms) => (ms / 1000).ToString(ms < 10_000 ? "0.0" : "0", PtBr) + " s";

    // ───────────────────────── Escolhas ─────────────────────────

    private StickerEditOptions CurrentOptions() => new()
    {
        Crop = Crop.Crop,
        Side = Size384.IsChecked == true ? 384 : Size256.IsChecked == true ? 256 : Sticker.MaxSide,
        RemoveBackground = BackgroundToggle.IsChecked == true,
        Tolerance = (int)Math.Round(ToleranceSlider.Value),
        StartMs = (int)Math.Round(StartSlider.Value),
        DurationMs = (int)Math.Round(DurationSlider.Value),
        Fps = Fps10.IsChecked == true ? 10 : Fps20.IsChecked == true ? 20 : Fps25.IsChecked == true ? 25 : 15,
        Loops = LoopOnce.IsChecked == true ? 1 : LoopTwice.IsChecked == true ? 2 : LoopThrice.IsChecked == true ? 3 : 0,
        SoundPath = _soundPath,
        SoundStartMs = (int)Math.Round(SoundStartSlider.Value),
        SoundMs = (int)Math.Round(SoundLengthSlider.Value),
        SoundDelayMs = (int)Math.Round(SoundDelaySlider.Value),
    };

    /// <summary>Monta de novo daqui a pouco (arrastar um controle não monta a cada passo).</summary>
    private void Schedule()
    {
        if (_quiet || _editor is null) return;
        _debounce.Stop();
        _debounce.Start();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        UpdateLabels();
        Schedule();
    }

    private void Slider_Committed(object sender, MouseButtonEventArgs e)
    {
        if (_quiet || _editor is null) return;
        _debounce.Stop();
        Rebuild();
    }

    private void Slider_KeyUp(object sender, KeyEventArgs e) => Schedule();

    private void Tolerance_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        Schedule();
    }

    private void Start_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_soundFollowsVideo && !_quiet) FollowVideo();
        UpdateLabels();
        Schedule();
    }

    private void Duration_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_soundFollowsVideo && !_quiet) FollowVideo();
        UpdateLabels();
        Schedule();
    }

    private void SoundStart_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        Schedule();
    }

    private void SoundLength_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        Schedule();
    }

    private void SoundDelay_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        Schedule();
    }

    private void Crop_CropCommitted(object? sender, EventArgs e)
    {
        if (_editor is null) return;
        _debounce.Stop();
        Rebuild();
    }

    private void Square_Changed(object sender, RoutedEventArgs e)
    {
        var square = SquareToggle.IsChecked == true;
        Crop.Square = square;
        if (square && Crop.Source is { Width: > 0, Height: > 0 } image)
        {
            // O maior quadrado dentro do recorte atual, no meio dele.
            var crop = Crop.Crop;
            var side = Math.Min(crop.Width * image.Width, crop.Height * image.Height);
            var width = side / image.Width;
            var height = side / image.Height;
            Crop.Crop = StickerEditor.Normalize(new Rect(crop.X + (crop.Width - width) / 2, crop.Y + (crop.Height - height) / 2, width, height));
        }
        Schedule();
    }

    private void FullImage_Click(object sender, RoutedEventArgs e)
    {
        SquareToggle.IsChecked = false;
        Crop.Square = false;
        Crop.Crop = new Rect(0, 0, 1, 1);
        Schedule();
    }

    private void CenterCrop_Click(object sender, RoutedEventArgs e)
    {
        if (Crop.Source is not { } image) return;
        SquareToggle.IsChecked = true;
        Crop.Square = true;
        Crop.Crop = StickerEditor.CenterSquare((int)Math.Round(image.Width), (int)Math.Round(image.Height));
        Schedule();
    }

    private void UpdateLabels()
    {
        if (!IsInitialized) return;
        var removing = BackgroundToggle.IsChecked == true;
        TolerancePanel.Visibility = removing ? Visibility.Visible : Visibility.Collapsed;
        ToleranceSlider.Visibility = TolerancePanel.Visibility;
        ToleranceValue.Text = ToleranceSlider.Value switch
        {
            < 25 => "pouco (só a cor exata)",
            < 60 => "médio",
            _ => "muito (cores parecidas também)",
        };
        StartValue.Text = Seconds(StartSlider.Value);
        DurationValue.Text = Seconds(DurationSlider.Value);
        SoundStartValue.Text = Seconds(SoundStartSlider.Value);
        SoundLengthValue.Text = Seconds(SoundLengthSlider.Value);
        SoundDelayValue.Text = SoundDelaySlider.Value < 1 ? "junto" : Seconds(SoundDelaySlider.Value);
    }

    // ───────────────────────── Som ─────────────────────────

    private void PickSound_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Escolha o som da figurinha", Filter = StickerImaging.AudioFilter };
        if (dialog.ShowDialog(this) == true) _ = OpenSoundAsync(dialog.FileName, followVideo: false);
    }

    private void VideoSound_Click(object sender, RoutedEventArgs e)
    {
        if (_editor?.Source is { Kind: StickerSourceKind.Video, HasAudio: true } source) _ = OpenSoundAsync(source.Path, followVideo: true);
    }

    private void RemoveSound_Click(object sender, RoutedEventArgs e)
    {
        ClearSound();
        Schedule();
    }

    private void ClearSound()
    {
        _soundPath = null;
        _soundFollowsVideo = false;
        SoundOptions.Visibility = Visibility.Collapsed;
        RemoveSoundButton.Visibility = Visibility.Collapsed;
        SoundName.Text = "Sem som. Com som, a figurinha mostra um botão para tocar (e só toca sozinha para quem ligar isso nas Configurações).";
    }

    private async Task OpenSoundAsync(string path, bool followVideo)
    {
        int length;
        try { length = await Task.Run(() => StickerSound.DurationMs(path)); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Debug($"Som da figurinha não abriu: {exception.Message}");
            ShowProblem("O Windows não abriu o som desse arquivo (ou ele não tem som).");
            return;
        }
        if (length < 200)
        {
            ShowProblem("Esse som é curto demais.");
            return;
        }
        _quiet = true;
        try
        {
            _soundPath = path;
            _soundFollowsVideo = followVideo;
            var max = Limits.MaxAudioSeconds * 1000;
            SoundStartSlider.Maximum = Math.Max(0, length - 200);
            SoundLengthSlider.Minimum = Math.Min(500, length);
            SoundLengthSlider.Maximum = Math.Max(SoundLengthSlider.Minimum, Math.Min(max, length));
            SoundDelaySlider.Value = 0;
            if (followVideo) FollowVideo();
            else
            {
                SoundStartSlider.Value = 0;
                SoundLengthSlider.Value = SoundLengthSlider.Maximum;
            }
            // O som do vídeo acompanha o trecho escolhido: os controles do som ficam só para ajustar o atraso.
            SoundStartSlider.IsEnabled = !followVideo;
            SoundLengthSlider.IsEnabled = !followVideo && SoundLengthSlider.Maximum > SoundLengthSlider.Minimum;
            SoundOptions.Visibility = Visibility.Visible;
            RemoveSoundButton.Visibility = Visibility.Visible;
            SoundName.Text = followVideo
                ? "Som do vídeo, do mesmo trecho da animação."
                : $"{Path.GetFileName(path)} · {Seconds(length)}" + (length > max ? $" (vai no máximo {Seconds(max)})" : string.Empty);
        }
        finally { _quiet = false; }
        UpdateLabels();
        _debounce.Stop();
        Rebuild();
    }

    /// <summary>O som do vídeo usa o mesmo trecho da animação.</summary>
    private void FollowVideo()
    {
        SoundStartSlider.Value = Math.Min(SoundStartSlider.Maximum, StartSlider.Value);
        SoundLengthSlider.Value = Math.Clamp(DurationSlider.Value, SoundLengthSlider.Minimum, SoundLengthSlider.Maximum);
    }

    // ───────────────────────── Montar ─────────────────────────

    private async void Rebuild()
    {
        if (_editor is not { } editor) return;
        _build?.Cancel();
        var build = _build = new CancellationTokenSource();
        var version = ++_version;
        var options = CurrentOptions();
        BuildProgress.Visibility = Visibility.Visible;
        ResultText.Text = "Montando a figurinha…";
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        ResultDetail.Text = string.Empty;
        SaveButton.IsEnabled = false;
        SendButton.IsEnabled = false;
        try
        {
            var result = await editor.BuildAsync(options, Limits.MaxKb * 1024, build.Token);
            if (version != _version) return;
            _result = result;
            ShowResult(result, options, editor);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException)
        {
            if (version == _version) ShowProblem(exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warn($"Figurinha não foi montada: {exception}");
            if (version == _version) ShowProblem("Não deu para montar a figurinha com esse arquivo.");
        }
        finally
        {
            if (version == _version) BuildProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowResult(StickerBuildResult result, StickerEditOptions options, StickerEditor editor)
    {
        // O recorte mostra o começo do trecho escolhido.
        if (editor.Source.Animated && options.StartMs != _shownStart && editor.FirstFrame is { } first)
        {
            _shownStart = options.StartMs;
            Crop.Source = StickerImaging.ToBitmap(first);
        }
        AppServices.Stickers.StopSound();
        if (_resultItem is not null) _resultItem.PropertyChanged -= OnResultItemChanged;
        try { _resultItem = AppServices.Stickers.PreviewItem(result.Data, NameBox.Text); }
        catch (InvalidDataException exception)
        {
            ShowProblem(exception.Message);
            return;
        }
        _resultItem.PropertyChanged += OnResultItemChanged;
        ResultView.Item = _resultItem;
        ResultSoundButton.Visibility = _resultItem.HasSound ? Visibility.Visible : Visibility.Collapsed;
        ResultSoundGlyph.Text = _resultItem.SoundGlyph;
        ResultSoundButton.ToolTip = _resultItem.SoundHint;
        ResultText.Text = result.Summary;
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var notes = new List<string>();
        var wanted = StickerEditor.OutputSide(options.Crop.Width * (Crop.Source?.Width ?? 0), options.Crop.Height * (Crop.Source?.Height ?? 0), options.Side);
        if (Math.Max(result.Width, result.Height) < wanted - 2) notes.Add($"diminuiu para {Math.Max(result.Width, result.Height)} px");
        if (editor.Source.Animated && result.Frames > 1 && editor.SourceFrames > 0 && result.FramesPerSecond + 0.5 < options.Fps
            && result.Frames < editor.SourceFrames / 1.5)
            notes.Add($"ficou com {result.FramesPerSecond.ToString("0", PtBr)} quadros por segundo");
        if (!result.Lossless && result.Quality < 72) notes.Add($"a qualidade baixou para {result.Quality}");
        ResultDetail.Text = notes.Count > 0
            ? $"Para caber em {Limits.MaxKb} KB, {string.Join(", ", notes)}. Um trecho mais curto ou um tamanho menor ficam com mais qualidade."
            : _resultItem.HasSound ? "Toque o som na prévia para conferir se está junto da animação." : string.Empty;
        ResultDetail.SetResourceReference(TextBlock.ForegroundProperty, notes.Count > 0 ? "Amber" : "TextSubtle");
        SaveButton.IsEnabled = true;
        SendButton.IsEnabled = true;
    }

    private void ShowProblem(string message)
    {
        ResultText.Text = message;
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "Amber");
        ResultDetail.Text = string.Empty;
        BuildProgress.Visibility = Visibility.Collapsed;
        var ready = _result is not null && _resultItem is not null;
        SaveButton.IsEnabled = false;
        SendButton.IsEnabled = false;
        if (!ready) ResultView.Item = null;
    }

    private void OnResultItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not StickerItem item || item != _resultItem) return;
        ResultSoundGlyph.Text = item.SoundGlyph;
        ResultSoundButton.ToolTip = item.SoundHint;
    }

    private void ResultSound_Click(object sender, RoutedEventArgs e)
    {
        if (_resultItem is { } item) AppServices.Stickers.ToggleSound(item);
    }

    // ───────────────────────── Pacote ─────────────────────────

    private void FillPacks(Guid? selected)
    {
        _quiet = true;
        try
        {
            PackCombo.Items.Clear();
            var packs = AppServices.Stickers.Library.Packs;
            foreach (var pack in packs) PackCombo.Items.Add(new ComboBoxItem { Content = pack.Name, Tag = pack.Id });
            PackCombo.Items.Add(new ComboBoxItem { Content = NewPackChoice, Tag = null });
            var index = packs.ToList().FindIndex(p => p.Id == (selected ?? _lastPack));
            if (index < 0) index = packs.ToList().FindIndex(p => !p.Imported);
            PackCombo.SelectedIndex = packs.Count == 0 ? -1 : Math.Max(0, index);
            PackCombo.ToolTip = packs.Count == 0 ? "Sem pacote ainda: a figurinha vai para \"Minhas figurinhas\"." : null;
        }
        finally { _quiet = false; }
    }

    private void PackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_quiet || PackCombo.SelectedItem is not ComboBoxItem { Tag: null }) return;
        // "Novo pacote…"
        var name = NameDialog.Ask(this, "Novo pacote de figurinhas", "Dê um nome para o pacote. Dá para mudar depois e mandar o pacote inteiro para alguém.",
            null, "ex.: Memes da call", StickerLimits.MaxPackNameLength, "Criar pacote");
        var created = name is null ? null : AppServices.Stickers.CreatePack(name);
        FillPacks(created?.Id ?? _lastPack);
    }

    private Guid? SelectedPackId() => PackCombo.SelectedItem is ComboBoxItem { Tag: Guid id } ? id : null;

    // ───────────────────────── Guardar ─────────────────────────

    private static List<string> Tags(string text)
        => text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>
    /// Guarda na biblioteca (no pacote escolhido; sem pacote, no "Minhas figurinhas"), com o nome e as etiquetas de agora.
    /// Se a pessoa mudou alguma coisa depois de guardar (o envio não deu), a versão de antes sai do pacote em que entrou.
    /// </summary>
    private StickerInfo? SaveToLibrary()
    {
        if (_result is not { } result) return null;
        var stickers = AppServices.Stickers;
        var library = stickers.Library;
        var packId = SelectedPackId() ?? stickers.DefaultPack()?.Id;
        var id = RoomBlob.IdOf(result.Data);
        var alreadyInPack = packId is { } wanted && library.InPack(wanted).Any(s => s.Id == id);
        var info = library.Add(result.Data, NameBox.Text, Tags(TagsBox.Text), packId, mine: true);
        if (info is null)
        {
            ShowProblem(packId is null
                ? "Não deu para guardar a figurinha (a biblioteca está cheia ou a pasta não deixa gravar)."
                : $"O pacote já tem {StickerLimits.MaxStickersPerPack} figurinhas. Escolha outro pacote ou crie um novo.");
            return null;
        }
        var same = Saved is { } previous && previous.Id == info.Id && _savedPack == packId;
        if (!same && Saved is { } old && _savedIntoPack && _savedPack is { } oldPack) library.RemoveFromPack(oldPack, old.Id);
        _savedIntoPack = same ? _savedIntoPack : !alreadyInPack && packId is not null;
        _savedPack = packId;
        Saved = info;
        return info;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (SaveToLibrary() is null) return;
        DialogResult = true;
    }

    private void SaveAndSend_Click(object sender, RoutedEventArgs e)
    {
        if (_send is null || SaveToLibrary() is not { } info) return;
        var problem = _send(info);
        if (problem is not null)
        {
            ShowProblem($"A figurinha foi guardada, mas não foi mandada: {problem}");
            SaveButton.IsEnabled = true;
            SendButton.IsEnabled = true;
            return;
        }
        Sent = true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = Saved is not null;

    /// <summary>A figurinha está montada com as escolhas de agora (nada esperando nem montando).</summary>
    internal bool HasResult => _result is not null && !_debounce.IsEnabled && BuildProgress.Visibility != Visibility.Visible;

    /// <summary>Capturas do CI: o nome, as etiquetas e tirar o fundo ligado (a bola fica sem o céu atrás).</summary>
    internal void ShowDemoOptions()
    {
        NameBox.Text = "bola quicando";
        TagsBox.Text = "jogo, bola";
        BackgroundToggle.IsChecked = true;
        Option_Changed(BackgroundToggle, new RoutedEventArgs());
    }
}
