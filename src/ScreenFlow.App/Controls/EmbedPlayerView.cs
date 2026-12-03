using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Controls;

/// <summary>
/// (1.6.4) O player embutido de um link (YouTube, Instagram, TikTok, Vimeo, Google Drive...), dentro do chat ou da janela
/// de player. Usa o Microsoft Edge WebView2 e carrega só o endereço oficial de "incorporar" que <see cref="EmbedLinks"/>
/// montou, depois do clique de quem quer assistir.
/// <para>
/// O embed vai dentro de uma página local mínima servida por um nome de site virtual (<see cref="HostName"/>, https): o
/// YouTube recusa o embed sem um site de origem (erro 153), e abrir o endereço de incorporar direto não manda nenhum.
/// Só essa página pode ser aberta na janela principal; pedidos de nova janela vão para o navegador padrão (só https), e
/// câmera, microfone, localização e downloads são negados.
/// </para>
/// <para>
/// O WebView2 é uma janela do Windows por cima do WPF: ao rolar o chat, o player some enquanto não está inteiro à vista
/// (o som continua) e volta quando você rola de volta.
/// </para>
/// </summary>
public sealed class EmbedPlayerView : UserControl
{
    /// <summary>Nome do site virtual que serve a página do player (https; não existe na internet).</summary>
    public const string HostName = "screenflow-player.example";

    public static readonly DependencyProperty InfoProperty = DependencyProperty.Register(
        nameof(Info), typeof(EmbedInfo), typeof(EmbedPlayerView), new PropertyMetadata(null, (d, _) => ((EmbedPlayerView)d).OnInfoChanged()));

    private static string? _hostFolder;

    private readonly Grid _root = new() { Background = System.Windows.Media.Brushes.Black };
    private readonly TextBlock _status;
    private readonly DispatcherTimer _disposeTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private WebView2? _web;
    private string? _pageFile;
    private ScrollViewer? _scroll;
    private bool _starting;

