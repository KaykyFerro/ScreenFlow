using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;

namespace ScreenFlow.App.Controls;

/// <summary>
/// (1.5.0) Mostra uma figurinha, parada ou animada, sem mudar a proporção. Os quadros abrem uma vez (fora da thread da
/// interface) e são divididos entre todas as mensagens com a mesma figurinha. A animação só anda enquanto a figurinha
/// aparece de verdade (dentro da parte visível da conversa, com a janela aberta): fora disso fica parada, sem gastar nada.
/// Com "Animar as figurinhas" desligado nas Configurações, anima só com o mouse em cima ou enquanto o som dela toca.
/// </summary>
public sealed class StickerView : FrameworkElement
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(nameof(Item), typeof(StickerItem), typeof(StickerView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure,
            (d, e) => ((StickerView)d).OnItemChanged(e.OldValue as StickerItem, e.NewValue as StickerItem)));

    /// <summary>Anima sempre, sem olhar a configuração (a prévia do criador, a do painel e a da caixa de escrever).</summary>
    public static readonly DependencyProperty AlwaysAnimateProperty = DependencyProperty.Register(nameof(AlwaysAnimate), typeof(bool), typeof(StickerView),
        new FrameworkPropertyMetadata(false, (d, _) => ((StickerView)d).UpdateClock()));

    /// <summary>De quanto em quanto tempo confere se cada figurinha animada ainda aparece na tela.</summary>
    private static readonly TimeSpan VisibilityCheck = TimeSpan.FromMilliseconds(250);
    private static readonly int[] Sides = [96, 128, 192, 256, 384, 512];

    /// <summary>As que estão na tela agora (para a configuração de animar valer na hora).</summary>
    private static readonly HashSet<StickerView> Shown = [];

    /// <summary>As que estão animando (um relógio só para todas).</summary>
    private static readonly HashSet<StickerView> Running = [];

    private static DispatcherTimer? _clock;
    private static long _lastCheck;

    private StickerItem? _item;
    private StickerFrames? _frames;
    private int _frame;
    private bool _onScreen = true;
    private long _hoverStart;
    private int _asked;

    public StickerView()
    {
        Focusable = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateClock();
    }

    public StickerItem? Item
    {
        get => (StickerItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public bool AlwaysAnimate
    {
        get => (bool)GetValue(AlwaysAnimateProperty);
        set => SetValue(AlwaysAnimateProperty, value);
    }

    /// <summary>A configuração "Animar as figurinhas" mudou: vale na hora para as que estão na tela.</summary>
    public static void SettingsChanged()
    {
        foreach (var view in Shown.ToArray()) view.UpdateClock();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Shown.Add(this);
        Attach(Item);
        Load();
        UpdateClock();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Shown.Remove(this);
        Running.Remove(this);
        Attach(null);
    }

    private void OnItemChanged(StickerItem? old, StickerItem? item)
    {
        _ = old;
        _frames = item?.Frames;
        _frame = 0;
        _asked = 0;
        if (IsLoaded) Attach(item);
        Load();
        UpdateClock();
    }

    /// <summary>Acompanha a figurinha só enquanto está na tela (a mensagem dura mais que a linha da conversa).</summary>
    private void Attach(StickerItem? item)
    {
        if (ReferenceEquals(_item, item)) return;
        if (_item is not null) _item.PropertyChanged -= OnItemPropertyChanged;
        _item = item;
        if (item is not null) item.PropertyChanged += OnItemPropertyChanged;
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != Item) return;
        switch (e.PropertyName)
        {
            case nameof(StickerItem.State):
                Load();
                InvalidateVisual();
                break;
            case nameof(StickerItem.Frames):
                Show(Item?.Frames);
                break;
            case nameof(StickerItem.IsPlaying):
                UpdateClock();
                Advance(Stopwatch.GetTimestamp(), check: false);
                break;
        }
    }

    // ───────────────────────── Quadros ─────────────────────────

    /// <summary>O tamanho em pixels para abrir: o da caixa na tela, com a escala do Windows, arredondado para cima.</summary>
    private int NeededSide(StickerItem item)
    {
        var width = double.IsNaN(Width) ? ActualWidth : Width;
        var height = double.IsNaN(Height) ? ActualHeight : Height;
        var box = Math.Max(width, height);
        if (box <= 0) box = Math.Max(item.DisplayWidth, item.DisplayHeight);
        var pixels = box * VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var side = Sides.FirstOrDefault(s => s >= pixels - 1, Sides[^1]);
        return Math.Min(side, Math.Max(item.Sticker.Width, item.Sticker.Height));
    }

    private async void Load()
    {
        if (Item is not { } item || !IsLoaded) return;
        if (item.State != StickerState.Ready) return;
        var side = NeededSide(item);
        if (item.Frames is { } frames && frames.Side >= side)
        {
            Show(frames);
            return;
        }
        if (_asked >= side) return;
        _asked = side;
        try
        {
            var loaded = await AppServices.Stickers.LoadAsync(item, side);
            if (Item == item && (item.Frames ?? loaded) is { } shown) Show(shown);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Debug($"Figurinha não abriu para mostrar: {exception.Message}");
        }
    }

    private void Show(StickerFrames? frames)
    {
        if (ReferenceEquals(frames, _frames)) return;
        _frames = frames;
        _frame = 0;
        Advance(Stopwatch.GetTimestamp(), check: false);
        InvalidateVisual();
        UpdateClock();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Item is not { } item) return new Size(0, 0);
        var width = item.DisplayWidth;
        var height = item.DisplayHeight;
        var scale = Math.Min(1, Math.Min(availableSize.Width / width, availableSize.Height / height));
        return new Size(width * scale, height * scale);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var size = RenderSize;
        // Transparente por inteiro: o mouse em cima (para animar e para o menu) vale na caixa toda.
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        if (Item is not { } item || _frames is not { Images.Count: > 0 } frames || size.Width <= 0 || size.Height <= 0) return;
        var image = frames.Images[Math.Clamp(_frame, 0, frames.Images.Count - 1)];
        var aspect = (double)item.Sticker.Width / Math.Max(1, item.Sticker.Height);
        var width = size.Width;
        var height = size.Height;
        if (width / height > aspect) width = height * aspect;
        else height = width / aspect;
        drawing.DrawImage(image, new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height));
    }

    // ───────────────────────── Animação ─────────────────────────

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _hoverStart = Stopwatch.GetTimestamp();
        UpdateClock();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateClock();
    }

    /// <summary>Anima sozinha (a configuração, a prévia ou o som tocando), sem precisar do mouse.</summary>
    private bool AnimatesByItself => AlwaysAnimate || Item?.IsPlaying == true || AppServices.Stickers.Animate;

    private bool WantsClock => IsLoaded && IsVisible && _frames is { IsAnimated: true } && Item is not null && (AnimatesByItself || IsMouseOver);

    private void UpdateClock()
    {
        if (WantsClock)
        {
            if (Running.Add(this))
            {
                _onScreen = OnScreen();
                StartClock();
            }
            return;
        }
        Running.Remove(this);
        // Parada: volta para o primeiro quadro (o que aparece no painel e nas miniaturas).
        if (_frame != 0)
        {
            _frame = 0;
            InvalidateVisual();
        }
    }

    private void StartClock()
    {
        if (_clock is null)
        {
            _clock = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(15) };
            _clock.Tick += (_, _) => Tick();
        }
        if (!_clock.IsEnabled) _clock.Start();
    }

    private static void Tick()
    {
        if (Running.Count == 0)
        {
            _clock?.Stop();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var check = Stopwatch.GetElapsedTime(_lastCheck, now) >= VisibilityCheck;
        if (check) _lastCheck = now;
        foreach (var view in Running.ToArray()) view.Advance(now, check);
    }

    private void Advance(long now, bool check)
    {
        if (check) _onScreen = OnScreen();
        if (!_onScreen || _frames is not { IsAnimated: true } frames || Item is not { } item) return;
        int frame;
        if (!AnimatesByItself && !IsMouseOver) frame = 0;
        else
        {
            var start = AnimatesByItself ? item.Epoch : _hoverStart;
            frame = Sticker.FrameAt(frames.Delays, frames.Loops, (long)Stopwatch.GetElapsedTime(start, now).TotalMilliseconds);
        }
        if (frame == _frame) return;
        _frame = frame;
        InvalidateVisual();
    }

    /// <summary>Aparece de verdade: visível, com a janela aberta e dentro da parte visível da rolagem em que está.</summary>
    private bool OnScreen()
    {
        if (!IsVisible || PresentationSource.FromVisual(this) is null) return false;
        if (Window.GetWindow(this) is { } window && (window.WindowState == WindowState.Minimized || !window.IsVisible)) return false;
        FrameworkElement? viewport = null;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer scroll)
            {
                viewport = scroll;
                break;
            }
            if (parent is FrameworkElement element) viewport = element;
        }
        if (viewport is null) return true;
        try
        {
            var bounds = TransformToAncestor(viewport).TransformBounds(new Rect(RenderSize));
            return bounds.IntersectsWith(new Rect(viewport.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
