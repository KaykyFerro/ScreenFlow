using System.Windows;
using ScreenFlow.Core.Security;

namespace ScreenFlow.App.Windows;

/// <summary>
/// (Segurança) O que quem assiste vê sobre a identidade de quem transmite ("host-auth-v1"), pela mesma via do PIN: a chave
/// mudou (bloqueia; só aceita a chave nova com a ação explícita) ou o host é de uma versão antiga, que não prova quem é (só
/// segue com a confirmação, avisando que o PIN pode vazar). A resposta padrão é sempre não seguir.
/// </summary>
public static class HostIdentityDialog
{
    public static bool Ask(Window? owner, HostIdentityCheck check) => check.Decision switch
    {
        HostTrustDecision.Changed => ConfirmDialog.Ask(owner, $"A chave de {check.HostName} mudou",
            $"Da outra vez, {check.Address} mostrou a chave {check.PreviousFingerprint}; agora mostra {check.Fingerprint}. "
            + "Isso acontece quando a pessoa reinstalou o Windows ou trocou de PC, mas também quando alguém está no meio do caminho "
            + "se passando por ela. A conexão parou antes do PIN. Só aceite se a pessoa confirmar, por outro meio, que a chave nova "
            + $"dela é {check.Fingerprint} (no Perfil dela).",
            "Aceitar a chave nova", danger: true),
        HostTrustDecision.Legacy => ConfirmDialog.Ask(owner, $"{check.HostName} não prova quem é",
            $"{check.Address} usa uma versão antiga do ScreenFlow, que não prova a identidade de quem transmite. "
            + (check.PinRequired
                ? "Se alguém estiver no meio do caminho, o PIN que você digitar pode vazar e a tela pode não ser a dessa pessoa. "
                : "Se alguém estiver no meio do caminho, a tela pode não ser a dessa pessoa. ")
            + "O melhor é pedir para atualizar. Quer conectar mesmo assim?",
            "Conectar mesmo assim", danger: true),
        _ => false,
    };
}
