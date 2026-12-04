using System.Windows;
using System.Windows.Controls;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Infrastructure.Control;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (1.6.0) A janela do controle remoto de quem transmite: escolhe quem pode mexer no mouse, no teclado e usar um controle
/// virtual, e corta na hora. Nada vem ligado: só os botões desta janela liberam, e a tecla de pânico (Ctrl+Alt+F12) corta tudo
/// mesmo com um jogo em tela cheia.
/// </summary>
public static class RemoteControlDialog
{
    /// <summary>A janela está aberta (aí um pedido novo já aparece nela, sem aviso por cima).</summary>
    public static bool IsOpen { get; private set; }

    public static void Show(Window? owner)
    {
        var app = Application.Current;
        var service = AppServices.RemoteControl;
        var list = new StackPanel();
        var status = new TextBlock { Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var selections = new Dictionary<Guid, RemoteControlScope>();
        // (1.7.7) O que o host marcou em "Controle de jogo" (sem marcar, vale o estado de agora da pessoa).
        var padChoice = new Dictionary<Guid, bool>();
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
                return;
            }
            // Quem pediu aparece primeiro.
            foreach (var viewer in viewers.OrderByDescending(v => service.Requests.ContainsKey(v.Id)))
            {
                var id = viewer.Id;
                // (1.7.5) O controle de jogo vale sempre (não depende de liberar): aqui só se decide mouse e teclado.
                var all = service.ScopeOf(id);
                var current = all & (RemoteControlScope.Mouse | RemoteControlScope.Keyboard);
                var pad = all.HasFlag(RemoteControlScope.Gamepad);
                if (!selections.TryGetValue(id, out var wanted)) wanted = current != RemoteControlScope.None ? current : RemoteControlScope.Mouse | RemoteControlScope.Keyboard;
                var asked = service.Requests.ContainsKey(id);
                selections[id] = wanted;

                var card = new Border { Style = (Style)app.FindResource("InsetCard"), Margin = new Thickness(0, 0, 0, 8) };
                var stack = new StackPanel();
                var title = new TextBlock { FontWeight = FontWeights.SemiBold, Text = viewer.Name };
                stack.Children.Add(title);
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
                stack.Children.Add(new TextBlock
                {
                    Style = (Style)app.FindResource("Caption"), Margin = new Thickness(0, 2, 0, 6),
                    Text = (current != RemoteControlScope.None ? $"Controlando agora: {Describe(current)}" : asked ? "Pediu para controlar seu PC." : "Sem mouse nem teclado.")
                        + (pad ? " Controle de jogo ligado." : " Controle de jogo cortado."),
                });
                var boxes = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var (scope, text) in new[] { (RemoteControlScope.Mouse, "Mouse (seta própria)"), (RemoteControlScope.Keyboard, "Teclado") })
                {
                    var box = new CheckBox { Content = text, IsChecked = wanted.HasFlag(scope), Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
                    box.Click += (_, _) => selections[id] = box.IsChecked == true ? selections[id] | scope : selections[id] & ~scope;
                    boxes.Children.Add(box);
                }
                // (1.7.7) Na hora de liberar: dá para ligar de novo o controle de jogo de quem foi cortado (ou desligar só o dele).
                var padBox = new CheckBox { Content = "Controle de jogo", IsChecked = padChoice.TryGetValue(id, out var padWanted) ? padWanted : pad, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
                padBox.Click += (_, _) => padChoice[id] = padBox.IsChecked == true;
                boxes.Children.Add(padBox);
                stack.Children.Add(boxes);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
                var grant = new Button { Content = current != RemoteControlScope.None ? "Atualizar" : "Liberar", Style = (Style)app.FindResource("PrimaryButton"), MinHeight = 34, Padding = new Thickness(16, 0, 16, 0) };
                grant.Click += (_, _) =>
                {
                    Grant(service, id, selections[id], padChoice.TryGetValue(id, out var chosen) ? chosen : pad, status);
                    padChoice.Remove(id);
                    Refresh();
                };
                // (Segurança) "Cortar" tira tudo desta pessoa, até o controle de jogo que vale sem pedir ("Liberar" devolve).
                var cut = new Button { Content = "Cortar", MinHeight = 34, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(8, 0, 0, 0), IsEnabled = all != RemoteControlScope.None,
                    ToolTip = "Corta mouse, teclado e o controle de jogo desta pessoa." };
                cut.Click += (_, _) => service.Revoke(id, includeGamepad: true);
                buttons.Children.Add(grant);
                buttons.Children.Add(cut);
                stack.Children.Add(buttons);
                card.Child = stack;
                list.Children.Add(card);
            }
        }

        var panel = new StackPanel();
        panel.Children.Add(list);
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock
        {
            Style = (Style)app.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
            Text = "O controle de jogo de quem assiste já vem ligado: não precisa liberar (o controle virtual só aparece no seu PC quando a pessoa mexe no dela). "
                + "Se você cortou o controle de jogo de alguém (ou usou o pânico), marque \"Controle de jogo\" no cartão dela e clique em Liberar para ligar só o dela de novo. "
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
        // (Segurança) Depois do pânico, o controle de jogo de quem assiste só volta por aqui.
        var resume = new Button { Content = "Religar o controle de jogo de quem assiste", MinHeight = 34, Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(16, 0, 16, 0) };
        resume.Click += (_, _) => service.ResumeGamepads();
        void ShowResume() => resume.Visibility = service.Active && service.GamepadsPaused ? Visibility.Visible : Visibility.Collapsed;
        ShowResume();
        panel.Children.Add(cutAll);
        panel.Children.Add(resume);

        window = Dialog.Create(Dialog.Usable(owner), "\uE7FC", "IconTilePink", "Controle remoto do seu PC",
            "Mouse e teclado: quem você liberar mexe no seu PC como se estivesse na frente dele. Ninguém liga isso sozinho e você corta quando quiser. "
            + "Tecla de pânico (corta todo mundo, até o controle de jogo e com jogo em tela cheia): Ctrl+Alt+F12.",
            panel, "Fechar", string.Empty, null, out var ok);
        window.Width = 560;
        ok.Click += (_, _) => window.DialogResult = true;
        void OnChanged() { Refresh(); ShowResume(); }
        service.Changed += OnChanged;
        service.PanicPressed += OnPanic;
        void OnPanic() => status.Text = "Tecla de pânico: todo o controle foi cortado, até o controle de jogo (religue no botão abaixo).";
        status.Text = service.Active && !service.PanicRegistered ? "Atenção: outro programa já usa Ctrl+Alt+F12, então a tecla de pânico não está ativa. Use o botão acima." : string.Empty;
        Refresh();
        IsOpen = true;
        try { window.ShowDialog(); }
        finally { IsOpen = false; service.Changed -= OnChanged; service.PanicPressed -= OnPanic; }
    }

    private static string Describe(RemoteControlScope scope)
        => string.Join(", ", new[] { scope.HasFlag(RemoteControlScope.Mouse) ? "mouse" : null, scope.HasFlag(RemoteControlScope.Keyboard) ? "teclado" : null,
            scope.HasFlag(RemoteControlScope.Gamepad) ? "controle de jogo" : null }.OfType<string>());

    private static void Grant(RemoteControlService service, Guid id, RemoteControlScope scope, bool gamepad, TextBlock status)
    {
        scope &= RemoteControlScope.Mouse | RemoteControlScope.Keyboard;
        if (scope == RemoteControlScope.None)
        {
            // Sem mouse nem teclado: só o controle de jogo (ligado, volta a valer para esta pessoa; desligado, ela sai de vez).
            if (gamepad)
            {
                status.Text = service.SetGamepad(id, true) switch
                {
                    GrantOutcome.NotAllowed => "Essa pessoa não tem a permissão \"Pedir controle remoto\" nos cargos deste servidor. Mude o cargo dela para liberar.",
                    GrantOutcome.GrantedWithoutGamepad => "Controle de jogo liberado, mas falta o driver do controle virtual (botão abaixo).",
                    GrantOutcome.Granted => "Controle de jogo liberado para esta pessoa.",
                    _ => "Essa pessoa não está mais assistindo, ou usa uma versão sem controle remoto.",
                };
            }
            else
            {
                service.Revoke(id, includeGamepad: true);
                status.Text = "Controle cortado.";
            }
            return;
        }
        var outcome = service.Grant(id, scope);
        // (1.7.7) O controle de jogo segue o que foi marcado (a liberação sempre o religava; agora dá para deixá-lo desligado).
        if (outcome is not (null or GrantOutcome.NotAllowed) && service.SetGamepad(id, gamepad) is GrantOutcome.GrantedWithoutGamepad && gamepad)
            outcome = GrantOutcome.GrantedWithoutGamepad;
        status.Text = outcome switch
        {
            GrantOutcome.NotAllowed => "Essa pessoa não tem a permissão \"Pedir controle remoto\" nos cargos deste servidor. Mude o cargo dela para liberar.",
            GrantOutcome.GrantedWithoutGamepad => "Mouse e teclado liberados.",
            GrantOutcome.Granted => "Liberado. Você pode cortar a qualquer momento.",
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
