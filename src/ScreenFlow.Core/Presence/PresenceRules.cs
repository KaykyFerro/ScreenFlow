using ScreenFlow.Core.Room;

namespace ScreenFlow.Core.Presence;

/// <summary>(1.7.0) As regras do status: quando o app põe "Ausente" sozinho e o que cada status silencia.</summary>
public static class PresenceRules
{
    public const int MinIdleMinutes = 1;
    public const int MaxIdleMinutes = 240;
    public const int DefaultIdleMinutes = 10;

    /// <summary>Limita os minutos de inatividade (0 = nunca por inatividade).</summary>
    public static int CleanIdleMinutes(int minutes) => minutes <= 0 ? 0 : Math.Clamp(minutes, MinIdleMinutes, MaxIdleMinutes);

    /// <summary>
    /// O status que vale agora. Só o Disponível vira Ausente sozinho (quem escolheu Não perturbar ou Invisível não é
    /// mexido), e não vira enquanto a pessoa está ocupada sem teclado nem mouse (na voz, transmitindo).
    /// </summary>
    public static UserStatus Effective(UserStatus chosen, TimeSpan idleFor, int idleMinutes, bool busy)
    {
        if (chosen != UserStatus.Available) return chosen;
        var minutes = CleanIdleMinutes(idleMinutes);
        if (minutes == 0 || busy) return UserStatus.Available;
        return idleFor >= TimeSpan.FromMinutes(minutes) ? UserStatus.Idle : UserStatus.Available;
    }

    /// <summary>Não perturbar: sem som nem aviso de mensagem neste PC.</summary>
    public static bool SilencesNotifications(UserStatus status) => status == UserStatus.DoNotDisturb;

    /// <summary>
    /// A atividade que vai para os outros: só com a opção ligada, e nunca com o status Invisível (a pessoa não quer
    /// ser vista) nem sem nome.
    /// </summary>
    public static string? PublishedActivity(bool showActivity, UserStatus status, string? detected)
        => showActivity && status != UserStatus.Invisible && !string.IsNullOrWhiteSpace(detected) ? detected : null;
}

public enum NoticeSource { DirectMessage, ChannelMessage, PersonLive }

/// <summary>(1.7.0) Se um evento da sala vira som, aviso na tela e notificação do Windows.</summary>
public readonly record struct NoticeDecision(bool Sound, bool Toast)
{
    public static NoticeDecision None => new(false, false);
}

public static class NotificationPolicy
{
    /// <summary>
    /// Não perturbar corta tudo; fora dele, cada tipo de aviso pode ser desligado nas configurações. O som segue a
    /// opção "som de mensagem" e só existe para mensagens.
    /// </summary>
    public static NoticeDecision Decide(NoticeSource source, UserStatus status, bool notifyDirect, bool notifyChannel, bool notifyLive, bool messageSounds)
    {
        if (PresenceRules.SilencesNotifications(status)) return NoticeDecision.None;
        return source switch
        {
            NoticeSource.DirectMessage => new NoticeDecision(messageSounds, notifyDirect),
            NoticeSource.ChannelMessage => new NoticeDecision(messageSounds, notifyChannel),
            NoticeSource.PersonLive => new NoticeDecision(false, notifyLive),
            _ => NoticeDecision.None,
        };
    }
}
