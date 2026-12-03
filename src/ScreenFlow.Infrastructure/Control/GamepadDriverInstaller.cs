using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Control;

/// <summary>
/// Instala o driver de gamepad virtual (ViGEmBus) na primeira vez que o host libera um controle. Só baixa do repositório
/// oficial do autor, por HTTPS, confere a assinatura digital (o Windows precisa aceitar e o signatário precisa ser o
/// autor) e roda como administrador (o Windows pede permissão). O app só chama isto depois que o host aceitou o aviso.
/// </summary>
public static class GamepadDriverInstaller
{
    public const string Version = "1.22.0";
    public const string Publisher = "Nefarius Software Solutions";
    public const string SilentArguments = "/quiet /norestart";
    public const long MinBytes = 500_000, MaxBytes = 30_000_000;

    public static Uri Installer { get; } = new($"https://github.com/nefarius/ViGEmBus/releases/download/v{Version}/ViGEmBus_{Version}_x64_x86_arm64.exe");

    /// <summary>Só o arquivo oficial: HTTPS, github.com, repositório do autor.</summary>
    public static bool IsAllowed(Uri url)
        => url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo)
           && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
           && url.AbsolutePath.StartsWith("/nefarius/ViGEmBus/releases/download/", StringComparison.Ordinal)
           && url.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>O serviço do driver existe no Windows.</summary>
    public static bool IsInstalled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ViGEmBus");
            return key is not null;
        }
        catch { return false; }
    }

    public static async Task<string> DownloadAsync(IProgress<double>? progress, CancellationToken token = default)
    {
        if (!IsAllowed(Installer)) throw new InvalidDataException("O link do driver não é o oficial.");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(AppInfo.Name, AppInfo.DisplayVersion));
        var folder = Path.Combine(Path.GetTempPath(), AppInfo.Name + "-gamepad");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileName(Installer.AbsolutePath));
        using var response = await http.GetAsync(Installer, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        // Os downloads do GitHub passam por um redirecionamento: o destino final também precisa ser HTTPS.
        if (response.RequestMessage?.RequestUri is { Scheme: not "https" }) throw new InvalidDataException("O download do driver foi desviado para um endereço sem HTTPS.");
        var total = response.Content.Headers.ContentLength ?? 0;
        if (total > MaxBytes) throw new InvalidDataException("O arquivo do driver veio grande demais.");
        long read = 0;
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var target = File.Create(path);
            var buffer = new byte[128 * 1024];
            int n;
            while ((n = await source.ReadAsync(buffer, token)) > 0)
            {
                read += n;
                if (read > MaxBytes) throw new InvalidDataException("O arquivo do driver veio grande demais.");
                await target.WriteAsync(buffer.AsMemory(0, n), token);
                if (total > 0) progress?.Report(Math.Min(1, read / (double)total));
            }
        }
        catch { TryDelete(path); throw; }
        if (read < MinBytes || (total > 0 && read != total))
        {
            TryDelete(path);
            throw new InvalidDataException("O download do driver veio incompleto. Tente de novo.");
        }
        return path;
    }

    /// <summary>Confere a assinatura digital: válida para o Windows e do autor do driver. Se não conferir, apaga o arquivo.</summary>
    public static string VerifySignature(string path)
    {
        var result = ScreenFlow.Infrastructure.Security.Authenticode.TrustCode(path);
        if (result != 0)
        {
            TryDelete(path);
            throw new InvalidDataException("A assinatura digital do instalador do driver não confere. Ele foi apagado por segurança.");
        }
        string signer;
        try
        {
#pragma warning disable SYSLIB0057
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            signer = certificate.GetNameInfo(X509NameType.SimpleName, false);
        }
        catch (Exception exception)
        {
            TryDelete(path);
            throw new InvalidDataException("Não deu para ler quem assinou o instalador do driver. Ele foi apagado por segurança.", exception);
        }
        if (!signer.StartsWith(Publisher, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(path);
            throw new InvalidDataException($"O instalador do driver foi assinado por \"{signer}\", não pelo autor. Ele foi apagado por segurança.");
        }
        return signer;
    }

    /// <summary>Roda como administrador. <see cref="OperationCanceledException"/> se a pessoa recusar a permissão do Windows.</summary>
    public static async Task<int> InstallAsync(string path, CancellationToken token = default)
    {
        var start = new ProcessStartInfo(path, SilentArguments) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(path)! };
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("O instalador do driver não abriu.");
            await process.WaitForExitAsync(token);
            Log.Info($"Instalador do driver de controle virtual terminou com o código {process.ExitCode}.");
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("A permissão de administrador foi recusada.", exception);
        }
        finally { TryDelete(path); }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }
}
