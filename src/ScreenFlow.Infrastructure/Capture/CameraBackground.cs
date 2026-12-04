using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Capture;

/// <summary>(1.7.0) O que fazer com o fundo da câmera.</summary>
public enum CameraEffectMode
{
    None = 0,
    /// <summary>Desfoca tudo o que não é a pessoa.</summary>
    Blur = 1,
    /// <summary>Troca o fundo por uma imagem do PC.</summary>
    Image = 2,
}

/// <summary>
/// O efeito de fundo escolhido, valendo para a câmera ligada agora (muda na hora, sem reiniciar a transmissão). O app
/// preenche daqui a partir das configurações e da tela de transmissão.
/// </summary>
public static class CameraEffects
{
    private static int _mode;
    private static string? _imagePath;
    private static int _version;

    public static CameraEffectMode Mode
    {
        get => (CameraEffectMode)Volatile.Read(ref _mode);
        set
        {
            if (Interlocked.Exchange(ref _mode, (int)value) != (int)value) Interlocked.Increment(ref _version);
        }
    }

    /// <summary>A imagem do fundo (usada no modo <see cref="CameraEffectMode.Image"/>).</summary>
    public static string? ImagePath
    {
        get => Volatile.Read(ref _imagePath);
        set
        {
            if (!string.Equals(Interlocked.Exchange(ref _imagePath, value), value, StringComparison.Ordinal)) Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Sobe a cada mudança (para quem guarda uma cópia, como a imagem já ajustada ao tamanho da câmera).</summary>
    public static int Version => Volatile.Read(ref _version);
}

/// <summary>
/// (1.7.0) Recorta a pessoa do fundo da câmera <b>neste PC</b>, sem serviço externo: um modelo pequeno de segmentação de
/// pessoas (MediaPipe Selfie Segmentation, Apache-2.0, 450 KB, guardado dentro do programa) roda na CPU pelo ONNX Runtime
/// em 256×256, no máximo ~20 vezes por segundo, e a máscara é suavizada no tempo. Depois cada quadro é composto: a
/// pessoa por cima de um fundo desfocado ou de uma imagem. Se o modelo não carregar, o quadro segue sem efeito.
/// Custo medido: <see cref="AverageMs"/>.
/// </summary>
public sealed unsafe class CameraBackgroundProcessor : IDisposable
{
    private const int Side = 256;
    private const int BlurWidth = 160;
    private static readonly TimeSpan SegmentEvery = TimeSpan.FromMilliseconds(50);

    private readonly Func<int, int, byte[]?>? _imageProvider;
    private readonly float[] _input = new float[3 * Side * Side];
    private readonly float[] _mask = new float[Side * Side];
    private readonly float[] _fresh = new float[Side * Side];
    private InferenceSession? _session;
    private string _inputName = "pixel_values";
    private bool _failed;
    private bool _haveMask;
    private long _lastSegment;
    private int _w, _h;
    private int[] _x0 = [];
    private float[] _xf = [];
    private int[] _y0 = [];
    private float[] _yf = [];
    private byte[] _small = [];
    private byte[] _smallTemp = [];
    private byte[]? _image;
    private int _imageVersion = -1;
    private double _averageMs;
    private double _modelMs;
    private long _frames;
    private long _lastLog;

    /// <param name="imageProvider">Devolve a imagem de fundo já no tamanho (largura, altura) do quadro, em BGRA, ou null.</param>
    public CameraBackgroundProcessor(Func<int, int, byte[]?>? imageProvider = null) => _imageProvider = imageProvider;

    /// <summary>Média (ms) do tratamento de um quadro com efeito, modelo incluído.</summary>
    public double AverageMs => _averageMs;

    /// <summary>Média (ms) só da inferência do modelo.</summary>
    public double ModelMs => _modelMs;

    /// <summary>O modelo carregou (ou ainda não foi preciso).</summary>
    public bool Available => !_failed;

    /// <summary>
    /// Copia o quadro BGRA de <paramref name="source"/> para <paramref name="destination"/> e, se há efeito, troca o fundo.
    /// Devolve se o efeito foi aplicado.
    /// </summary>
    public bool Process(byte* source, int sourceStride, int width, int height, byte[] destination, CameraEffectMode mode, int imageVersion)
    {
        var rowBytes = width * 4;
        fixed (byte* dst = destination)
        {
            if (sourceStride == rowBytes) Buffer.MemoryCopy(source, dst, destination.Length, (long)rowBytes * height);
            else
                for (var y = 0; y < height; y++) Buffer.MemoryCopy(source + (long)y * sourceStride, dst + (long)y * rowBytes, rowBytes, rowBytes);
        }
        if (mode == CameraEffectMode.None || _failed || width < 32 || height < 32) return false;

        var started = Stopwatch.GetTimestamp();
        if (!EnsureSession()) return false;
        if (width != _w || height != _h) Prepare(width, height);

        var now = Stopwatch.GetTimestamp();
        if (!_haveMask || Stopwatch.GetElapsedTime(_lastSegment, now) >= SegmentEvery)
        {
            fixed (byte* src = destination) Segment(src, width, height);
            _lastSegment = now;
            var elapsed = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
            _modelMs = _modelMs == 0 ? elapsed : _modelMs * 0.9 + elapsed * 0.1;
        }
        if (!_haveMask) return false;

        byte[]? image = null;
        if (mode == CameraEffectMode.Image)
        {
            if (_imageVersion != imageVersion || _image is null || _image.Length != rowBytes * height)
            {
                _image = _imageProvider?.Invoke(width, height);
                _imageVersion = imageVersion;
            }
            image = _image;
            if (image is null || image.Length != rowBytes * height) mode = CameraEffectMode.Blur; // sem imagem, desfoca
        }

        fixed (byte* dst = destination)
        {
            if (mode == CameraEffectMode.Blur) BuildBlur(dst, width, height);
            Composite(dst, width, height, mode, image);
        }

        var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _averageMs = _averageMs == 0 ? total : _averageMs * 0.95 + total * 0.05;
        _frames++;
        if (_frames == 150 || (_frames > 0 && _frames % 3000 == 0 && Environment.TickCount64 - _lastLog > 60_000))
        {
            _lastLog = Environment.TickCount64;
            Log.Info($"Fundo da câmera ({mode}): {_averageMs:0.0} ms por quadro em {width}×{height}, modelo {_modelMs:0.0} ms.");
        }
        return true;
    }

    private bool EnsureSession()
    {
        if (_session is not null) return true;
        try
        {
            using var stream = typeof(CameraBackgroundProcessor).Assembly.GetManifestResourceStream("selfie_segmentation.onnx")
                ?? throw new InvalidOperationException("O modelo de recorte não está no programa.");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            using var options = new SessionOptions
            {
                IntraOpNumThreads = 1,
                InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            };
            _session = new InferenceSession(memory.ToArray(), options);
            _inputName = _session.InputMetadata.Keys.First();
            Log.Info("Fundo da câmera: modelo de recorte de pessoa carregado (CPU).");
            return true;
        }
        catch (Exception exception)
        {
            _failed = true;
            Log.Warn($"Fundo da câmera indisponível (o modelo não abriu): {exception.Message}");
            return false;
        }
    }

    private void Prepare(int width, int height)
    {
        _w = width;
        _h = height;
        _x0 = new int[width];
        _xf = new float[width];
        _y0 = new int[height];
        _yf = new float[height];
        // Cada pixel do quadro cai entre quatro da máscara (interpolação bilinear).
        for (var x = 0; x < width; x++)
        {
            var p = Math.Clamp((x + 0.5f) * Side / width - 0.5f, 0, Side - 1.001f);
            _x0[x] = (int)p;
            _xf[x] = p - _x0[x];
        }
        for (var y = 0; y < height; y++)
        {
            var p = Math.Clamp((y + 0.5f) * Side / height - 0.5f, 0, Side - 1.001f);
            _y0[y] = (int)p;
            _yf[y] = p - _y0[y];
        }
        var smallHeight = Math.Max(2, height * BlurWidth / width);
        _small = new byte[BlurWidth * smallHeight * 4];
        _smallTemp = new byte[_small.Length];
    }

    /// <summary>Reduz o quadro para 256×256 (RGB, 0–1), roda o modelo e mistura a máscara nova com a anterior.</summary>
    private void Segment(byte* frame, int width, int height)
    {
        const int plane = Side * Side;
        for (var y = 0; y < Side; y++)
        {
            var row = frame + (long)Math.Min(height - 1, (y * 2 + 1) * height / (Side * 2)) * width * 4;
            for (var x = 0; x < Side; x++)
            {
                var p = row + Math.Min(width - 1, (x * 2 + 1) * width / (Side * 2)) * 4;
                var i = y * Side + x;
                _input[i] = p[2] * (1f / 255f);
                _input[plane + i] = p[1] * (1f / 255f);
                _input[2 * plane + i] = p[0] * (1f / 255f);
            }
        }
        try
        {
            var tensor = new DenseTensor<float>(_input, [1, 3, Side, Side]);
            using var results = _session!.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
            var output = results.First().AsEnumerable<float>().ToArray();
            if (output.Length < plane) return;
            for (var i = 0; i < plane; i++) _fresh[i] = Math.Clamp(output[i], 0f, 1f);
        }
        catch (Exception exception)
        {
            _failed = true;
            Log.Warn($"Fundo da câmera parou (o modelo falhou): {exception.Message}");
            return;
        }
        if (!_haveMask) Array.Copy(_fresh, _mask, plane);
        else
            for (var i = 0; i < plane; i++) _mask[i] = _mask[i] * 0.4f + _fresh[i] * 0.6f; // suaviza no tempo: sem piscar na borda
        _haveMask = true;
    }

    /// <summary>O fundo desfocado: o quadro reduzido para 160 de largura e borrado, que é ampliado de novo na composição.</summary>
    private void BuildBlur(byte* frame, int width, int height)
    {
        var smallHeight = _small.Length / (BlurWidth * 4);
        fixed (byte* small = _small)
        fixed (byte* temp = _smallTemp)
        {
            for (var y = 0; y < smallHeight; y++)
            {
                var sy0 = y * height / smallHeight;
                var sy1 = Math.Max(sy0 + 1, (y + 1) * height / smallHeight);
                for (var x = 0; x < BlurWidth; x++)
                {
                    var sx0 = x * width / BlurWidth;
                    var sx1 = Math.Max(sx0 + 1, (x + 1) * width / BlurWidth);
                    int b = 0, g = 0, r = 0, n = 0;
                    // Quatro amostras por bloco bastam para o fundo desfocado.
                    for (var k = 0; k < 4; k++)
                    {
                        var px = frame + ((long)(sy0 + (sy1 - sy0) * (k >> 1) / 2) * width + sx0 + (sx1 - sx0) * (k & 1) / 2) * 4;
                        b += px[0]; g += px[1]; r += px[2]; n++;
                    }
                    var o = (y * BlurWidth + x) * 4;
                    small[o] = (byte)(b / n); small[o + 1] = (byte)(g / n); small[o + 2] = (byte)(r / n); small[o + 3] = 255;
                }
            }
            // Três borrões de caixa (raio 2) em cada direção ≈ borrão gaussiano forte.
            for (var pass = 0; pass < 3; pass++)
            {
                BoxBlur(small, temp, BlurWidth, smallHeight, horizontal: true);
                BoxBlur(temp, small, BlurWidth, smallHeight, horizontal: false);
            }
        }
    }

    private static void BoxBlur(byte* source, byte* target, int width, int height, bool horizontal)
    {
        const int radius = 2;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                int b = 0, g = 0, r = 0, n = 0;
                for (var d = -radius; d <= radius; d++)
                {
                    var sx = horizontal ? Math.Clamp(x + d, 0, width - 1) : x;
                    var sy = horizontal ? y : Math.Clamp(y + d, 0, height - 1);
                    var p = source + (sy * width + sx) * 4;
                    b += p[0]; g += p[1]; r += p[2]; n++;
                }
                var o = target + (y * width + x) * 4;
                o[0] = (byte)(b / n); o[1] = (byte)(g / n); o[2] = (byte)(r / n); o[3] = 255;
            }
    }

    /// <summary>Compõe: onde a máscara diz "pessoa" o quadro fica como está; no resto entra o fundo (borrado ou imagem).</summary>
    private void Composite(byte* frame, int width, int height, CameraEffectMode mode, byte[]? image)
    {
        var smallHeight = _small.Length / (BlurWidth * 4);
        var frameAddress = (nint)frame;
        fixed (byte* small = _small)
        fixed (byte* imageBytes = image)
        fixed (float* mask = _mask)
        fixed (int* x0s = _x0)
        fixed (float* xfs = _xf)
        {
            var smallAddress = (nint)small;
            var imageAddress = (nint)imageBytes;
            var maskAddress = (nint)mask;
            var x0Address = (nint)x0s;
            var xfAddress = (nint)xfs;
            Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, y =>
            {
                var row = (byte*)frameAddress + (long)y * width * 4;
                var m = (float*)maskAddress;
                var xs = (int*)x0Address;
                var xf = (float*)xfAddress;
                var top = m + _y0[y] * Side;
                var bottom = top + Side;
                var fy = _yf[y];
                var sy = Math.Clamp((y + 0.5f) * smallHeight / height - 0.5f, 0, smallHeight - 1.001f);
                var sy0 = (int)sy;
                var syf = sy - sy0;
                for (var x = 0; x < width; x++)
                {
                    var i = xs[x];
                    var fx = xf[x];
                    var a = (top[i] * (1 - fx) + top[i + 1] * fx) * (1 - fy) + (bottom[i] * (1 - fx) + bottom[i + 1] * fx) * fy;
                    // Curva que firma o miolo e suaviza só a borda (a máscara do modelo é macia demais).
                    a = a <= 0.25f ? 0f : a >= 0.75f ? 1f : (a - 0.25f) * 2f;
                    a = a * a * (3 - 2 * a);
                    if (a >= 0.995f) continue;
                    var p = row + x * 4;
                    byte b0, g0, r0;
                    if (mode == CameraEffectMode.Image)
                    {
                        var q = (byte*)imageAddress + ((long)y * width + x) * 4;
                        b0 = q[0]; g0 = q[1]; r0 = q[2];
                    }
                    else
                    {
                        var px = Math.Clamp((x + 0.5f) * BlurWidth / width - 0.5f, 0, BlurWidth - 1.001f);
                        var ix = (int)px;
                        var fxs = px - ix;
                        var s = (byte*)smallAddress;
                        var p00 = s + (sy0 * BlurWidth + ix) * 4;
                        var p01 = p00 + 4;
                        var p10 = p00 + BlurWidth * 4;
                        var p11 = p10 + 4;
                        b0 = (byte)((p00[0] * (1 - fxs) + p01[0] * fxs) * (1 - syf) + (p10[0] * (1 - fxs) + p11[0] * fxs) * syf);
                        g0 = (byte)((p00[1] * (1 - fxs) + p01[1] * fxs) * (1 - syf) + (p10[1] * (1 - fxs) + p11[1] * fxs) * syf);
                        r0 = (byte)((p00[2] * (1 - fxs) + p01[2] * fxs) * (1 - syf) + (p10[2] * (1 - fxs) + p11[2] * fxs) * syf);
                    }
                    p[0] = (byte)(b0 + (p[0] - b0) * a);
                    p[1] = (byte)(g0 + (p[1] - g0) * a);
                    p[2] = (byte)(r0 + (p[2] - r0) * a);
                }
            });
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }
}
