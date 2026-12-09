using System.Windows;
using System.Windows.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Control;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.6.0) A janela do controle remoto de quem transmite: escolhe quem pode mexer no mouse, no teclado e usar um controle
/// virtual, e corta na hora. Nada vem ligado nem marcado: mouse, teclado e controle de jogo são escolhidos um a um, só os
/// botões desta janela liberam, e a tecla de pânico (Ctrl+Alt+F12) corta tudo mesmo com um jogo em tela cheia.
/// </summary>
public static class RemoteControlDialog
{
    /// <summary>A janela está aberta (aí um pedido novo já aparece nela, sem aviso por cima).</summary>
    public static bool IsOpen { get; private set; }

    /// <summary>Os prazos que dá para escolher ao liberar (null: até cortar).</summary>
    private static readonly (TimeSpan? Duration, string Text)[] Durations =
    [
        (null, "Até eu cortar"),
        (TimeSpan.FromMinutes(5), "Por 5 minutos"),
        (TimeSpan.FromMinutes(15), "Por 15 minutos"),
        (TimeSpan.FromMinutes(30), "Por 30 minutos"),
        (TimeSpan.FromHours(1), "Por 1 hora"),
    ];

    public static void Show(Window? owner)
    {
        var app = Application.Current;
        var service = AppServices.RemoteControl;
        var list = new StackPanel();
        var history = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var status = new TextBlock { Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        // (Segurança) O que quem transmite marcou em cada cartão: começa vazio (ou com o que já está liberado), nunca com o pedido.
        var selections = new Dictionary<Guid, RemoteControlScope>();
        var durations = new Dictionary<Guid, int>();
        Window? window = null;

        void Refresh()
        {
            list.Children.Clear();
            var viewers = service.Viewers;
            if (!service.Active || viewers.Count == 0)
            {
                list.Children.Add(new TextBlock
                {
                    Style = (Style)app.FindResource("Muted"), TextWrapping = TextWrapping.Wrap,
                    Text = service.Active ? "Ninguém está assistindo agora." : "Comece uma transmissão para liberar o controle de alguém.",
                });
                RefreshHistory();
                return;
            }
            var pending = service.Pending;
            // Quem pediu aparece primeiro.
            foreach (var viewer in viewers.OrderByDescending(v => pending.Any(r => r.ViewerId == v.Id)))
            {
                var id = viewer.Id;
                var current = service.ScopeOf(id);
                var request = pending.FirstOrDefault(r => r.ViewerId == id);
                if (!selections.TryGetValue(id, out var wanted)) wanted = current;
                selections[id] = wanted;

                var card = new Border { Style = (Style)app.FindResource("InsetCard"), Margin = new Thickness(0, 0, 0, 8) };
                var stack = new StackPanel();
                stack.Children.Add(new TextBlock { FontWeight = FontWeights.SemiBold, Text = viewer.Name });
                // (Segurança) O nome é o que a pessoa digitou: sem servidor, qualquer um pode usar o nome de um amigo.
                var who = new TextBlock
                {
                    Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
                    Text = viewer.Member is not null
                        ? $"IP {viewer.Address} · membro do servidor (identidade conferida pela assinatura)"
                        : $"IP {viewer.Address} · nome não conferido: confira quem é antes de liberar",
                };
                if (viewer.Member is null) who.SetResourceReference(TextBlock.ForegroundProperty, "Amber");
                stack.Children.Add(who);
                var until = service.ExpiresAt(id);
                stack.Children.Add(new TextBlock
                {
                    Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6),
                    Text = (current != RemoteControlScope.None ? $"Liberado agora: {Describe(current)}{(until is { } u ? $" (até {u:HH:mm})" : string.Empty)}." : "Nada liberado.")
                        + (request is not null ? $" Pediu às {request.At:HH:mm}: {Describe(request.Scopes)}." : string.Empty),
                });
                var boxes = new WrapPanel();
                foreach (var (scope, text) in new[] { (RemoteControlScope.Mouse, "Mouse (seta própria)"), (RemoteControlScope.Keyboard, "Teclado"), (RemoteControlScope.Gamepad, "Controle de jogo") })
                {
                    var box = new CheckBox { Content = text, IsChecked = wanted.HasFlag(scope), Margin = new Thickness(0, 0, 16, 4), VerticalAlignment = VerticalAlignment.Center };
                    box.Click += (_, _) => selections[id] = box.IsChecked == true ? selections[id] | scope : selections[id] & ~scope;
                    boxes.Children.Add(box);
                }
                var duration = new ComboBox { MinWidth = 150, Margin = new Thickness(0, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Por quanto tempo vale a liberação" };
                foreach (var (_, text) in Durations) duration.Items.Add(text);
                duration.SelectedIndex = durations.GetValueOrDefault(id);
                duration.SelectionChanged += (_, _) => durations[id] = Math.Max(0, duration.SelectedIndex);
                boxes.Children.Add(duration);
                stack.Children.Add(boxes);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
                var grant = new Button { Content = current != RemoteControlScope.None ? "Atualizar" : "Liberar", Style = (Style)app.FindResource("PrimaryButton"), MinHeight = 34, Padding = new Thickness(16, 0, 16, 0),
                    ToolTip = "Libera exatamente o que está marcado." };
                grant.Click += (_, _) =>
                {
                    Grant(service, id, selections[id], Durations[durations.GetValueOrDefault(id)].Duration, status);
                    selections.Remove(id);
                    Refresh();
                };
                buttons.Children.Add(grant);
                if (request is not null)
                {
                    var deny = new Button { Content = "Recusar", MinHeight = 34, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(8, 0, 0, 0),
                        ToolTip = $"Recusa o pedido. A pessoa fica sabendo e só pode pedir de novo daqui a {RemoteControlRequests.DenyCooldown.TotalSeconds:0} segundos." };
                    deny.Click += (_, _) =>
                    {
                        service.Deny(id);
                        status.Text = $"Pedido de {viewer.Name} recusado.";
                    };
                    buttons.Children.Add(deny);
                }
                // (Segurança) "Cortar" tira tudo desta pessoa, até o controle de jogo ("Liberar" devolve).
                var cut = new Button { Content = "Cortar", MinHeight = 34, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(8, 0, 0, 0), IsEnabled = current != RemoteControlScope.None,
                    ToolTip = "Corta mouse, teclado e o controle de jogo desta pessoa." };
                cut.Click += (_, _) => service.Revoke(id, includeGamepad: true);
                buttons.Children.Add(cut);
                stack.Children.Add(buttons);
                card.Child = stack;
                list.Children.Add(card);
            }
            RefreshHistory();
        }

        // (Segurança) O registro desta sessão do app: pedidos, liberações, cortes e recusas, com a hora.
        void RefreshHistory()
        {
            history.Children.Clear();
            var entries = service.History;
            if (entries.Count == 0) return;
            history.Children.Add(new TextBlock { FontWeight = FontWeights.SemiBold, Text = "Registro", Margin = new Thickness(0, 0, 0, 4) });
            foreach (var entry in entries.Reverse().Take(12))
                history.Children.Add(new TextBlock
                {
                    Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap,
                    Text = $"{entry.At:HH:mm:ss} · {entry.Name} · {ActionText(entry.Action)}{(entry.Scopes != RemoteControlScope.None ? $" ({Describe(entry.Scopes)})" : string.Empty)}",
                });
        }

        var panel = new StackPanel();
        panel.Children.Add(list);
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock
        {
            Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
            Text = "Marque o que esta pessoa pode usar (mouse, teclado e controle de jogo, cada um à parte) e clique em Liberar: nada vem marcado e nada liga sozinho. "
                + $"Pedidos sem resposta somem em {RemoteControlRequests.PendingTimeout.TotalMinutes:0} minutos. "
                + "Cada pessoa que controla o mouse ganha uma seta própria, de uma cor, com o nome dela; o seu ponteiro não é usado.",
        });
        if (!service.DriverInstalled)
        {
            var install = new Button { Content = "Instalar o driver do controle virtual", MinHeight = 34, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            install.Click += async (_, _) =>
            {
                if (await InstallDriverAsync(window, status)) install.Visibility = Visibility.Collapsed;
            };
            panel.Children.Add(install);
        }
        var cutAll = new Button { Content = "Cortar tudo agora", Style = (Style)app.FindResource("DangerButton"), MinHeight = 38, Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 0, 18, 0) };
        cutAll.Click += (_, _) => service.RevokeAll();
        panel.Children.Add(cutAll);
        panel.Children.Add(history);

        window = Dialog.Create(Dialog.Usable(owner), "", "IconTilePink", "Controle remoto do seu PC",
            "Quem você liberar mexe no seu PC como se estivesse na frente dele. Ninguém liga isso sozinho e você corta quando quiser. "
            + "Tecla de pânico (corta todo mundo, até o controle de jogo e com jogo em tela cheia): Ctrl+Alt+F12.",
            panel, "Fechar", string.Empty, null, out var ok);
        window.Width = 580;
        ok.Click += (_, _) => window.DialogResult = true;
        void OnChanged() => Refresh();
        service.Changed += OnChanged;
        service.PanicPressed += OnPanic;
        void OnPanic() => status.Text = "Tecla de pânico: todo o controle foi cortado, até o controle de jogo. Nada volta sozinho: libere de novo quem você quiser.";
        status.Text = service.Active && !service.PanicRegistered ? "Atenção: outro programa já usa Ctrl+Alt+F12, então a tecla de pânico não está ativa. Use o botão acima." : string.Empty;
        Refresh();
        IsOpen = true;
        try { window.ShowDialog(); }
        finally { IsOpen = false; service.Changed -= OnChanged; service.PanicPressed -= OnPanic; }
    }

    internal static string Describe(RemoteControlScope scope)
        => scope == RemoteControlScope.None ? "nada"
            : string.Join(", ", new[] { scope.HasFlag(RemoteControlScope.Mouse) ? "mouse" : null, scope.HasFlag(RemoteControlScope.Keyboard) ? "teclado" : null,
                scope.HasFlag(RemoteControlScope.Gamepad) ? "controle de jogo" : null }.OfType<string>());

    private static string ActionText(RemoteControlAction action) => action switch
    {
        RemoteControlAction.Requested => "pediu",
        RemoteControlAction.Granted => "liberado",
        RemoteControlAction.Revoked => "cortado",
        RemoteControlAction.Denied => "pedido recusado",
        RemoteControlAction.RequestExpired => "pedido expirou sem resposta",
        RemoteControlAction.GrantExpired => "prazo da liberação acabou",
        RemoteControlAction.CutAll => "cortado (cortar tudo / pânico)",
        _ => action.ToString(),
    };

    private static void Grant(RemoteControlService service, Guid id, RemoteControlScope scope, TimeSpan? duration, TextBlock status)
    {
        scope &= RemoteControlScope.All;
        if (scope == RemoteControlScope.None)
        {
            service.Revoke(id, includeGamepad: true);
            status.Text = "Nada marcado: o controle desta pessoa foi cortado.";
            return;
        }
        status.Text = service.Approve(id, scope, duration) switch
        {
            GrantOutcome.NotAllowed => "Essa pessoa não tem a permissão \"Pedir controle remoto\" nos cargos deste servidor. Mude o cargo dela para liberar.",
            GrantOutcome.GrantedWithoutGamepad => $"Liberado: {Describe(scope)}. Falta o driver do controle virtual (botão abaixo) para o controle de jogo funcionar.",
            GrantOutcome.Granted => $"Liberado: {Describe(scope)}{(duration is { } d ? $", por {d.TotalMinutes:0} min" : string.Empty)}. Você pode cortar a qualquer momento.",
            _ => "Essa pessoa não está mais assistindo, ou usa uma versão sem controle remoto.",
        };
    }

    /// <summary>Avisa e instala o driver do controle virtual (só depois do "sim" de quem transmite).</summary>
    private static async Task<bool> InstallDriverAsync(Window? owner, TextBlock status)
    {
        var yes = ConfirmDialog.Ask(owner, "Instalar o driver do controle virtual?",
            $"Para a outra pessoa usar um controle de jogo no seu PC, o Windows precisa do driver ViGEmBus {GamepadDriverInstaller.Version}, de {GamepadDriverInstaller.Publisher}. "
            + "O ScreenFlow baixa do GitHub oficial do autor, confere se é exatamente o arquivo oficial e a assinatura digital, e instala. O Windows vai pedir permissão de administrador. Só acontece esta vez.",
            "Instalar o driver");
        if (!yes) return false;
        try
        {
            status.Text = "Baixando o driver…";
            var path = await GamepadDriverInstaller.DownloadAsync(null);
            // InstallAsync confere o hash fixo e a assinatura com o arquivo travado e só então pede o administrador.
            status.Text = "Instalando o driver (aceite o pedido de permissão do Windows)…";
            var code = await GamepadDriverInstaller.InstallAsync(path);
            var ok = code is 0 or 3010 && GamepadDriverInstaller.IsInstalled();
            status.Text = ok ? "Driver instalado." : $"O instalador terminou com o código {code}. Tente de novo ou reinicie o PC.";
            return ok;
        }
        catch (OperationCanceledException) { status.Text = "Você recusou a permissão do Windows: o controle virtual não foi instalado."; return false; }
        catch (Exception exception)
        {
            Log.Warn($"Driver do controle virtual: {exception.Message}");
            status.Text = $"Não deu para instalar o driver: {exception.Message}";
            return false;
        }
    }
}