    public EmbedPlayerView()
    {
        _status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(16),
            FontSize = 13,
            Foreground = System.Windows.Media.Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Text = "Abrindo o player…",
            IsHitTestVisible = false,
        };
        _root.Children.Add(_status);
        Content = _root;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => { if (!IsVisible) Stop(); };
        _disposeTimer.Tick += (_, _) =>
        {
            _disposeTimer.Stop();
            if (!IsLoaded) DisposeWeb();
        };
    }

    public EmbedInfo? Info
    {
        get => (EmbedInfo?)GetValue(InfoProperty);
        set => SetValue(InfoProperty, value);
    }

    private void OnInfoChanged()
    {
        if (IsLoaded) _ = StartAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _disposeTimer.Stop();
        _scroll = FindScroll();
        if (_scroll is not null) _scroll.ScrollChanged += OnScrollChanged;
        _ = StartAsync();
        UpdateVisibility();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_scroll is not null) _scroll.ScrollChanged -= OnScrollChanged;
        _scroll = null;
        Stop();
        _disposeTimer.Stop();
        _disposeTimer.Start();
    }

    private ScrollViewer? FindScroll()
    {
        DependencyObject? parent = this;
        while ((parent = System.Windows.Media.VisualTreeHelper.GetParent(parent)) is not null)
            if (parent is ScrollViewer viewer) return viewer;
        return null;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateVisibility();

    /// <summary>O player só aparece inteiro dentro da área rolável (a janela do WebView2 não é cortada pelo WPF).</summary>
    private void UpdateVisibility()
    {
        if (_web is null) return;
        var fits = true;
        if (_scroll is { IsLoaded: true } scroll && IsLoaded)
        {
            try
            {
                var bounds = TransformToAncestor(scroll).TransformBounds(new Rect(0, 0, ActualWidth, ActualHeight));
                fits = bounds.Top >= -0.5 && bounds.Bottom <= scroll.ViewportHeight + 0.5 && bounds.Left >= -0.5 && bounds.Right <= scroll.ViewportWidth + 0.5;
            }
            catch (InvalidOperationException) { fits = false; }
        }
        _web.Visibility = fits ? Visibility.Visible : Visibility.Hidden;
    }

    private static string HostFolder()
    {
        if (_hostFolder is { } known && Directory.Exists(known)) return known;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenFlow", "webview2", "host");
        Directory.CreateDirectory(folder);
        // Páginas de execuções anteriores (uma por player aberto) não servem mais.
        foreach (var old in Directory.EnumerateFiles(folder, "player-*.html"))
        {
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return _hostFolder = folder;
    }

    private async Task StartAsync()
    {
        if (_starting || Info is not { } info || !IsLoaded) return;
        _starting = true;
        try
        {
            if (_web is null) await CreateWebAsync();
            if (_web?.CoreWebView2 is null) return;
            Navigate(info);
        }
        catch (Exception exception) when (exception is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"O player embutido não abriu: {exception.Message}");
            DisposeWeb();
            ShowProblem(exception is WebView2RuntimeNotFoundException
                ? "Para assistir aqui, o Windows precisa do Microsoft Edge WebView2, que não está instalado. Use \"Abrir no navegador\"."
                : "Não deu para abrir o player aqui dentro. Use \"Abrir no navegador\".");
        }
        finally { _starting = false; }
    }

    private async Task CreateWebAsync()
    {
        var web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Black, Visibility = Visibility.Hidden };
        _root.Children.Insert(0, web);
        _web = web;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenFlow", "webview2");
        Directory.CreateDirectory(folder);
        var environment = await CoreWebView2Environment.CreateAsync(null, folder);
        await web.EnsureCoreWebView2Async(environment);
        var core = web.CoreWebView2;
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
        core.SetVirtualHostNameToFolderMapping(HostName, HostFolder(), CoreWebView2HostResourceAccessKind.Allow);
        core.NavigationStarting += (_, e) =>
        {
            // Na janela principal só a página local do player (ou a página em branco ao parar).
            if (!IsOwnPage(e.Uri)) e.Cancel = true;
        };
        // Qualquer link que tente abrir outra janela vai para o navegador padrão (só https) e nunca aqui dentro.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) && target.Scheme == Uri.UriSchemeHttps) LinkText.Open(target);
        };
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess) { _status.Visibility = Visibility.Collapsed; UpdateVisibility(); }
            else ShowProblem("Não deu para carregar o player. Confira a internet ou abra no navegador.");
        };
        core.ProcessFailed += (_, _) => ShowProblem("O player parou de responder. Feche e abra de novo, ou abra no navegador.");
        UpdateVisibility();
    }

    private bool IsOwnPage(string? address) =>
        address is not null && (address.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith($"https://{HostName}/player-", StringComparison.OrdinalIgnoreCase));

    private void Navigate(EmbedInfo info)
    {
        _status.Text = "Abrindo o player…";
        _status.Visibility = Visibility.Visible;
        var name = $"player-{Guid.NewGuid():N}.html";
        File.WriteAllText(Path.Combine(HostFolder(), name), EmbedLinks.BuildHostPage(info));
        DeletePage();
        _pageFile = Path.Combine(HostFolder(), name);
        _web!.CoreWebView2.Navigate($"https://{HostName}/{name}");
    }

    private void DeletePage()
    {
        if (_pageFile is null) return;
        try { File.Delete(_pageFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        _pageFile = null;
    }

    private void ShowProblem(string text)
    {
        _status.Text = text;
        _status.Visibility = Visibility.Visible;
    }

    /// <summary>Para o vídeo e o som (volta à página em branco).</summary>
    public void Stop()
    {
        try { _web?.CoreWebView2?.Navigate("about:blank"); } catch (Exception exception) when (exception is InvalidOperationException or COMException or ObjectDisposedException) { }
    }

    private void DisposeWeb()
    {
        if (_web is { } web)
        {
            _web = null;
            _root.Children.Remove(web);
            try { web.Dispose(); } catch (Exception exception) when (exception is InvalidOperationException or COMException or ObjectDisposedException) { }
        }
        DeletePage();
    }
}
