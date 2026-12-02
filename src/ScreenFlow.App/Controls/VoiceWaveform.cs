using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenFlow.App.Controls;

/// <summary>
/// (1.5.0) A onda de uma mensagem de voz, como a do WhatsApp: barras arredondadas, a parte já tocada na cor de destaque.
/// Clicar ou arrastar pula para o ponto (<see cref="SeekRequested"/>, de 0 a 1). Também desenha a onda ao vivo enquanto
/// grava (<see cref="Live"/>: as barras mais novas entram pela direita).
/// </summary>
public sealed class VoiceWaveform : FrameworkElement
{
    public static readonly DependencyProperty LevelsProperty = DependencyProperty.Register(nameof(Levels), typeof(IReadOnlyList<byte>), typeof(VoiceWaveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(nameof(Progress), typeof(double), typeof(VoiceWaveform),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PlayedBrushProperty = DependencyProperty.Register(nameof(PlayedBrush), typeof(Brush), typeof(VoiceWaveform),
        new FrameworkPropertyMetadata(Brushes.MediumPurple, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RestBrushProperty = DependencyProperty.Register(nameof(RestBrush), typeof(Brush), typeof(VoiceWaveform),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LiveProperty = DependencyProperty.Register(nameof(Live), typeof(bool), typeof(VoiceWaveform),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Pediu para pular para um ponto: <c>NewValue</c> de 0 a 1 (o DataContext diz de qual mensagem).</summary>
    public static readonly RoutedEvent SeekRequestedEvent = EventManager.RegisterRoutedEvent(nameof(SeekRequested), RoutingStrategy.Bubble,
        typeof(RoutedPropertyChangedEventHandler<double>), typeof(VoiceWaveform));

    private const double BarWidth = 3;
    private const double Gap = 2;
    private bool _dragging;

    public VoiceWaveform()
    {
        Height = 30;
        MinWidth = 60;
        Cursor = Cursors.Hand;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    /// <summary>As alturas das barras (0 a 255).</summary>
    public IReadOnlyList<byte>? Levels
    {
        get => (IReadOnlyList<byte>?)GetValue(LevelsProperty);
        set => SetValue(LevelsProperty, value);
    }

    /// <summary>Quanto já tocou, de 0 a 1.</summary>
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public Brush PlayedBrush
    {
        get => (Brush)GetValue(PlayedBrushProperty);
        set => SetValue(PlayedBrushProperty, value);
    }

    public Brush RestBrush
    {
        get => (Brush)GetValue(RestBrushProperty);
        set => SetValue(RestBrushProperty, value);
    }

    /// <summary>Gravando: as barras mais novas à direita, sem clique para pular.</summary>
    public bool Live
    {
        get => (bool)GetValue(LiveProperty);
        set => SetValue(LiveProperty, value);
    }

    public event RoutedPropertyChangedEventHandler<double> SeekRequested
    {
        add => AddHandler(SeekRequestedEvent, value);
        remove => RemoveHandler(SeekRequestedEvent, value);
    }

    /// <summary>Quantas barras cabem na largura de agora (a onda ao vivo pede esse tanto).</summary>
    public int Capacity => Math.Max(1, (int)((ActualWidth + Gap) / (BarWidth + Gap)));

    /// <summary>A largura que a onda pede quando tem espaço (com menos espaço, ela encolhe junto).</summary>
    public double PreferredWidth { get; set; } = 236;

    protected override Size MeasureOverride(Size availableSize)
        => new(double.IsInfinity(availableSize.Width) ? PreferredWidth : Math.Max(0, Math.Min(availableSize.Width, PreferredWidth)), 0);

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        // Uma área transparente inteira: o clique funciona entre as barras também.
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        var levels = Levels;
        if (levels is null || levels.Count == 0 || width <= 0 || height <= 0) return;
        var capacity = Capacity;
        var bars = Math.Min(levels.Count, capacity);
        var played = Math.Clamp(Progress, 0, 1);
        var step = Live ? BarWidth + Gap : (width + Gap) / bars;
        var barWidth = Math.Min(BarWidth, Math.Max(1.5, step - Gap));
        var start = Live ? width - bars * step + Gap : 0;
        for (var i = 0; i < bars; i++)
        {
            // Sem ao vivo, as barras pedidas vêm da onda inteira esticada (ou encolhida) para a largura.
            var level = Live ? levels[levels.Count - bars + i] : levels[Math.Min(levels.Count - 1, (int)((long)i * levels.Count / bars))];
            var barHeight = Math.Max(3, level / 255.0 * height);
            var x = start + i * step;
            var y = (height - barHeight) / 2;
            var brush = !Live && (i + 0.5) / bars <= played ? PlayedBrush : RestBrush;
            context.DrawRoundedRectangle(brush, null, new Rect(x, y, barWidth, barHeight), barWidth / 2, barWidth / 2);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Live || Levels is not { Count: > 0 }) return;
        _dragging = CaptureMouse();
        Seek(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging && e.LeftButton == MouseButtonState.Pressed) Seek(e.GetPosition(this).X);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Seek(double x)
    {
        var fraction = Math.Clamp(x / Math.Max(1, ActualWidth), 0, 1);
        var old = Progress;
        // SetCurrentValue: a barra anda na hora sem desligar o Binding do Progress.
        SetCurrentValue(ProgressProperty, fraction);
        RaiseEvent(new RoutedPropertyChangedEventArgs<double>(old, fraction, SeekRequestedEvent));
    }
}
