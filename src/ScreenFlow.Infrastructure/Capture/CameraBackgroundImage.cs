using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Capture;

/// <summary>
/// (1.7.0) A imagem de fundo da câmera, ajustada ao tamanho do quadro (preenche tudo e corta o que sobrar, como "cobrir"),
/// em BGRA. Só arquivos de imagem comuns e de tamanho razoável; qualquer problema vira "sem imagem" (o efeito desfoca).
/// </summary>
public static class CameraBackgroundImage
{
    /// <summary>Maior arquivo aceito (um fundo não precisa de mais).</summary>
    public const long MaxFileBytes = 25 * 1024 * 1024;

    /// <summary>Maior lado aceito, em pixels (protege contra imagens gigantes que gastariam toda a memória).</summary>
    public const int MaxSide = 8192;

    public static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif"];

    /// <summary>O fundo escolhido nas configurações, no tamanho pedido; null sem imagem ou se não abriu.</summary>
    public static byte[]? Load(int width, int height) => Load(CameraEffects.ImagePath, width, height);

    public static byte[]? Load(string? path, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(path) || width < 2 || height < 2) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes || !Extensions.Contains(info.Extension.ToLowerInvariant())) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var source = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (source.Width is < 1 or > MaxSide || source.Height is < 1 or > MaxSide) return null;
            using var target = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(target))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                var scale = Math.Max(width / (double)source.Width, height / (double)source.Height);
                var w = source.Width * scale;
                var h = source.Height * scale;
                graphics.DrawImage(source, (float)((width - w) / 2), (float)((height - h) / 2), (float)w, (float)h);
            }
            var data = target.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bytes = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * width * 4, width * 4);
                return bytes;
            }
            finally { target.UnlockBits(data); }
        }
        catch (Exception exception)
        {
            Log.Warn($"Imagem de fundo da câmera não abriu: {exception.Message}");
            return null;
        }
    }
}
