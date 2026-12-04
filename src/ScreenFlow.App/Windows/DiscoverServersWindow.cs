using System.Windows;
using System.Windows.Controls;
using ScreenFlow.App.Services;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.7.0) "Descobrir servidores": os servidores públicos que alguém na mesma rede (Radmin, Tailscale ou rede local) está
/// anunciando. Pedir para entrar manda um pedido ao dono, que responde com o convite cifrado só para você.
/// </summary>
public static class DiscoverServersWindow
{
    public static void Show(Window? owner)
    {
        var service = AppServices.PublicServers;
        var host = new StackPanel();
        var scroll = new ScrollViewer { Content = host, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
        var status = new TextBlock { Style = (Style)Application.Current.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel();
        panel.Children.Add(scroll);
        panel.Children.Add(status);

        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileCyan", "Descobrir servidores",
            "Servidores que o dono deixou públicos na sua rede (Radmin, Tailscale ou rede local). Entrar é pedir ao dono; ele responde sozinho, e só o ScreenFlow dele precisa estar aberto.",
            panel, "Fechar", string.Empty, null, out var close);
        window.Width = 560;
        close.Click += (_, _) => window.DialogResult = true;

        void Render()
        {
            host.Children.Clear();
            var list = service.Listings();
            if (list.Count == 0)
            {
                host.Children.Add(new TextBlock
                {
                    Text = "Nenhum servidor público por aqui ainda. A lista se atualiza sozinha a cada poucos segundos.",
                    Style = (Style)Application.Current.FindResource("Muted"), TextWrapping = TextWrapping.Wrap,
                });
                return;
            }
            foreach (var item in list)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var button = new Button
                {
                    MinWidth = 110, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
                    Content = item.Joined ? "Você já está" : item.Requesting ? "Pedindo…" : "Pedir para entrar",
                    IsEnabled = !item.Joined && !item.Requesting,
                };
                if (!item.Joined && !item.Requesting) button.Style = (Style)Application.Current.FindResource("PrimaryButton");
                var key = item.Key;
                button.Click += (_, _) =>
                {
                    if (service.RequestJoin(key) is { } problem) status.Text = problem;
                    else status.Text = "Pedido enviado. Aguarde a resposta do dono (alguns segundos).";
                    Render();
                };
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
                var text = new StackPanel();
                text.Children.Add(new TextBlock { Text = item.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var people = item.Members == 1 ? "1 pessoa" : $"{item.Members} pessoas";
                text.Children.Add(new TextBlock { Text = $"{people} · {NetworkLabel(item.Source)}", Style = (Style)Application.Current.FindResource("Caption") });
                row.Children.Add(text);
                host.Children.Add(row);
            }
        }

        void OnChanged() => window.Dispatcher.BeginInvoke(Render);
        void OnResult(string message, bool ok)
        {
            window.Dispatcher.BeginInvoke(() =>
            {
                status.Text = message;
                if (ok) window.DialogResult = true;
            });
        }
        service.Changed += OnChanged;
        service.Result += OnResult;
        window.Closed += (_, _) =>
        {
            service.Changed -= OnChanged;
            service.Result -= OnResult;
        };
        Render();
        window.ShowDialog();
    }

    /// <summary>De qual rede o anúncio chegou (para a pessoa saber onde está o servidor).</summary>
    private static string NetworkLabel(string source)
    {
        var host = source.Contains(':') && System.Net.IPEndPoint.TryParse(source, out var endpoint) ? endpoint.Address.ToString() : source;
        if (!System.Net.IPAddress.TryParse(host, out var address)) return "na rede";
        if (ScreenFlow.Core.Network.TailscaleAddress.IsTailscale(address)) return "Tailscale";
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4 && bytes[0] == 26) return "Radmin VPN";
        return "rede local";
    }
}
