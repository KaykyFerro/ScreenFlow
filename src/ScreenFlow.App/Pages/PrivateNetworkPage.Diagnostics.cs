using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Platform.PrivateNetwork;

namespace ScreenFlow.App.Pages;

/// <summary>Diagnóstico da conexão e o passo a passo do modem (guias de <see cref="RouterGuides"/>, com os valores reais deste PC).</summary>
public partial class PrivateNetworkPage
{
    private ProbeResult? _probe;
    private bool _probing;
    private bool _guideListReady;

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        if (_probing) return;
        _probing = true;
        ProbeButton.IsEnabled = false;
        ProbeStatus.Visibility = Visibility.Visible;
        ProbeStatus.Text = "Medindo… (leva alguns segundos)";
        try
        {
            // A porta é a da rede aberta, ou a que o anfitrião tenta primeiro (a mesma que os passos do modem mostram).
            var port = _snapshot.Port != 0 ? _snapshot.Port : NetworkController.DefaultHostPort;
            _probe = await ConnectivityProbe.RunAsync(port, ServicePaths.ExePath, CancellationToken.None);
            ProbeStatus.Text = $"Medido às {_probe.At.ToLocalTime():HH:mm:ss}. Os endereços públicos aparecem mascarados.";
            ExportButton.IsEnabled = true;
            var observed = _probe.ObservedIpv4;
            UseObservedButton.IsEnabled = observed is not null && Connectivity.IsPublicIpv4(observed);
            UseObservedButton.ToolTip = UseObservedButton.IsEnabled ? null : "Só aparece quando o teste da conexão viu um IPv4 realmente público (em CGNAT não vale).";
            RenderProbe(_probe);
        }
        catch (Exception ex)
        {
            Log.Warn($"Rede privada: o diagnóstico falhou: {ex.Message}");
            ProbeStatus.Text = "Não foi possível medir agora. Confira se o PC está conectado à internet e tente de novo.";
        }
        finally
        {
            _probing = false;
            ProbeButton.IsEnabled = true;
        }
    }

    private void RenderProbe(ProbeResult result)
    {
        var report = result.Report;
        ProbeResultPanel.Children.Clear();
        ProbeResultPanel.Children.Add(Line($"IPv4 público visto de fora: {report.PublicIpv4Masked}", Body: true));
        ProbeResultPanel.Children.Add(Line(report.HostLikelyReachableFromInternet
            ? "Este PC provavelmente recebe conexões por IPv4 (porta confirmada ou endereço público direto)."
            : "Receber conexões de fora por IPv4 ainda não está comprovado.", Body: true, dot: report.HostLikelyReachableFromInternet ? Green : Amber));
        foreach (var evidence in report.Evidence)
            ProbeResultPanel.Children.Add(Line($"{evidence.Reason}  ({ConnectivityProbe.CertaintyText(evidence.Certainty)})", dot: evidence.Certainty == Certainty.High ? Green : evidence.Certainty == Certainty.Medium ? Amber : Gray));
        ProbeResultPanel.Children.Add(new TextBlock { Style = Res<Style>("Caption"), Text = "Próximas ações", Margin = new Thickness(0, 12, 0, 2) });
        foreach (var action in report.Actions.Count == 0 ? [NextAction.None] : report.Actions)
            ProbeResultPanel.Children.Add(Line("• " + ConnectivityProbe.ActionText(action), Body: true));

        GuidePanel.Visibility = Visibility.Visible;
        if (!_guideListReady)
        {
            _guideListReady = true;
            foreach (var guide in RouterGuides.BuiltIn) GuideChoice.Items.Add(new ComboBoxItem { Content = guide.Name, Tag = guide });
            GuideChoice.SelectedIndex = 0;
        }
        else RenderGuide();
    }

    /// <summary>Um diagnóstico de CGNAT fabricado (WAN do modem em 100.64.0.0/10), só para a captura de tela de exemplo.</summary>
    private static ProbeResult DemoProbe()
    {
        var report = Connectivity.Analyze(new ConnectivityInputs(
            [System.Net.IPAddress.Parse("192.168.1.20")], [], new System.Net.IPEndPoint(System.Net.IPAddress.Parse("100.72.1.9"), 50000), NatMapping.EndpointIndependent,
            new UpnpStatus(UpnpState.NotTried, System.Net.IPAddress.Parse("100.72.1.9"), 0, null), StunTried: true));
        var context = new GuideContext("192.168.1.1", "192.168.1.20", "255.255.255.0", NetworkController.DefaultHostPort, null, null, "00-11-22-33-44-55", null);
        return new ProbeResult(report, context, DateTimeOffset.Now);
    }

    private void Guide_Changed(object sender, SelectionChangedEventArgs e) => RenderGuide();

    private void RenderGuide()
    {
        if (_probe is null || GuideChoice.SelectedItem is not ComboBoxItem { Tag: RouterGuide guide }) return;
        GuideNotice.Text = guide.Notice;
        GuideSteps.Children.Clear();
        var steps = RouterGuides.StepsFor(guide, _probe.Report, _probe.Context);
        var number = 0;
        foreach (var step in steps) GuideSteps.Children.Add(StepCard(step, ++number));
    }

    private UIElement StepCard(GuideStep step, int number)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Style = Res<Style>("Heading"), FontSize = 15, TextWrapping = TextWrapping.Wrap, Text = $"{number}. {step.Title}" });
        if (LoadIllustration(step.Illustration) is { } image)
            stack.Children.Add(new Image { Source = image, MaxHeight = 190, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) });
        stack.Children.Add(new TextBlock { Style = Res<Style>("Body"), FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Text = step.Body, Margin = new Thickness(0, 10, 0, 0) });
        foreach (var value in step.Values) stack.Children.Add(ValueRow(value));
        if (!string.IsNullOrWhiteSpace(step.Why)) stack.Children.Add(Muted("Por quê: " + step.Why, 8));
        if (!string.IsNullOrWhiteSpace(step.Advanced))
        {
            var expander = new Expander { Header = "Detalhes avançados", Margin = new Thickness(0, 8, 0, 0), Content = Muted(step.Advanced, 6) };
            stack.Children.Add(expander);
        }
        return new Border { Style = Res<Style>("InsetCard"), Margin = new Thickness(0, 0, 0, 10), Child = stack };
    }

    private UIElement ValueRow(GuideValue value)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        if (value.Copyable)
        {
            var copy = new Button { Style = Res<Style>("GhostButton"), Content = "Copiar", MinHeight = 28, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(10, 0, 0, 0) };
            copy.Click += (_, _) => CopyText(value.Value, value.Label);
            DockPanel.SetDock(copy, Dock.Right);
            row.Children.Add(copy);
        }
        row.Children.Add(new TextBlock { Style = Res<Style>("Caption"), Text = value.Label + ":", Width = 190, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBox { Text = value.Value, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    private void CopyText(string text, string what)
    {
        try { Clipboard.SetText(text); ShowNotice($"{what} copiado."); }
        catch (Exception ex) { Log.Warn($"Rede privada: não foi possível copiar: {ex.Message}"); ShowNotice("Não foi possível copiar. Selecione o texto e copie com Ctrl+C."); }
    }

    /// <summary>As ilustrações vêm do próprio app (pack://), só pelo nome do guia: nada de caminho vindo de dados.</summary>
    private static BitmapImage? LoadIllustration(string? name)
    {
        if (string.IsNullOrEmpty(name) || !name.All(c => c is >= 'a' and <= 'z')) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/Assets/Guides/{name}.png", UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or UriFormatException or NotSupportedException)
        {
            Log.Warn($"Rede privada: ilustração \"{name}\" não encontrada.");
            return null;
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_probe is null) return;
        var guide = (GuideChoice.SelectedItem as ComboBoxItem)?.Tag as RouterGuide;
        var dialog = new SaveFileDialog { FileName = $"diagnostico-rede-privada-{DateTime.Now:yyyyMMdd-HHmm}.txt", Filter = "Texto (*.txt)|*.txt", Title = "Exportar diagnóstico" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, ConnectivityProbe.Export(_probe, guide?.Name, _reachable ? _snapshot : null), new UTF8Encoding(false));
            ShowNotice("Diagnóstico salvo. Os endereços públicos estão mascarados e não há senha nem chave nele.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice("Não foi possível salvar o arquivo: " + ex.Message);
        }
    }

    private UIElement Line(string text, bool Body = false, Brush? dot = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        if (dot is not null) row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = dot, Margin = new Thickness(0, 6, 8, 0), VerticalAlignment = VerticalAlignment.Top });
        row.Children.Add(new TextBlock { Style = Res<Style>(Body ? "Body" : "Muted"), FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Text = text });
        return row;
    }
}
