using ScreenFlow.Core.Media;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>Como terminou uma tentativa de reabrir o áudio.</summary>
internal readonly record struct AudioAttempt(AudioAttemptState State, Exception? Failure = null)
{
    public static AudioAttempt Succeeded { get; } = new(AudioAttemptState.Succeeded);
    public static AudioAttempt Cancelled { get; } = new(AudioAttemptState.Cancelled);
    public static AudioAttempt Failed(Exception exception) => new(AudioAttemptState.Failed, exception);
}

internal enum AudioAttemptState { Succeeded, Cancelled, Failed }

/// <summary>
/// Reabre a captura ou a saída de áudio com espera crescente (<see cref="RetryBackoff"/>). Fica fora das classes de áudio
/// porque elas são <c>unsafe</c> (FFmpeg) e não podem usar <c>await</c>. As tentativas rodam numa tarefa do pool, nunca
/// na thread de vídeo: falha de áudio não derruba nem atrasa o vídeo.
/// </summary>
internal static class AudioRetry
{
    /// <param name="initialDelayMs">Espera antes da primeira tentativa (o driver ainda está trocando de dispositivo).</param>
    /// <param name="prepare">Roda uma vez antes das tentativas (fecha o que estava aberto). Falso: cancelado, não tenta.</param>
    /// <param name="attempt">Uma tentativa de abrir.</param>
    /// <param name="onRetry">Falhou e vai tentar de novo: (tentativas de novo já feitas, máximo, causa, espera).</param>
    /// <param name="onGiveUp">Acabaram as tentativas: (causa, total de tentativas).</param>
    /// <param name="onRecovered">Abriu depois de falhar: quantas tentativas de novo foram precisas.</param>
    public static async Task RunAsync(int initialDelayMs, Func<bool> prepare, Func<AudioAttempt> attempt,
        Action<int, int, Exception, TimeSpan> onRetry, Action<Exception, int> onGiveUp, Action<int> onRecovered)
    {
        if (initialDelayMs > 0) await Task.Delay(initialDelayMs).ConfigureAwait(false);
        if (!prepare()) return;
        var backoff = new RetryBackoff();
        while (true)
        {
            var result = attempt();
            switch (result.State)
            {
                case AudioAttemptState.Cancelled:
                    return;
                case AudioAttemptState.Succeeded:
                    if (backoff.Retries > 0) onRecovered(backoff.Retries);
                    return;
            }
            var failure = result.Failure!;
            if (!backoff.TryNext(out var wait))
            {
                onGiveUp(failure, backoff.MaxRetries + 1);
                return;
            }
            onRetry(backoff.Retries, backoff.MaxRetries, failure, wait);
            await Task.Delay(wait).ConfigureAwait(false);
        }
    }
}
