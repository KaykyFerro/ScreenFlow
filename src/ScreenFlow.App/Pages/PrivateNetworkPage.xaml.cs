using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Platform.PrivateNetwork;

namespace ScreenFlow.App.Pages;

/// <summary>
/// Rede privada: criar uma rede por convite ou entrar em uma. Tudo que a tela mostra vem do serviço do Windows
/// (<see cref="NetworkSnapshot"/>): o caminho da conexão só aparece como "direto" depois de um pacote autenticado chegar por ele.
/// Quando o serviço não está instalado, a tela só oferece ativá-lo (UAC) e explica o que isso muda.
/// </summary>
public partial class PrivateNetworkPage : UserControl, IShellPage
{
    private readonly MainWindow _shell;
    private readonly ControlClient _client = new(ControlPipe.Name, ControlPipe.VerifyServer);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _problem;
    private InstalledState _service = InstalledState.NotInstalled;
    private NetworkSnapshot _snapshot = NetworkSnapshot.Idle;
    private bool _reachable;
    private bool _polling;
    private bool _working;
    private string? _newInviteLink;
    private string _renderedKey = "";
    private bool _demo;

    public PrivateNetworkPage(MainWindow shell)
    {
        _shell = shell;
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshAsync();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { _timer.Start(); }
            else { _timer.Stop(); }
        };
    }

    public void OnShown()
    {
        _timer.Start();
        _ = RefreshAsync();
    }

    /// <summary>Um link de convite chegou (clique no link, outro ScreenFlow aberto): só preenche. Entrar é sempre um clique da pessoa.</summary>
    public void ReceiveInvite(string text)
    {
        InviteText.Text = text.Trim();
        ServiceNotice.Visibility = Visibility.Visible;
        ServiceNotice.Text = "Chegou um convite. Ative a rede privada (se ainda não estiver ativa), confira quem enviou e clique em Entrar para aceitar.";
    }

    /// <summary>
    /// Só para as capturas de tela do CI (<c>--capturas</c>, que usa dados de exemplo): mostra a tela com uma rede aberta de mentira e um
    /// diagnóstico de CGNAT montado a mão. Nada aqui fala com o serviço, e a tela para de atualizar para não apagar o exemplo.
    /// </summary>
    internal void ShowDemo()
    {
        _demo = true;
        _timer.Stop();
        _service = InstalledState.Running;
        _reachable = true;
        var now = DateTimeOffset.Now;
        _snapshot = new NetworkSnapshot(NetworkRole.Host, "Noite de jogos (exemplo)", "10.231.78.0/24", "10.231.78.1", "A1B2-C3D4-E5F6-0718", ConnectionState.Connected, PathKind.None,
            null, 0, 0, false, NetworkController.DefaultHostPort, false,
            [
                new MemberView("m1", "PC da Ana", "1122-3344-5566-7788", PeerState.Online, "10.231.78.2", PathKind.Ipv4Direct, 23.4, now, 18_400_000, 96_000_000, MemberPermissions.ReachHost),
                new MemberView("m2", "Notebook do Bruno", "99AA-BBCC-DDEE-FF00", PeerState.WaitingApproval, "-", PathKind.None, null, null, 0, 0, MemberPermissions.ReachHost),
            ],
            [new InviteView("0123456789abcdef", now.AddMinutes(-5), now.AddHours(23), 5, 1, false, true, true)], [], HostAddress: "10.231.78.1");
        Render();
        RenderProbe(DemoProbe());
        ProbeStatus.Visibility = Visibility.Visible;
        ProbeStatus.Text = "Exemplo montado para a captura de tela: não é uma medição desta conexão.";
        GuideChoice.SelectedIndex = RouterGuides.BuiltIn.ToList().FindIndex(g => g.Id == RouterGuides.ClaroZteId);
    }

    // ---- estado ----

    private async Task RefreshAsync()
    {
        if (_polling || _working || _demo) return;
        _polling = true;
        try
        {
            _service = await Task.Run(ServiceSetup.Query);
            _reachable = false;
            _problem = null;
            if (_service == InstalledState.Running)
            {
                var response = await _client.CallAsync(new ControlRequest { Op = ControlOp.Snapshot }, TimeSpan.FromSeconds(3), CancellationToken.None);
                if (response.Ok && response.Snapshot is not null)
                {
                    _reachable = true;
                    _snapshot = response.Snapshot;
                }
                else if (response.ServiceProtocol != 0 && response.ServiceProtocol != ControlCodec.Version)
                {
                    ShowNotice("O serviço instalado é de outra versão do ScreenFlow. Clique em Ativar a rede privada para atualizá-lo.");
                }
                else _problem = response.Message; // a causa de verdade (conta recusada, ACL, serviço que não é o instalado, tempo esgotado...)
            }
            if (!_reachable) _snapshot = NetworkSnapshot.Idle;
            Render();
        }
        catch (Exception e)
        {
            Log.Warn($"Rede privada: falha ao atualizar a tela: {e.Message}");
        }
        finally { _polling = false; }
    }

    private void ShowNotice(string text)
    {
        ServiceNotice.Text = text;
        ServiceNotice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Render()
    {
        var (dot, text) = _service switch
        {
            InstalledState.NotInstalled => (Gray, "Não ativada neste PC."),
            InstalledState.Running when _reachable => (Green, "Ativa. O serviço está rodando e responde ao ScreenFlow."),
            InstalledState.Running => (Amber, string.IsNullOrWhiteSpace(_problem)
                ? "O serviço está rodando, mas o ScreenFlow não conseguiu falar com ele. Reative abaixo."
                : $"O serviço está rodando, mas o ScreenFlow não conseguiu falar com ele. {_problem} Se for a conta, Reativar abaixo corrige."),
            InstalledState.Starting => (Amber, "O serviço está iniciando…"),
            InstalledState.Stopping => (Amber, "O serviço está parando…"),
            InstalledState.Stopped => (Amber, "O serviço está instalado, mas parado. Reative para iniciar."),
            _ => (Amber, "Não foi possível ler o estado do serviço."),
        };
        ServiceDot.Fill = dot;
        ServiceText.Text = text;
        var installed = _service != InstalledState.NotInstalled;
        InstallButton.Content = !installed ? "Ativar a rede privada" : _reachable ? "Reinstalar o serviço" : "Reativar o serviço";
        InstallButton.IsEnabled = !_working && !(installed && _reachable && _snapshot.Role != NetworkRole.None);
        RemoveButton.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        RemoveButton.IsEnabled = !_working;
        ServiceExplain.Visibility = installed && _reachable ? Visibility.Collapsed : Visibility.Visible;

        IdlePanel.Visibility = _reachable && _snapshot.Role == NetworkRole.None ? Visibility.Visible : Visibility.Collapsed;
        NetworkPanel.Visibility = _reachable && _snapshot.Role != NetworkRole.None ? Visibility.Visible : Visibility.Collapsed;
        if (NetworkPanel.Visibility == Visibility.Visible) RenderNetwork();
    }

    private void RenderNetwork()
    {
        var s = _snapshot;
        var host = s.Role == NetworkRole.Host;
        NetworkTitle.Text = s.NetworkName ?? (host ? "Minha rede" : "Rede");
        CloseButton.Content = host ? "Encerrar a rede" : "Sair da rede";
        InvitesCard.Visibility = host ? Visibility.Visible : Visibility.Collapsed;
        MembersTitle.Text = host ? "Quem está na rede" : "Outros na rede";
        PauseButton.Content = s.Paused ? "Retomar a rede" : "Pausar a rede";

        // Reconstruir as listas só quando mudam: recriar botões a cada segundo engole o clique.
        var key = string.Join('|', s.Role, s.Connection, s.Path, s.Paused, s.PortMapped, s.Port, s.OwnAddress, s.Mapping, P2PKey(s.P2P),
            string.Join(',', s.Members.Select(m => $"{m.Id}:{m.State}:{m.Path}:{m.FromInternet}:{m.Permissions}:{m.Address}:{(int?)m.RttMs}:{m.BytesIn / 1024}:{m.BytesOut / 1024}")),
            string.Join(',', s.Invites.Select(i => $"{i.Id}:{i.Uses}:{i.Revoked}:{i.Valid}")),
            string.Join(',', s.RemotePeers.Select(p => $"{p.Name}:{p.Online}:{p.Address}")), s.Notice, s.HostAddress);
        if (key == _renderedKey) return;
        _renderedKey = key;

        Facts.Children.Clear();
        AddFact("Estado", ConnectionText(s));
        if (!host) AddFact("Caminho", PathText(s.Path), PathDot(s.Path));
        if (s.OwnAddress is not null) AddFact("Seu endereço na rede", s.OwnAddress);
        if (!host && s.HostAddress is not null) AddFact("Endereço do anfitrião", s.HostAddress + "  (use este endereço para chegar no PC dele: servidor, sala, transmissão)");
        if (s.Prefix is not null) AddFact("Faixa da rede", s.Prefix + "  (só esta faixa passa pelo túnel; a sua internet não muda)");
        if (host && s.Port != 0) AddFact("Porta UDP", NetworkTexts.PortMapping(s.Port, s.Mapping),
            s.Mapping is { Confirmed: true, Wan: WanKind.Public } ? Green : s.Mapping is { Requested: true } ? Amber : null);
        if (host) AddFact("Alcance de fora", NetworkTexts.InboundReach(s.Members), s.Members.Any(m => m.State == PeerState.Online && m.FromInternet) ? Green : Gray);
        RenderP2P(s, host);
        if (s.HostFingerprint is not null) AddFact("Impressão digital do anfitrião", s.HostFingerprint);
        if (s.RttMs is { } rtt) AddFact("Latência", $"{rtt:0.#} ms");
        if (s.BytesIn + s.BytesOut > 0) AddFact("Tráfego", $"{FormatBytes(s.BytesIn)} recebidos, {FormatBytes(s.BytesOut)} enviados");
        PathNote.Text = host
            ? "O caminho de cada convidado aparece na lista abaixo e foi medido: é por onde chegou o último pacote autenticado dele."
            : s.Path == PathKind.None
                ? "Ainda não chegou nenhum pacote autenticado: o caminho só é mostrado depois que a conexão for confirmada. Se não conectar, veja o diagnóstico."
                : NetworkTexts.IsRelay(s.Path)
                    ? "O caminho acima foi medido. É pelo relay porque nenhuma rota direta respondeu; se uma direta passar a funcionar, a troca é automática."
                    : "O caminho acima foi medido: é por onde o último pacote autenticado chegou.";
        PathNote.Visibility = Visibility.Visible;
        if (!string.IsNullOrEmpty(s.Notice)) PathNote.Text += "\n" + s.Notice;

        RenderInvites(s);
        RenderMembers(s);
    }

    /// <summary>Sinalização, etapa do ICE, NAT medido, qualidade do caminho e os problemas (com a etapa que falhou).</summary>
    private void RenderP2P(NetworkSnapshot s, bool host)
    {
        if (s.P2P is not { } p)
        {
            if (host) AddFact("P2P", "sem servidor de sinalização: os convidados só tentam os endereços do convite (IPv6, porta mapeada, LAN)", Gray);
            return;
        }
        var server = p.Server ?? "servidor de sinalização";
        if (host)
        {
            AddFact("Sinalização", p.SignalingOnline
                ? $"conectado a {server}; {p.ConnectedSessions} de {p.Sessions} negociação(ões) com caminho"
                : $"sem conexão com {server}: {p.Status}", p.SignalingOnline ? Green : Amber);
            return;
        }
        AddFact("P2P", $"{NetworkTexts.Stage(p.Stage)}: {p.Status}", p.Stage switch
        {
            Core.PrivateNetwork.Ice.P2PStage.Connected => PathDot(p.Path),
            Core.PrivateNetwork.Ice.P2PStage.Failed => Red,
            _ => Amber,
        });
        AddFact("Sinalização", p.SignalingOnline ? $"{server} (só troca candidatos; os dados nunca passam por ele)" : $"{server}: sem conexão");
        AddFact("NAT medido", $"IPv4: {NetworkTexts.Nat(p.Ipv4Nat)}. IPv6: {NetworkTexts.Nat(p.Ipv6Nat)}.");
        if (p.JitterMs is { } jitter || p.LossPercent is not null)
            AddFact("Qualidade do caminho", $"variação {p.JitterMs ?? 0:0.#} ms, perda {p.LossPercent ?? 0:0.#}%");
        foreach (var problem in p.Problems.Take(4)) AddFact("Problema", problem, Amber);
    }

    private static string P2PKey(P2PView? p) => p is null ? "" :
        $"{p.Server}:{p.SignalingOnline}:{p.Status}:{p.Stage}:{p.Path}:{p.Ipv4Nat}:{p.Ipv6Nat}:{p.Sessions}:{p.ConnectedSessions}:{(int?)p.JitterMs}:{(int?)p.LossPercent}:{string.Join(';', p.Problems)}";

    private static Brush PathDot(PathKind path) => NetworkTexts.IsDirect(path) ? Green : NetworkTexts.IsRelay(path) ? Blue : Amber;

    private void RenderInvites(NetworkSnapshot s)
    {
        InviteList.Children.Clear();
        foreach (var invite in s.Invites.OrderByDescending(i => i.Created))
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var revoke = new Button
            {
                Style = Res<Style>("GhostButton"), Content = "Revogar", Tag = invite.Id, MinHeight = 30, Padding = new Thickness(12, 0, 12, 0),
                IsEnabled = invite.Valid,
            };
            revoke.Click += async (_, _) => await CallAsync(new ControlRequest { Op = ControlOp.InviteRevoke, Text = invite.Id });
            DockPanel.SetDock(revoke, Dock.Right);
            row.Children.Add(revoke);
            var state = invite.Revoked ? "revogado" : !invite.Valid ? (invite.Uses >= invite.MaxUses ? "usado" : "vencido") : "válido";
            row.Children.Add(Muted($"Convite …{invite.Id[^Math.Min(6, invite.Id.Length)..]}: {state}, {invite.Uses} de {invite.MaxUses} usos, vence {invite.Expires.ToLocalTime():dd/MM HH:mm}" +
                                   (invite.RequiresApproval ? ", com aprovação" : ", entra sem aprovação")));
            InviteList.Children.Add(row);
        }
    }

    private void RenderMembers(NetworkSnapshot s)
    {
        MemberList.Children.Clear();
        var host = s.Role == NetworkRole.Host;
        var any = false;
        if (host)
        {
            foreach (var m in s.Members.Where(m => m.State != PeerState.Revoked))
            {
                any = true;
                var card = new Border { Style = Res<Style>("InsetCard"), Margin = new Thickness(0, 0, 0, 8) };
                var stack = new StackPanel();
                card.Child = stack;
                var head = new DockPanel();
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(buttons, Dock.Right);
                head.Children.Add(buttons);
                head.Children.Add(new TextBlock { Style = Res<Style>("Heading"), FontSize = 15, Text = m.Name, VerticalAlignment = VerticalAlignment.Center });
                stack.Children.Add(head);
                var detail = m.State switch
                {
                    PeerState.WaitingApproval => "Esperando a sua aprovação.",
                    PeerState.Online => $"Conectado. Endereço {m.Address}. Caminho: {PathText(m.Path)}." + (m.RttMs is { } rtt ? $" Latência {rtt:0.#} ms." : "") +
                                        $" Tráfego: {FormatBytes(m.BytesIn)} / {FormatBytes(m.BytesOut)}.",
                    _ => $"Desconectado. Endereço {m.Address}." + (m.LastSeen is { } seen ? $" Visto por último em {seen.ToLocalTime():dd/MM HH:mm}." : ""),
                };
                stack.Children.Add(Muted(detail, 4));
                stack.Children.Add(Muted("Impressão digital: " + m.Fingerprint, 2));

                if (m.State == PeerState.WaitingApproval)
                {
                    buttons.Children.Add(MemberButton("Aprovar", ControlOp.MemberApprove, m.Id, primary: true));
                    buttons.Children.Add(MemberButton("Recusar", ControlOp.MemberDecline, m.Id));
                }
                else
                {
                    var peers = new CheckBox
                    {
                        Style = Res<Style>("Switch"), Margin = new Thickness(0, 8, 0, 0),
                        Content = "Pode falar com os outros convidados (por padrão, só com o anfitrião)",
                        IsChecked = m.Permissions.HasFlag(MemberPermissions.ReachPeers),
                    };
                    peers.Click += async (_, _) =>
                    {
                        var next = MemberPermissions.ReachHost | (peers.IsChecked == true ? MemberPermissions.ReachPeers : MemberPermissions.None);
                        await CallAsync(new ControlRequest { Op = ControlOp.MemberPermissions, Text = m.Id, Number = (int)next });
                    };
                    stack.Children.Add(peers);
                    buttons.Children.Add(MemberButton("Revogar acesso", ControlOp.MemberRevoke, m.Id));
                }
                MemberList.Children.Add(card);
            }
        }
        else
        {
            foreach (var p in s.RemotePeers)
            {
                any = true;
                MemberList.Children.Add(Muted($"{p.Name}: {(p.Online ? "conectado" : "desconectado")}, endereço {p.Address}", 4));
            }
        }
        MembersEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        MembersEmpty.Text = host ? "Ninguém entrou ainda. Crie um convite e mande o link." : "Nenhum outro membro visível agora.";
    }

    private Button MemberButton(string text, ControlOp op, string id, bool primary = false)
    {
        var button = new Button
        {
            Style = Res<Style>(primary ? "PrimaryButton" : "GhostButton"), Content = text, MinHeight = 32, Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(8, 0, 0, 0),
        };
        button.Click += async (_, _) => await CallAsync(new ControlRequest { Op = op, Text = id });
        return button;
    }

    private void AddFact(string label, string value, Brush? dot = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        row.Children.Add(new TextBlock { Style = Res<Style>("Caption"), Text = label, Width = 220, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        if (dot is not null) row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = dot, Margin = new Thickness(0, 6, 8, 0), VerticalAlignment = VerticalAlignment.Top });
        row.Children.Add(new TextBlock { Style = Res<Style>("Body"), Text = value, TextWrapping = TextWrapping.Wrap });
        Facts.Children.Add(row);
    }

    // ---- ações ----

    /// <summary>Faz o pedido ao serviço, mostra o motivo da falha (sem segredos) e atualiza a tela.</summary>
    private async Task<ControlResponse> CallAsync(ControlRequest request, TimeSpan? timeout = null)
    {
        _working = true;
        try
        {
            var response = await _client.CallAsync(request, timeout ?? TimeSpan.FromSeconds(8), CancellationToken.None);
            ShowNotice(response.Ok ? "" : response.Message ?? "O serviço recusou o pedido.");
            if (response.Snapshot is { } snapshot) { _snapshot = snapshot; _renderedKey = ""; }
            return response;
        }
        finally
        {
            _working = false;
            await RefreshAsync();
        }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NetworkName.Text.Trim();
        var publicAddress = PublicAddress.Text.Trim();
        if (publicAddress.Length > 0 && !(System.Net.IPAddress.TryParse(publicAddress, out var parsed) && Connectivity.IsPublicIpv4(parsed)))
        {
            ShowNotice("O endereço público precisa ser um IPv4 público (não vale 192.168.x.x, 10.x.x.x nem 100.64.x.x: esses são de rede interna ou de CGNAT).");
            return;
        }
        // Vazio = mantém o servidor salvo da última vez; "nenhum" = desliga a sinalização.
        var rendezvousText = RendezvousUrl.Text.Trim();
        string? rendezvous = rendezvousText.Length == 0 ? null
            : rendezvousText.Equals("nenhum", StringComparison.OrdinalIgnoreCase) ? ""
            : rendezvousText;
        if (rendezvous is { Length: > 0 } && !Invite.IsValidRendezvous(rendezvous))
        {
            ShowNotice("O servidor de sinalização precisa ser um endereço wss:// (por exemplo wss://sinal.exemplo.com.br/v1), sem usuário nem senha no endereço.");
            return;
        }
        await CallAsync(new ControlRequest
        {
            Op = ControlOp.HostStart,
            Text = string.IsNullOrEmpty(name) ? "Minha rede" : name,
            Flag = UpnpCheck.IsChecked == true,
            Extra = publicAddress.Length == 0 ? null : publicAddress,
            Rendezvous = rendezvous,
        }, TimeSpan.FromSeconds(30));
    }

    private void UseObserved_Click(object sender, RoutedEventArgs e)
    {
        if (_probe?.ObservedIpv4 is { } seen && Connectivity.IsPublicIpv4(seen)) PublicAddress.Text = seen.ToString();
    }

    private async void Join_Click(object sender, RoutedEventArgs e)
    {
        var text = InviteText.Text.Trim();
        if (text.Length == 0) { ShowNotice("Cole o link do convite primeiro."); return; }
        ShowNotice("Conectando ao anfitrião… (pode levar alguns segundos)");
        var response = await CallAsync(new ControlRequest { Op = ControlOp.Join, Text = text }, TimeSpan.FromSeconds(30));
        if (response.Ok) InviteText.Clear();
        ShowNotice(response.Message ?? (response.Ok ? "Conectado." : "Não foi possível entrar."));
    }

    private async void Close_Click(object sender, RoutedEventArgs e)
    {
        var host = _snapshot.Role == NetworkRole.Host;
        var ask = host
            ? "Encerrar a rede desconecta todos os convidados e invalida os convites. Continuar?"
            : "Sair desta rede? Para voltar você vai precisar de um novo convite.";
        if (MessageBox.Show(Window.GetWindow(this), ask, "Rede privada", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await CallAsync(new ControlRequest { Op = host ? ControlOp.HostStop : ControlOp.Leave, Flag = true });
    }

    private async void Pause_Click(object sender, RoutedEventArgs e) =>
        await CallAsync(new ControlRequest { Op = ControlOp.Pause, Flag = !_snapshot.Paused });

    private async void CreateInvite_Click(object sender, RoutedEventArgs e)
    {
        var minutes = int.Parse((string)((ComboBoxItem)InviteLifetime.SelectedItem).Tag, CultureInfo.InvariantCulture);
        var uses = int.Parse((string)((ComboBoxItem)InviteUses.SelectedItem).Tag, CultureInfo.InvariantCulture);
        var response = await CallAsync(new ControlRequest { Op = ControlOp.InviteCreate, Minutes = minutes, Number = uses, Flag = InviteApproval.IsChecked == true });
        if (response.Ok && response.Link is not null)
        {
            _newInviteLink = response.Link;
            NewInviteLink.Text = response.Link;
            NewInviteBox.Visibility = Visibility.Visible;
        }
    }

    private void CopyInvite_Click(object sender, RoutedEventArgs e)
    {
        if (_newInviteLink is null) return;
        try { Clipboard.SetText(_newInviteLink); ShowNotice("Link copiado. Mande só para quem você quer na rede."); }
        catch (Exception ex) { Log.Warn($"Rede privada: não foi possível copiar o convite: {ex.Message}"); ShowNotice("Não foi possível copiar. Selecione o texto do link e copie com Ctrl+C."); }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        _working = true;
        InstallButton.IsEnabled = false;
        ShowNotice("O Windows vai pedir permissão de administrador para instalar o serviço…");
        try
        {
            var code = await NetworkServiceCommands.RunElevatedAsync(NetworkServiceCommands.InstallFlag, "--usuario", NetworkServiceCommands.CurrentUserSid());
            ShowNotice(code switch
            {
                null => "A permissão foi recusada. Nada foi instalado.",
                0 => "Serviço instalado e iniciado.",
                _ => "A instalação falhou. O detalhe está no arquivo de registro do ScreenFlow (procure por \"Rede privada\").",
            });
        }
        finally
        {
            _working = false;
            await RefreshAsync();
        }
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "Remover o serviço desconecta qualquer rede aberta, apaga a regra de firewall e remove o adaptador virtual. Continuar?",
                "Rede privada", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _working = true;
        try
        {
            var code = await NetworkServiceCommands.RunElevatedAsync(NetworkServiceCommands.RemoveFlag);
            ShowNotice(code switch { null => "A permissão foi recusada. Nada foi removido.", 0 => "Serviço removido.", _ => "A remoção falhou. Veja o registro do ScreenFlow." });
        }
        finally
        {
            _working = false;
            _snapshot = NetworkSnapshot.Idle;
            await RefreshAsync();
        }
    }

    // ---- textos ----

    internal static string PathText(PathKind path) => NetworkTexts.Path(path);

    internal static string ConnectionText(NetworkSnapshot s) => s.Role == NetworkRole.Host
        ? (s.Paused ? "Anfitrião, pausada" : "Anfitrião, aceitando convidados")
        : s.Connection switch
        {
            ConnectionState.Connected => "Conectado",
            ConnectionState.Connecting => "Conectando…",
            ConnectionState.Reconnecting => "Reconectando…",
            ConnectionState.WaitingApproval => "Esperando o anfitrião aprovar",
            ConnectionState.Refused => "Recusado pelo anfitrião",
            ConnectionState.Closed => "Encerrado",
            _ => "Desconectado",
        };

    internal static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    private static readonly Brush Green = Frozen("#3DF0B0");
    private static readonly Brush Amber = Frozen("#F5B84A");
    private static readonly Brush Gray = Frozen("#8A93A6");
    private static readonly Brush Blue = Frozen("#6FA8FF");
    private static readonly Brush Red = Frozen("#FF6B7A");

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private T Res<T>(string key) where T : class => (T)FindResource(key);

    private TextBlock Muted(string text, double top = 0) => new()
    {
        Style = Res<Style>("Muted"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Text = text, Margin = new Thickness(0, top, 0, 0),
    };
}
