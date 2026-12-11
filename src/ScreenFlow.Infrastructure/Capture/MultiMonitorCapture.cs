using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ScreenFlow.Infrastructure.Capture;

/// <summary>
/// (1.8.3) Todos os monitores numa transmissão só: uma captura por monitor, cada uma copiada na posição que o monitor tem
/// no Windows para uma textura que cobre a área de trabalho inteira (<see cref="MonitorLayout.BoundingBox"/>). Tudo na GPU.
/// O encoder e a conversão de cor veem uma fonte comum; o tamanho final vem do <see cref="Resolution.FitToPixels"/>.
/// </summary>
public sealed class MultiMonitorCapture : ICaptureSource
{
    private readonly GpuDevice _gpu;
    private readonly List<(ICaptureSource Source, int X, int Y)> _parts = [];
    private ID3D11Texture2D? _whole;   // a imagem de todos os monitores, antes do recorte (null quando não há recorte)
    private CaptureCrop? _crop;
    private readonly int _fullWidth;
    private readonly int _fullHeight;
    private bool _disposed;

    public MultiMonitorCapture(GpuDevice gpu, IReadOnlyList<DisplayMonitor> monitors, int fps, CaptureArea? area)
    {
        _gpu = gpu;
        area ??= CaptureArea.Default;
        var box = MonitorLayout.BoundingBox(monitors);
        Width = _fullWidth = box.Width;
        Height = _fullHeight = box.Height;
        try
        {
            // Cada tela sai inteira e com cursor conforme a escolha; o recorte e as áreas tapadas valem para a imagem junta.
            var partArea = new CaptureArea(ShowCursor: area.ShowCursor);
            foreach (var monitor in monitors.Where(m => m is { Width: > 0, Height: > 0 }))
            {
                var target = CaptureTarget.FromMonitor(monitor);
                var (x, y) = MonitorLayout.OffsetOf(monitor, monitors);
                _parts.Add((CaptureFactory.Create(gpu, target, monitor, fps, partArea), x, y));
            }
            _whole = gpu.CreateTexture(Width, Height, Format.B8G8R8A8_UNorm, BindFlags.RenderTarget | BindFlags.ShaderResource);
            using (var view = gpu.Device.CreateRenderTargetView(_whole))
                gpu.Context.ClearRenderTargetView(view, new Color4(0, 0, 0, 1)); // o que não é monitor fica preto
            _crop = new CaptureCrop(gpu, area, Width, Height);
            if (_crop.IsWhole && _crop.Width == Width && _crop.Height == Height)
            {
                Texture = _whole; // sem recorte: o encoder lê a própria imagem junta
                _whole = null;
            }
            else
            {
                Width = _crop.Width;
                Height = _crop.Height;
                Texture = gpu.CreateTexture(Width, Height, Format.B8G8R8A8_UNorm, BindFlags.RenderTarget | BindFlags.ShaderResource);
                _crop.Copy(_whole, Texture);
            }
            Backend = $"{_parts[0].Source.Backend} × {_parts.Count} monitores";
            Log.Info($"Todos os monitores: {_parts.Count} telas numa imagem de {Width}x{Height}.");
        }
        catch
        {
            // Falhou numa das telas (outra GPU, monitor desligando): solta as que já abriram.
            foreach (var part in _parts) part.Source.Dispose();
            _parts.Clear();
            Texture?.Dispose();
            _whole?.Dispose();
            _crop?.Dispose();
            throw;
        }
    }

    public string Backend { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public ID3D11Texture2D Texture { get; } = null!;

    public bool SizeChanged => _parts.Any(p => p.Source.SizeChanged);

    /// <summary>Uma das telas sumiu: a imagem junta tudo, então a transmissão pede uma captura nova (ou desiste, como com uma tela só).</summary>
    public bool Lost => _parts.Any(p => p.Source.Lost);

    public bool WaitForFrame(TimeSpan timeout, out long timestampUs)
    {
        timestampUs = MediaClock.NowUs;
        if (_disposed) return false;
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            var any = false;
            foreach (var (source, x, y) in _parts)
            {
                if (!source.WaitForFrame(TimeSpan.Zero, out var stamp)) continue;
                any = true;
                timestampUs = stamp;
                var width = Math.Min(source.Width, _fullWidth - x);
                var height = Math.Min(source.Height, _fullHeight - y);
                if (width <= 0 || height <= 0) continue;
                _gpu.Context.CopySubresourceRegion(_whole ?? Texture, 0, (uint)x, (uint)y, 0, source.Texture, 0, new Box(0, 0, 0, width, height, 1));
            }
            if (any)
            {
                if (_whole is not null) _crop!.Copy(_whole, Texture);
                return true;
            }
            if (SizeChanged || Lost || _disposed || Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(1);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var part in _parts) part.Source.Dispose();
        _parts.Clear();
        Texture.Dispose();
        _whole?.Dispose();
        _crop?.Dispose();
    }
}
