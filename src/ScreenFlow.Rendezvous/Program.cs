using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using ScreenFlow.Core.PrivateNetwork.Rendezvous;
using ScreenFlow.Rendezvous;
using P = ScreenFlow.Core.PrivateNetwork.Rendezvous.RendezvousProtocol;

// "--health": verificação de saúde do contêiner (a imagem do ASP.NET não tem curl nem wget). Pergunta ao próprio servidor e sai 0/1.
if (args.Contains("--health")) return await HealthCheck.RunAsync(Environment.GetEnvironmentVariable);

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Information);
var options = RendezvousConfig.FromEnvironment(Environment.GetEnvironmentVariable, out var configProblems);
foreach (var problem in configProblems) Console.Error.WriteLine($"[config] {problem}");
if (options.Misconfigured)
{
    Console.Error.WriteLine("[config] Configuração inválida: o servidor não vai subir. Corrija e reinicie.");
    return 1;
}
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<RendezvousHub>();
// Atrás de um proxy TLS (Caddy/nginx) o endereço real vem no X-Forwarded-For; só confia nele se o proxy for local.
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
    // Só o último salto (o que o Caddy acrescentou) vale: um X-Forwarded-For forjado pelo cliente não burla o limite por IP.
    o.ForwardLimit = 1;
    foreach (var proxy in RendezvousConfig.TrustedProxies(Environment.GetEnvironmentVariable)) o.KnownProxies.Add(proxy);
});

var app = builder.Build();
app.UseForwardedHeaders();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
RendezvousEndpoints.Map(app, app.Services.GetRequiredService<RendezvousHub>(), options);
app.Run();
return 0;

/// <summary>O teste de saúde do contêiner: GET /health no próprio servidor (porta de ASPNETCORE_HTTP_PORTS, padrão 8080).</summary>
public static class HealthCheck
{
    public static async Task<int> RunAsync(Func<string, string?> env)
    {
        var port = int.TryParse(env("ASPNETCORE_HTTP_PORTS")?.Split(';', ',')[0], out var p) && p is > 0 and < 65536 ? p : 8080;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var body = await http.GetStringAsync($"http://127.0.0.1:{port}/health").ConfigureAwait(false);
            return body.Trim() == "ok" ? 0 : 1;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return 1; }
    }
}

/// <summary>As rotas do servidor (separadas do Program para os testes subirem o mesmo servidor).</summary>
public static class RendezvousEndpoints
{
    public static void Map(WebApplication app, RendezvousHub hub, RendezvousOptions options)
    {
        app.MapGet("/health", () => Results.Text("ok\n"));
        // Métricas no formato do Prometheus, só para quem está na própria máquina (ou na rede do compose, se liberado).
        app.MapGet("/metrics", (HttpContext context) =>
        {
            if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) && !RendezvousConfig.MetricsAllowed(ip)) return Results.NotFound();
            var text = new StringBuilder()
                .Append("screenflow_rendezvous_connections ").Append(hub.Connections).Append('\n')
                .Append("screenflow_rendezvous_hosts ").Append(hub.Hosts).Append('\n')
                .Append("screenflow_rendezvous_guests ").Append(hub.Guests).Append('\n')
                .Append("screenflow_rendezvous_signals_total ").Append(hub.SignalsRelayed).Append('\n')
                .Append("screenflow_rendezvous_rejected_total ").Append(hub.Rejected).Append('\n');
            return Results.Text(text.ToString(), "text/plain; version=0.0.4");
        });
        app.Map("/v1", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 426; return; }
            var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (!hub.TryAdmit(address)) { context.Response.StatusCode = 429; return; }
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var peer = new WebSocketPeer(socket, address);
                await peer.RunAsync(hub, options.IdleTimeout, context.RequestAborted);
            }
            finally { hub.Release(address); }
        });
    }
}

/// <summary>Uma conexão WebSocket: lê mensagens inteiras (até 8 KiB), manda uma por vez, fecha por inatividade.</summary>
internal sealed class WebSocketPeer(WebSocket socket, IPAddress address) : IRvPeer
{
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _closed = new();

    public string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
    public IPAddress Address => address;

