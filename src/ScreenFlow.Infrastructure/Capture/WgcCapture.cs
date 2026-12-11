using System.Runtime.InteropServices;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace ScreenFlow.Infrastructure.Capture;

/// <summary>
/// Windows.Graphics.Capture: captura monitor ou janela com cursor, direto em textura D3D11.
/// Os frames chegam num pool free-threaded e são copiados na GPU para a textura de trabalho.
/// </summary>
public sealed class WgcCapture : ICaptureSource
{
    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = typeof(ID3D11Texture2D).GUID;

    // Os callbacks do WGC chegam numa thread do pool. O _sync garante que o Dispose espera um callback em andamento
    // (que ainda usa a textura e o crop) e que nenhum callback novo mexe em recursos já descartados.
    private readonly object _sync = new();
    private readonly GpuDevice _gpu;
    private readonly AutoResetEvent _frameReady = new(false);
    private GraphicsCaptureItem? _item;
    private IDirect3DDevice? _winrtDevice;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private CaptureCrop? _crop;
    private ID3D11Texture2D? _texture;
    private TypedEventHandler<Direct3D11CaptureFramePool, object>? _frameHandler;
    private TypedEventHandler<GraphicsCaptureItem, object>? _closedHandler;
    private long _lastTimestampUs;
    private volatile bool _disposed;
    private volatile bool _sizeChanged;
    private volatile bool _lost;

    public WgcCapture(GpuDevice gpu, nint monitorHandle, nint windowHandle, int fps, CaptureArea? area = null)
    {
        area ??= CaptureArea.Default;
        _gpu = gpu;
        try
        {
            _item = windowHandle != 0 ? CreateItemForWindow(windowHandle) : CreateItemForMonitor(monitorHandle);
            _closedHandler = OnItemClosed;
            _item.Closed += _closedHandler;

            _winrtDevice = CreateWinRtDevice(gpu.Device);
            var size = _item.Size;
            _crop = new CaptureCrop(gpu, area, Math.Max(2, size.Width & ~1), Math.Max(2, size.Height & ~1));
            Width = _crop.Width;
            Height = _crop.Height;
            _texture = gpu.CreateTexture(Width, Height, Format.B8G8R8A8_UNorm, BindFlags.RenderTarget | BindFlags.ShaderResource);

            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            _frameHandler = OnFrameArrived;
            _pool.FrameArrived += _frameHandler;
            _session = _pool.CreateCaptureSession(_item);
            TrySet(() => _session.IsCursorCaptureEnabled = area.ShowCursor);
            TrySet(() => _session.IsBorderRequired = false);              // Windows 11
            TrySet(() => _session.MinUpdateInterval = TimeSpan.FromSeconds(1.0 / Math.Max(30, fps))); // Windows 11 24H2
            _session.StartCapture();
            Log.Info($"WGC iniciado: {_item.DisplayName} {_crop.SourceWidth}x{_crop.SourceHeight}"
                     + (_crop.IsWhole ? string.Empty : $", saída {Width}x{Height} com {_crop.MaskCount} área(s) tapada(s)")
                     + (area.ShowCursor ? string.Empty : ", sem cursor"));
        }
        catch
        {
            // Falhou no meio (janela sumiu, device sem suporte): solta o que já foi criado em vez de vazar GPU e handlers.
            Dispose();
            throw;
        }
    }

    public string Backend => "Windows.Graphics.Capture";
    public int Width { get; }
    public int Height { get; }
    public ID3D11Texture2D Texture => _texture ?? throw new ObjectDisposedException(nameof(WgcCapture));
    public bool SizeChanged => _sizeChanged;

    /// <summary>A janela foi fechada ou o monitor sumiu (<c>GraphicsCaptureItem.Closed</c>): recriar não adianta.</summary>
    public bool Lost => _lost;

