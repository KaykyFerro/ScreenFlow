using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>
/// (1.8.3) Abre uma saída de som do Windows. O app tem três saídas independentes (voz da chamada, avisos e transmissões);
/// cada uma passa por aqui com o id da saída que a pessoa escolheu. Sem escolha, ou se a escolhida não está ligada
/// (fone desconectado), cai na padrão do Windows em vez de ficar muda.
/// </summary>
public static class AudioOutputs
{
    /// <param name="speakerId">Id do Windows da saída; null = a padrão.</param>
    /// <param name="latencyMs">Latência pedida ao WASAPI (modo compartilhado, por eventos).</param>
    /// <param name="what">Para o registro: "a voz", "os avisos"…</param>
    public static WasapiOut Open(string? speakerId, int latencyMs, string what)
    {
        if (speakerId is { Length: > 0 } id)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(id);
                if (device.State == DeviceState.Active) return new WasapiOut(device, AudioClientShareMode.Shared, true, latencyMs);
                Log.Info($"A saída escolhida para {what} não está ligada; usando a padrão do Windows.");
            }
            catch (Exception exception) { Log.Info($"A saída escolhida para {what} não está disponível ({exception.Message}); usando a padrão do Windows."); }
        }
        return new WasapiOut(AudioClientShareMode.Shared, true, latencyMs);
    }
}
