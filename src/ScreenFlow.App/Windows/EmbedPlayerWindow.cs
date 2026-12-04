using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Windows;

/// <summary>
/// O player de um link do chat numa janela própria (tela maior), aberto por "Abrir em janela" no mini player do chat.
/// Usa o mesmo <see cref="EmbedPlayerView"/> do chat. Uma janela por vez.
/// </summary>
public sealed class EmbedPlayerWindow : Window
{
    private static EmbedPlayerWindow? _current;
    private readonly EmbedPlayerView _view = new();
    private readonly TextBlock _title;
    private EmbedInfo _info;

    private EmbedPlayerWindow(EmbedInfo info)
    {
        _info = info;
        Width = 960;
        Height = 620;
        MinWidth = 420;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UseLayoutRounding = true;
        if (!AppServices.Settings.Current.PlayerInOwnWindow) ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "VideoBackground");
        SetResourceReference(ForegroundProperty, "VideoText");
        SetResourceReference(FontFamilyProperty, "FontUi");
        try { Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/screenflow.ico")); } catch (Exception) { }

        _title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 8, 0) };
        var external = new Button { Content = "Abrir no navegador", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8), Cursor = Cursors.Hand };
        external.Click += (_, _) => LinkText.Open(_info.Source);
        var bar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(external, Dock.Right);
        bar.Children.Add(external);
        bar.Children.Add(_title);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bar, 0);
        Grid.SetRow(_view, 1);
        content.Children.Add(bar);
        content.Children.Add(_view);
        Content = content;
        Apply();
        Closed += (_, _) => { if (ReferenceEquals(_current, this)) _current = null; };
    }

    /// <summary>Abre (ou troca, se já houver uma aberta) o player desse link.</summary>
    public static void Show(Window? owner, EmbedInfo info)
    {
        if (_current is { } open)
        {
            open._info = info;
            open.Apply();
            open.Activate();
            return;
        }
        var window = new EmbedPlayerWindow(info);
        if (owner is { IsLoaded: true }) window.Owner = owner;
        _current = window;
        window.Show();
    }

    private void Apply()
    {
        Title = $"{_info.Title} — ScreenFlow";
        _title.Text = _info.Title;
        _view.Info = _info;
    }
}