    public static bool IsSupported
    {
        get
        {
            try { return GraphicsCaptureSession.IsSupported(); }
            catch { return false; }
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _lost = true;
            _frameReady.Set();
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_sync)
        {
            if (_disposed) return;
            using var frame = sender.TryGetNextFrame();
            if (frame is null) return;
            if ((frame.ContentSize.Width & ~1) != _crop!.SourceWidth || (frame.ContentSize.Height & ~1) != _crop.SourceHeight)
            {
                _sizeChanged = true;
                _frameReady.Set();
                return;
            }

            // A superfície WinRT e a interface COM de acesso ao DXGI são objetos nativos: soltos aqui, não pelo coletor.
            using var surface = frame.Surface;
            var access = surface.As<IDirect3DDxgiInterfaceAccess>();
            try
            {
                var iid = Texture2DIid;
                var pointer = access.GetInterface(ref iid);
                using var texture = new ID3D11Texture2D(pointer);
                _crop.Copy(texture, _texture!);
            }
            finally
            {
                Marshal.ReleaseComObject(access);
            }
            Interlocked.Exchange(ref _lastTimestampUs, MediaClock.NowUs);
            _frameReady.Set();
        }
    }

    public bool WaitForFrame(TimeSpan timeout, out long timestampUs)
    {
        var got = _frameReady.WaitOne(timeout);
        timestampUs = Interlocked.Read(ref _lastTimestampUs);
        if (timestampUs == 0) timestampUs = MediaClock.NowUs;
        return got && !_sizeChanged && !_lost;
    }

    private static void TrySet(Action action)
    {
        try { action(); } catch { /* propriedade não existe nesta versão do Windows */ }
    }

    private static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = GraphicsCaptureItemIid;
        var pointer = interop.CreateForWindow(hwnd, ref iid);
        try { return GraphicsCaptureItem.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    private static GraphicsCaptureItem CreateItemForMonitor(nint hmonitor)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = GraphicsCaptureItemIid;
        var pointer = interop.CreateForMonitor(hmonitor, ref iid);
        try { return GraphicsCaptureItem.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    private static IDirect3DDevice CreateWinRtDevice(ID3D11Device device)
    {
        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            // Dentro do lock: um callback em andamento já terminou e os próximos saem logo ao ver _disposed.
            if (_pool is not null && _frameHandler is not null) _pool.FrameArrived -= _frameHandler;
            if (_item is not null && _closedHandler is not null) _item.Closed -= _closedHandler;
        }
        // Fora do lock: descartar o pool pode esperar um callback, que tenta pegar o lock e sai.
        try { _session?.Dispose(); } catch { }
        try { _pool?.Dispose(); } catch { }
        try { _winrtDevice?.Dispose(); } catch { }
        _texture?.Dispose();
        _crop?.Dispose();
        _frameReady.Dispose();
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
        nint CreateForMonitor(nint monitor, ref Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(ref Guid iid);
    }
}

public static class CaptureFactory
{
    /// <summary>Câmera pelo Media Capture; tela por WGC primeiro (inclui cursor e janelas) e DXGI Duplication como reserva.</summary>
    /// <param name="area">Cursor, região e áreas tapadas (não vale para a câmera). No DXGI o cursor nunca aparece.</param>
    public static ICaptureSource Create(GpuDevice gpu, ScreenFlow.Core.CaptureTarget target, ScreenFlow.Core.DisplayMonitor? monitor, int fps, CaptureArea? area = null)
    {
        if (target.Kind == ScreenFlow.Core.CaptureKind.Camera)
            return new CameraCapture(gpu, target.Id, target.Width, target.Height, target.RefreshRateHz > 0 ? target.RefreshRateHz : fps);
        // (1.8.3) Todos os monitores: uma captura por tela, juntas numa imagem só.
        if (monitor is { } all && MonitorLayout.IsAll(all.DeviceName))
            return new MultiMonitorCapture(gpu, MonitorDiscovery.GetMonitors(), fps, area?.ShowCursor ?? true);
        if (WgcCapture.IsSupported)
        {
            try
            {
                return target.Kind == ScreenFlow.Core.CaptureKind.Window
                    ? new WgcCapture(gpu, 0, target.Handle, fps, area)
                    : new WgcCapture(gpu, monitor?.Handle ?? 0, 0, fps, area);
            }
            catch (Exception exception)
            {
                Log.Warn($"Windows.Graphics.Capture falhou, tentando DXGI: {exception.Message}");
                if (target.Kind == ScreenFlow.Core.CaptureKind.Window) throw;
            }
        }
        if (monitor is null) throw new InvalidOperationException("Captura de janela exige Windows 10 1903 ou mais novo.");
        return new DxgiDuplicationCapture(gpu, monitor.DeviceName, area);
    }
}
