using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Controls;

/// <summary>A bolinha de alguém: a foto do perfil, ou a inicial do nome sobre a cor dessa pessoa. O tamanho da letra vem de FontSize.</summary>
public sealed class AvatarView : Grid
{
    public static readonly DependencyProperty ColorsProperty = DependencyProperty.Register(
        nameof(Colors), typeof(AvatarColors), typeof(AvatarView), new PropertyMetadata(null, Changed));

    public static readonly DependencyProperty InitialProperty = DependencyProperty.Register(
        nameof(Initial), typeof(string), typeof(AvatarView), new PropertyMetadata(string.Empty, Changed));

    public static readonly DependencyProperty PhotoProperty = DependencyProperty.Register(
        nameof(Photo), typeof(ImageSource), typeof(AvatarView), new PropertyMetadata(null, Changed));

    /// <summary>(1.7.0) O status da pessoa: uma bolinha colorida no canto da foto. Null: sem bolinha.</summary>
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(UserStatus?), typeof(AvatarView), new PropertyMetadata(null, (d, _) => ((AvatarView)d).UpdateStatus()));

    private readonly Ellipse _circle = new();
    private readonly Ellipse _dot = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, StrokeThickness = 2.5 };
    private readonly TextBlock _initial = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        FontWeight = FontWeights.Bold,
    };
    private readonly Ellipse _photo = new() { Visibility = Visibility.Collapsed };
    private readonly ImageBrush _brush = new() { Stretch = Stretch.UniformToFill };

    public AvatarView()
    {
        _photo.Fill = _brush;
        RenderOptions.SetBitmapScalingMode(_photo, BitmapScalingMode.HighQuality);
        Children.Add(_circle);
        Children.Add(_initial);
        Children.Add(_photo);
        Children.Add(_dot);
        _dot.SetResourceReference(Shape.StrokeProperty, "Sidebar");
        SizeChanged += (_, _) => UpdateStatus();
    }

    public UserStatus? Status
    {
        get => (UserStatus?)GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    /// <summary>A cor de cada status (as mesmas da bolinha em qualquer lugar do app).</summary>
    public static string StatusBrushKey(UserStatus status) => status switch
    {
        UserStatus.Idle => "Warning",
        UserStatus.DoNotDisturb => "Danger",
        UserStatus.Invisible => "TextSubtle",
        _ => "Success",
    };

    private void UpdateStatus()
    {
        if (Status is not { } status)
        {
            _dot.Visibility = Visibility.Collapsed;
            return;
        }
        var size = Math.Clamp(Math.Max(ActualWidth, Width is double.NaN ? 0 : Width) * 0.36, 9, 16);
        _dot.Width = _dot.Height = size;
        _dot.Margin = new Thickness(0, 0, -size * 0.12, -size * 0.12);
        _dot.SetResourceReference(Shape.FillProperty, StatusBrushKey(status));
        _dot.Visibility = Visibility.Visible;
    }

    public AvatarColors? Colors
    {
        get => (AvatarColors?)GetValue(ColorsProperty);
        set => SetValue(ColorsProperty, value);
    }

    public string Initial
    {
        get => (string)GetValue(InitialProperty);
        set => SetValue(InitialProperty, value);
    }

    public ImageSource? Photo
    {
        get => (ImageSource?)GetValue(PhotoProperty);
        set => SetValue(PhotoProperty, value);
    }

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((AvatarView)d).Update();

    private void Update()
    {
        _circle.Fill = Colors?.Background;
        _initial.Foreground = Colors?.Foreground;
        _initial.Text = Initial;
        var photo = Photo;
        _brush.ImageSource = photo;
        _photo.Visibility = photo is null ? Visibility.Collapsed : Visibility.Visible;
        _initial.Visibility = photo is null ? Visibility.Visible : Visibility.Collapsed;
    }
}
