using System.Runtime.InteropServices;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Room;

/// <summary>
/// (1.7.0) Cancelamento de ruído do microfone com o RNNoise (Xiph, licença BSD-3, rede neural pequena que roda na CPU,
/// sem serviço externo). Trabalha em blocos de 10 ms a 48 kHz mono, o mesmo formato da voz do ScreenFlow, então um
/// quadro de 20 ms são dois blocos. A DLL nativa vem no pacote YellowDogMan.RRNoise.NET (só o rnnoise.dll é usado, a
/// chamada é feita aqui). Se a DLL não carregar, o microfone segue sem o filtro e o motivo vai para o log.
/// </summary>
public sealed class NoiseSuppressor : IDisposable
{
    /// <summary>Amostras por bloco do RNNoise (10 ms a 48 kHz).</summary>
    public const int BlockSamples = 480;

    // O RNNoise espera amostras na escala de 16 bits (±32768), não de −1 a 1.
    private const float Scale = 32768f;

    private readonly float[] _block = new float[BlockSamples];
    private IntPtr _state;

    public NoiseSuppressor()
    {
        try { _state = rnnoise_create(IntPtr.Zero); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Log.Warn($"Cancelamento de ruído indisponível (RNNoise não carregou): {exception.Message}");
            _state = IntPtr.Zero;
        }
    }

    /// <summary>O filtro está funcionando (a DLL carregou).</summary>
    public bool Available => _state != IntPtr.Zero;

    /// <summary>
    /// Limpa o quadro no lugar. O tamanho tem de ser múltiplo de <see cref="BlockSamples"/>; o que sobrar no fim (nunca
    /// acontece com os quadros da voz) fica como está. Devolve a chance de ser voz (0 a 1) do último bloco, ou 0.
    /// </summary>
    public float Process(Span<float> frame)
    {
        if (_state == IntPtr.Zero) return 0;
        var voice = 0f;
        for (var offset = 0; offset + BlockSamples <= frame.Length; offset += BlockSamples)
        {
            var slice = frame.Slice(offset, BlockSamples);
            for (var i = 0; i < BlockSamples; i++) _block[i] = Math.Clamp(slice[i], -1f, 1f) * Scale;
            unsafe
            {
                fixed (float* block = _block) voice = rnnoise_process_frame(_state, block, block);
            }
            for (var i = 0; i < BlockSamples; i++) slice[i] = _block[i] * (1f / Scale);
        }
        return voice;
    }

    public void Dispose()
    {
        var state = _state;
        _state = IntPtr.Zero;
        if (state != IntPtr.Zero) rnnoise_destroy(state);
    }

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern void rnnoise_destroy(IntPtr state);

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe float rnnoise_process_frame(IntPtr state, float* output, float* input);
}
