using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>
/// (1.8.3) Abre uma saída de som do Windows. O app tem três saídas independentes (voz da chamada, avisos e transmissões);
/// cada uma passa por aqui com o id da saída que a pessoa escolheu e a sua <see cref="AudioRole"/>, que vira uma entrada própria
/// (com volume próprio) no misturador do Windows. Sem escolha, ou se a escolhida não está ligada (fone desconectado), cai na
/// padrão do Windows em vez de ficar muda; se a saída com sessão própria não abrir, cai no <see cref="WasapiOut"/> comum.
/// </summary>
public static class AudioOutputs
{
    private static readonly Guid VoiceSession = new("5c1f6a52-6d3a-4b6e-9d1c-2f7a0e5b1a01");
    private static readonly Guid NotificationSession = new("5c1f6a52-6d3a-4b6e-9d1c-2f7a0e5b1a02");
    private static readonly Guid StreamSession = new("5c1f6a52-6d3a-4b6e-9d1c-2f7a0e5b1a03");

    public static Guid SessionOf(AudioRole role) => role switch
    {
        AudioRole.Voice => VoiceSession,
        AudioRole.Notifications => NotificationSession,
        _ => StreamSession,
    };

    public static string NameOf(AudioRole role) => role switch
    {
        AudioRole.Voice => "ScreenFlow · Voz da chamada",
        AudioRole.Notifications => "ScreenFlow · Avisos",
        _ => "ScreenFlow · Transmissões",
    };

    /// <summary>Abre, inicia e começa a tocar <paramref name="source"/>. Quem chama guarda o resultado e descarta no fim.</summary>
    /// <param name="speakerId">Id do Windows da saída; null = a padrão.</param>
    /// <param name="latencyMs">Latência pedida ao WASAPI (modo compartilhado, por eventos).</param>
    /// <param name="what">Para o registro: "a voz", "os avisos"…</param>
    public static IWavePlayer Start(ISampleProvider source, string? speakerId, int latencyMs, string what, AudioRole role)
    {
        var device = FindDevice(speakerId, what);
        var wave = source.ToWaveProvider();
        SessionWasapiOut? own = null;
        try
        {
            own = new SessionWasapiOut(device, SessionOf(role), NameOf(role), latencyMs);
            own.Init(wave);
            own.Play();
            own.OwnsDevice = true;
            return own;
        }
        catch (Exception exception)
        {
            Log.Warn($"Saída com sessão própria para {what} não abriu ({exception.Message}); usando a saída comum do Windows.");
            try { own?.Dispose(); } catch { }
        }
        var plain = new WasapiOut(device, AudioClientShareMode.Shared, true, latencyMs);
        plain.Init(wave);
        plain.Play();
        return plain;
    }

    private static MMDevice FindDevice(string? speakerId, string what)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (speakerId is { Length: > 0 } id)
        {
            try
            {
                var device = enumerator.GetDevice(id);
                if (device.State == DeviceState.Active) return device;
                Log.Info($"A saída escolhida para {what} não está ligada; usando a padrão do Windows.");
            }
            catch (Exception exception) { Log.Info($"A saída escolhida para {what} não está disponível ({exception.Message}); usando a padrão do Windows."); }
        }
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }
}
