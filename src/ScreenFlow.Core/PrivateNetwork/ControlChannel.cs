using System.IO.Pipes;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Core.PrivateNetwork;

/// <summary>
/// O lado do serviço no canal de comando: um pipe nomeado. Quem decide quem pode falar é o sistema de arquivos do Windows
/// (a ACL do pipe, criada pela <paramref name="create"/>) e, de novo a cada conexão, o <paramref name="authorize"/> (a
/// conta de quem conectou). Pedido inválido ou grande demais derruba só aquela conexão; o servidor continua.
/// </summary>
public sealed class ControlServer : IAsyncDisposable
{
    public const int MaxClients = 4;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly string _name;
    private readonly ControlDispatcher _dispatcher;
    private readonly Func<string, NamedPipeServerStream> _create;
    private readonly Func<NamedPipeServerStream, bool> _authorize;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(MaxClients, MaxClients);
    private readonly List<Task> _handlers = [];
    private readonly object _gate = new();
    private Task? _acceptLoop;

    public ControlServer(string pipeName, ControlDispatcher dispatcher, Func<string, NamedPipeServerStream> create, Func<NamedPipeServerStream, bool> authorize)
    {
        _name = pipeName;
        _dispatcher = dispatcher;
        _create = create;
        _authorize = authorize;
    }

    /// <summary>Quantas conexões foram recusadas por não passarem na autorização (para o registro e para os testes).</summary>
    public int Rejected => Volatile.Read(ref _rejected);
    private int _rejected;

    public void Start() => _acceptLoop ??= Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await _slots.WaitAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            NamedPipeServerStream pipe;
            try { pipe = _create(_name); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _slots.Release();
                Log.Warn($"Canal de controle da rede privada: não consegui abrir o pipe ({e.Message}).");
                try { await Task.Delay(1000, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            try { await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                pipe.Dispose();
                _slots.Release();
                if (_cts.IsCancellationRequested) return;
                continue;
            }
            var handler = Task.Run(() => HandleAsync(pipe));
            lock (_gate) { _handlers.RemoveAll(t => t.IsCompleted); _handlers.Add(handler); }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        try
        {
            var authorized = false;
            while (!_cts.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                idle.CancelAfter(IdleTimeout);
                ControlRequest? request;
                try { request = await ControlCodec.ReadAsync<ControlRequest>(pipe, idle.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is InvalidDataException or OperationCanceledException or IOException) { return; }
                if (request is null) return;
                // Quem conectou é conferido uma vez por conexão, depois de ler o primeiro quadro (no Windows só dá para saber a conta
                // de quem escreve no pipe depois de ler dele) e sempre ANTES de executar qualquer coisa.
                if (!authorized)
                {
                    try { authorized = _authorize(pipe); }
                    catch (Exception e) when (e is not OutOfMemoryException) { authorized = false; }
                    if (!authorized)
                    {
                        Interlocked.Increment(ref _rejected);
                        return;
                    }
                }
                ControlResponse response;
                try { response = await _dispatcher.HandleAsync(request, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Warn($"Canal de controle da rede privada: erro ao tratar {request.Op}: {e.GetType().Name}.");
                    response = new ControlResponse { Id = request.Id, Ok = false, Error = ControllerError.Failed, Message = "Erro interno do serviço." };
                }
                try { await ControlCodec.WriteAsync(pipe, response, _cts.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is OperationCanceledException or IOException) { return; }
            }
        }
        finally
        {
            pipe.Dispose();
            _slots.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        Task[] handlers;
        lock (_gate) handlers = [.. _handlers];
        try { await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (Exception) { }
        _cts.Dispose();
    }
}

/// <summary>O lado do app: abre o pipe, confere que quem atendeu é o serviço de verdade (<paramref name="verifyServer"/>) e troca quadros.</summary>
public sealed class ControlClient : IAsyncDisposable
{
    private readonly string _name;
    private readonly Func<NamedPipeClientStream, bool> _verifyServer;
    private readonly Func<string, NamedPipeClientStream> _create;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private int _nextId;

    public ControlClient(string pipeName, Func<NamedPipeClientStream, bool>? verifyServer = null, Func<string, NamedPipeClientStream>? create = null)
    {
        _name = pipeName;
        _verifyServer = verifyServer ?? (_ => true);
        _create = create ?? (name => new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous));
    }

    /// <summary>Faz um pedido. Quando o serviço não está lá (ou não é o serviço), devolve uma resposta de falha em vez de lançar.</summary>
    public async Task<ControlResponse> CallAsync(ControlRequest request, TimeSpan timeout, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(timeout);
            request.Id = Interlocked.Increment(ref _nextId);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var pipe = await EnsureConnectedAsync(limit.Token).ConfigureAwait(false);
                    if (pipe is null) return Unavailable("O serviço da rede privada não está instalado ou não está rodando.");
                    await ControlCodec.WriteAsync(pipe, request, limit.Token).ConfigureAwait(false);
                    var response = await ControlCodec.ReadAsync<ControlResponse>(pipe, limit.Token).ConfigureAwait(false);
                    if (response is null) { Reset(); continue; } // o serviço fechou a conexão parada: reconecta uma vez
                    if (response.Id != request.Id) { Reset(); return Unavailable("Resposta fora de ordem do serviço."); }
                    return response;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Reset();
                    if (attempt == 1) return Unavailable("A conexão com o serviço da rede privada caiu.");
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    Reset();
                    return Unavailable("O serviço da rede privada não respondeu a tempo.");
                }
            }
            return Unavailable("A conexão com o serviço da rede privada caiu.");
        }
        finally { _gate.Release(); }
    }

    private static ControlResponse Unavailable(string message) => new() { Ok = false, Error = ControllerError.Failed, Message = message, ServiceProtocol = 0 };

    private async Task<NamedPipeClientStream?> EnsureConnectedAsync(CancellationToken cancellation)
    {
        if (_pipe is { IsConnected: true }) return _pipe;
        Reset();
        var pipe = _create(_name);
        try
        {
            await pipe.ConnectAsync(1500, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            pipe.Dispose();
            return null;
        }
        if (!_verifyServer(pipe))
        {
            pipe.Dispose();
            return null; // outro processo no lugar do serviço: não manda nada a ele
        }
        _pipe = pipe;
        return pipe;
    }

    private void Reset()
    {
        _pipe?.Dispose();
        _pipe = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        Reset();
        _gate.Release();
    }
}
