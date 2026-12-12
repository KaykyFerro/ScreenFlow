// Peças que o ViewerSession do PC pega do ScreenFlow.Infrastructure (Windows) e que no Android são trocadas por equivalentes.
// Os nomes e namespaces são os mesmos para o ViewerSession.cs ser compilado sem cópia (link no .csproj).
using ScreenFlow.Core.Media;

namespace ScreenFlow.Infrastructure.Network { internal static class AndroidNetworkPlaceholder { } }

namespace ScreenFlow.Infrastructure.Session
{
    /// <summary>No PC ajusta o relógio do Windows e a prioridade; no Android não há o que ajustar.</summary>
    public static class SessionPerformance
    {
        public static IDisposable Request() => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }
}

namespace ScreenFlow.Infrastructure.Rendering
{
    /// <summary>No PC é o player na GPU (D3D11). No Android o vídeo vai direto para a Surface do MediaCodec: nunca existe.</summary>
    public sealed class D3D11VideoPresenter
    {
        public bool Failed => true;
        public nint DevicePointer => 0;
        public void ResetInputs() { }
        public bool Present(nint texture, int arraySlice, int width, int height) => false;
    }
}

namespace ScreenFlow.Infrastructure.Media
{
    public sealed class DecodedFrame
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int Stride { get; init; }
        public required byte[] Pixels { get; init; }
        public long TimestampUs { get; set; }
    }

    public delegate bool GpuFrameHandler(nint texture, int arraySlice, int width, int height);

    public enum DecodeOutcome { None, Cpu, Gpu }
}