    public async ValueTask SendAsync(RvMessage message)
    {
        if (_closed.IsCancellationRequested || socket.State != WebSocketState.Open) return;
        var bytes = P.Serialize(message);
        await _send.WaitAsync().ConfigureAwait(false);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, _closed.Token).ConfigureAwait(false); }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException) { _closed.Cancel(); }
        finally { _send.Release(); }
    }

    public void Close(string reason)
    {
        if (_closed.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            try { await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
            // Dá tempo de o cliente ler o erro e responder o fechamento; cancelar já abortaria a conexão (RST) e o erro se perderia.
            _closed.CancelAfter(TimeSpan.FromSeconds(2));
        });
    }

    public async Task RunAsync(RendezvousHub hub, TimeSpan idle, CancellationToken aborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, _closed.Token);
        await SendAsync(hub.Connect(this)).ConfigureAwait(false);
        var buffer = new byte[P.MaxMessageBytes];
        try
        {
            while (!linked.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                timeout.CancelAfter(idle);
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (length >= buffer.Length) { await SendAsync(new RvMessage { T = P.Types.Error, Code = P.Errors.TooLarge }).ConfigureAwait(false); return; }
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                    length += result.Count;
                } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) { await hub.HandleAsync(this, null).ConfigureAwait(false); continue; }
                await hub.HandleAsync(this, P.Parse(buffer.AsSpan(0, length))).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException) { }
        finally
        {
            hub.Disconnect(this);
            _closed.Cancel();
        }
    }
}

/// <summary>Lê a configuração do ambiente. Nada de segredo no código: o segredo TURN vem de variável ou de arquivo (Docker secret).</summary>
public static class RendezvousConfig
{
    public static RendezvousOptions FromEnvironment(Func<string, string?> env, out List<string> problems)
    {
        problems = [];
        var stun = Split(env("RV_STUN_URLS")).Where(u => TurnRestCredentials.ParseStunUrl(u) is not null).ToList();
        var turn = new List<(string, string)>();
        foreach (var item in Split(env("RV_TURN_URLS")))
        {
            // "turn:turn1.exemplo.com.br:3478#sa-east"
            var parts = item.Split('#', 2);
            if (TurnRestCredentials.ParseUrl(parts[0]) is null) { problems.Add($"RV_TURN_URLS: endereço TURN inválido ou não-UDP: {parts[0]}"); continue; }
            turn.Add((parts[0], parts.Length > 1 ? parts[1] : ""));
        }
        byte[]? secret = null;
        var secretText = env("RV_TURN_SECRET");
        var misconfigured = false;
        if (string.IsNullOrEmpty(secretText) && env("RV_TURN_SECRET_FILE") is { Length: > 0 } file)
        {
            // Arquivo de segredo configurado e ilegível: não sobe (sem segredo o relay não pode ser oferecido com segurança).
            try { secretText = File.ReadAllText(file).Trim(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add($"RV_TURN_SECRET_FILE ({file}) não pôde ser lido ({(e is UnauthorizedAccessException ? "sem permissão para o usuário do contêiner" : "não existe ou erro de leitura")}). Veja as permissões em docs/REDE-PRIVADA-SERVIDOR.md.");
                misconfigured = true;
            }
        }
        if (!string.IsNullOrEmpty(secretText))
        {
            if (secretText.Length < 32) { problems.Add("RV_TURN_SECRET curto demais (use 32+ caracteres aleatórios)."); misconfigured = true; }
            else secret = Encoding.UTF8.GetBytes(secretText);
        }
        if (turn.Count > 0 && secret is null) problems.Add("Há RV_TURN_URLS mas não há RV_TURN_SECRET: o relay não será oferecido.");
        var ttl = int.TryParse(env("RV_TURN_TTL_SECONDS"), out var seconds) ? Math.Clamp(seconds, 60, 86400) : 600;
        return new RendezvousOptions
        {
            StunUrls = stun,
            TurnUrls = turn,
            TurnSecret = secret,
            TurnTtl = TimeSpan.FromSeconds(ttl),
            MaxConnections = int.TryParse(env("RV_MAX_CONNECTIONS"), out var max) ? Math.Clamp(max, 10, 1_000_000) : 5000,
            MaxConnectionsPerAddress = int.TryParse(env("RV_MAX_PER_ADDRESS"), out var perIp) ? Math.Clamp(perIp, 1, 10_000) : 16,
            Misconfigured = misconfigured,
        };
    }

    public static IEnumerable<IPAddress> TrustedProxies(Func<string, string?> env)
    {
        foreach (var item in Split(env("RV_TRUSTED_PROXIES")))
            if (IPAddress.TryParse(item, out var ip)) yield return ip;
    }

    private static IReadOnlyList<IPAddress>? _metricsAllowed;

    public static bool MetricsAllowed(IPAddress ip)
    {
        _metricsAllowed ??= Split(Environment.GetEnvironmentVariable("RV_METRICS_ALLOW")).Select(s => IPAddress.TryParse(s, out var a) ? a : null).OfType<IPAddress>().ToList();
        return _metricsAllowed.Contains(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
    }

    private static IEnumerable<string> Split(string? text)
        => (text ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
