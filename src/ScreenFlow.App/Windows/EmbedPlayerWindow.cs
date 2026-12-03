using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using ScreenFlow.App.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.6.3) O player embutido de um link do chat (YouTube, Instagram, TikTok, Vimeo, Google Drive...). Abre uma janela do
/// ScreenFlow com o Microsoft Edge WebView2 e carrega só o endereço oficial de "incorporar" que <see cref="EmbedLinks"/>
/// montou, depois do clique de quem quer assistir. A janela só navega para os sites da lista daquele player, recusa pedidos
/// de câmera/microfone/localização/downloads e abre qualquer outro link no navegador padrão. Uma janela por vez.
/// </summary>
public sealed class EmbedPlayerWindow : Window
{
    private static EmbedPlayerWindow? _current;
    private readonly WebView2 _web = new() { DefaultBackgroundColor = System.Drawing.Color.Black };
    private readonly TextBlock _status;
    private readonly TextBlock _title;
    private readonly Button _external;
    private EmbedInfo _info;
    private bool _initialized;

    private EmbedPlayerWindow(EmbedInfo info)
    {
        _info = info;
        Width = 960;
        Height = 620;
        MinWidth = 420;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UseLayoutRounding = true;
        if (AppServices.Settings.Current.SingleWindow) ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "VideoBackground");
        SetResourceReference(ForegroundProperty, "VideoText");
        SetResourceReference(FontFamilyProperty, "FontUi");
        try { Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/screenflow.ico")); } catch (Exception) { }

        _title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0, 8, 0) };
        _external = new Button { Content = "Abrir no navegador", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8), Cursor = Cursors.Hand };
        _external.Click += (_, _) => LinkText.Open(_info.Source);
        var bar = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_external, Dock.Right);
        bar.Children.Add(_external);
        bar.Children.Add(_title);

        _status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 460,
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Text = "Abrindo o player…",
            IsHitTestVisible = false,
        };

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bar, 0);
        var body = new Grid();
        body.Children.Add(_web);
        body.Children.Add(_status);
        Grid.SetRow(body, 1);
        content.Children.Add(bar);
        content.Children.Add(body);
        Content = content;
        ApplyTitle();

        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, this)) _current = null;
            try { _web.Dispose(); } catch (Exception) { }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && WindowState == WindowState.Maximized && WindowStyle == WindowStyle.None) ExitFullScreen(); };
    }

    /// <summary>Abre (ou troca, se já houver uma aberta) o player desse link.</summary>
    public static void Show(Window? owner, EmbedInfo info)
    {
        if (_current is { } open)
        {
            open.Load(info);
            open.Activate();
            return;
        }
        var window = new EmbedPlayerWindow(info);
        if (owner is { IsLoaded: true }) window.Owner = owner;
        _current = window;
        window.Show();
    }

    private void ApplyTitle()
    {
        Title = $"{_info.Title} — ScreenFlow";
        _title.Text = _info.Title;
    }

    private void Load(EmbedInfo info)
    {
        _info = info;
        ApplyTitle();
        if (!_initialized) return;
        Navigate();
    }

    private async Task StartAsync()
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenFlow", "webview2");
            Directory.CreateDirectory(folder);
            var environment = await CoreWebView2Environment.CreateAsync(null, folder);
            await _web.EnsureCoreWebView2Async(environment);
            var core = _web.CoreWebView2;
            var settings = core.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsWebMessageEnabled = false;
            settings.IsZoomControlEnabled = false;
            core.NavigationStarting += (_, e) =>
            {
                if (!EmbedLinks.IsAllowedNavigation(_info, e.Uri)) e.Cancel = true;
            };
            // Qualquer link que tente abrir outra janela vai para o navegador padrão (só http/https) e nunca aqui dentro.
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) && target.Scheme == Uri.UriSchemeHttps) LinkText.Open(target);
            };
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.ContainsFullScreenElementChanged += (_, _) => SetFullScreen(core.ContainsFullScreenElement);
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) _status.Visibility = Visibility.Collapsed;
                else ShowProblem("Não deu para carregar o player. Confira a internet ou abra no navegador.");
            };
            core.ProcessFailed += (_, _) => ShowProblem("O player parou de responder. Feche e abra de novo, ou abra no navegador.");
            _initialized = true;
            Navigate();
        }
        catch (Exception exception) when (exception is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"O player embutido não abriu: {exception.Message}");
            ShowProblem(exception is WebView2RuntimeNotFoundException
                ? "Para assistir aqui, o Windows precisa do Microsoft Edge WebView2, que não está instalado. Use \"Abrir no navegador\"."
                : "Não deu para abrir o player aqui dentro. Use \"Abrir no navegador\".");
        }
    }

    private void Navigate()
    {
        _status.Text = "Abrindo o player…";
        _status.Visibility = Visibility.Visible;
        try { _web.CoreWebView2.Navigate(_info.EmbedUrl.AbsoluteUri); }
        catch (Exception exception) when (exception is InvalidOperationException or COMException or ArgumentException)
        {
            Log.Warn($"O player embutido não navegou: {exception.Message}");
            ShowProblem("Não deu para abrir o player aqui dentro. Use \"Abrir no navegador\".");
        }
    }

    private void ShowProblem(string text)
    {
        _status.Text = text;
        _status.Visibility = Visibility.Visible;
    }

    private void SetFullScreen(bool on)
    {
        if (on)
        {
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else ExitFullScreen();
    }

    private void ExitFullScreen()
    {
        WindowStyle = WindowStyle.SingleBorderWindow;
        WindowState = WindowState.Normal;
    }
}
