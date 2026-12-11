using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;
using ScreenFlow.Core;
using ScreenFlow.Core.Chat;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.7.2) GIFs e figurinhas da web pelo KLIPY: busca, miniaturas e o download do arquivo que vai para o chat (o arquivo
/// segue pelo próprio ScreenFlow, então quem recebe não precisa de internet nem de chave). A chave é da pessoa e nunca
/// aparece nos registros.
/// </summary>
public static class KlipyService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly Dictionary<Uri, BitmapSource> Thumbnails = [];
    private const int MaxThumbnails = 300;
    private const long MaxThumbnailBytes = 3 * 1024 * 1024;

    static KlipyService() => Http.DefaultRequestHeaders.UserAgent.ParseAdd($"ScreenFlow/{AppInfo.DisplayVersion}");

    /// <summary>Tem chave para buscar: a que a pessoa colou ou, sem ela, a do ScreenFlow (1.8.3).</summary>
    public static bool HasKey => ActiveKey() is not null;

    /// <summary>A pessoa colou a própria chave (então pode voltar para a do ScreenFlow).</summary>
    public static bool HasOwnKey => KlipyApi.IsValidKey(AppServices.Settings.Current.KlipyApiKey);

    private static string? ActiveKey()
        => HasOwnKey ? AppServices.Settings.Current.KlipyApiKey : KlipyApi.IsValidKey(KlipyApi.BuiltInKey) ? KlipyApi.BuiltInKey : null;

    /// <summary>Guarda a chave colada (só se tiver cara de chave). Devolve se guardou.</summary>
    public static bool SaveKey(string key)
    {
        key = key.Trim();
        if (!KlipyApi.IsValidKey(key)) return false;
        AppServices.Settings.Current.KlipyApiKey = key;
        AppServices.Settings.Save();
        return true;
    }

    public static void ForgetKey()
    {
        AppServices.Settings.Current.KlipyApiKey = null;
        AppServices.Settings.Save();
    }

    private static string CustomerId()
    {
        var settings = AppServices.Settings.Current;
        if (settings.KlipyCustomerId is not { Length: > 0 } id)
        {
            id = Guid.NewGuid().ToString("N");
            settings.KlipyCustomerId = id;
            AppServices.Settings.Save();
        }
        return id;
    }

    /// <summary>Os em alta (sem busca) ou o resultado da busca. Erros saem como <see cref="InvalidOperationException"/> com uma frase pronta.</summary>
    public static async Task<KlipyPage> SearchAsync(KlipyKind kind, string? query, int page, CancellationToken token)
    {
        if (ActiveKey() is not { } key)
            throw new InvalidOperationException("Cole a sua chave do KLIPY para buscar.");
        var locale = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        var uri = KlipyApi.SearchUri(key, kind, query, page, CustomerId(), locale);
        try
        {
            using var response = await Http.GetAsync(uri, token);
            var json = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode && !json.TrimStart().StartsWith('{'))
                throw new InvalidOperationException($"O KLIPY respondeu com erro ({(int)response.StatusCode}). Tente de novo daqui a pouco.");
            return KlipyApi.Parse(json);
        }
        catch (HttpRequestException exception)
        {
            // A mensagem do .NET não traz a URL (que tem a chave), mas o registro fica só com o tipo do erro.
            Log.Warn($"KLIPY: falha na busca ({exception.HttpRequestError}).");
            throw new InvalidOperationException("Sem conexão com o KLIPY. Confira a internet deste PC.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("O KLIPY mandou uma resposta que o app não entendeu.");
        }
    }

    /// <summary>A miniatura da grade (com cache na memória). Null se não deu para baixar ou abrir.</summary>
    public static async Task<BitmapSource?> ThumbnailAsync(Uri uri, CancellationToken token)
    {
        if (Thumbnails.TryGetValue(uri, out var cached)) return cached;
        if (!KlipyApi.IsKlipyUrl(uri)) return null;
        try
        {
            var bytes = await DownloadAsync(uri, MaxThumbnailBytes, token);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 160;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            if (Thumbnails.Count >= MaxThumbnails) Thumbnails.Clear();
            Thumbnails[uri] = image;
            return image;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            Log.Debug($"KLIPY: miniatura não abriu ({exception.GetType().Name}).");
            return null;
        }
    }

    /// <summary>Baixa o GIF ou a figurinha para uma pasta temporária do app e devolve o caminho (para anexar no chat).</summary>
    public static async Task<string> DownloadForChatAsync(KlipyItem item, CancellationToken token)
    {
        if (!KlipyApi.IsKlipyUrl(item.File)) throw new InvalidOperationException("Endereço de arquivo inesperado.");
        var bytes = await DownloadAsync(item.File, KlipyApi.MaxFileBytes, token);
        var extension = Path.GetExtension(item.File.AbsolutePath).ToLowerInvariant() is ".png" ? ".png" : ".gif";
        var folder = Path.Combine(Path.GetTempPath(), "ScreenFlow", "klipy");
        Directory.CreateDirectory(folder);
        // O nome vem só de letras e números do slug (nada de caminho vindo de fora).
        var safe = new string(item.Slug.Where(char.IsAsciiLetterOrDigit).Take(40).ToArray());
        var path = Path.Combine(folder, $"{(safe.Length > 0 ? safe : "klipy")}-{Guid.NewGuid().ToString("N")[..8]}{extension}");
        await File.WriteAllBytesAsync(path, bytes, token);
        return path;
    }

    private static async Task<byte[]> DownloadAsync(Uri uri, long maxBytes, CancellationToken token)
    {
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidOperationException("Arquivo grande demais.");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new InvalidOperationException("Arquivo grande demais.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
