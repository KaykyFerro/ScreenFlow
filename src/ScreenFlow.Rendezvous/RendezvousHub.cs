using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using ScreenFlow.Core.PrivateNetwork.Rendezvous;
using ScreenFlow.Core.Room;
using P = ScreenFlow.Core.PrivateNetwork.Rendezvous.RendezvousProtocol;

namespace ScreenFlow.Rendezvous;

/// <summary>Uma conexão do ponto de vista do hub (WebSocket na produção, objeto falso nos testes).</summary>
public interface IRvPeer
{
    string Id { get; }
    IPAddress Address { get; }
    ValueTask SendAsync(RvMessage message);
    void Close(string reason);
}

/// <summary>Configuração do servidor (variáveis de ambiente RV_*, ver docs/REDE-PRIVADA-SERVIDORES.md).</summary>
public sealed record RendezvousOptions
{
    /// <summary>Segredo do TURN ilegível ou fraco: o servidor recusa subir (falha fechada) em vez de rodar sem proteção.</summary>
    public bool Misconfigured { get; init; }

    public IReadOnlyList<string> StunUrls { get; init; } = [];
    /// <summary>"turn:host:porta" com a região (ex.: sa-east). Sem segredo, nenhum TURN é entregue.</summary>
    public IReadOnlyList<(string Url, string Region)> TurnUrls { get; init; } = [];
    public byte[]? TurnSecret { get; init; }
    public TimeSpan TurnTtl { get; init; } = TimeSpan.FromMinutes(10);
    public int MaxConnections { get; init; } = 5000;
    public int MaxConnectionsPerAddress { get; init; } = 16;
    public int BurstMessages { get; init; } = 20;
    public double MessagesPerSecond { get; init; } = 4;
    public int MaxGuestsPerRoom { get; init; } = 64;
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(75);
}

/// <summary>
/// O coração do rendezvous: salas por host (a sala é derivada da chave que o host prova ter), convidados que pedem a sala do
/// convite, repasse de sinais só dentro da mesma sala, limites por conexão e por endereço. Não guarda nada em disco e não
/// entende o conteúdo dos sinais (são assinados de ponta a ponta pelos clientes).
/// </summary>
public sealed class RendezvousHub
{
    private enum Role { None, Host, Guest }

    private sealed class State
    {
        public required IRvPeer Peer { get; init; }
        public required byte[] Nonce { get; init; }
        public Role Role { get; set; }
        public string? Room { get; set; }
        public double Tokens { get; set; }
        public long LastRefill { get; set; }
        public int Violations { get; set; }
    }

    private sealed class RoomState
    {
        public State? Host { get; set; }
        public ConcurrentDictionary<string, State> Guests { get; } = new();
    }

    private readonly RendezvousOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, State> _peers = new();
    private readonly ConcurrentDictionary<string, RoomState> _rooms = new();
    private readonly ConcurrentDictionary<IPAddress, int> _perAddress = new();
    private readonly object _roomGate = new();
    private long _signals;
    private long _rejected;

    public RendezvousHub(RendezvousOptions options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    public int Connections => _peers.Count;
    public int Hosts => _rooms.Values.Count(r => r.Host is not null);
    public int Guests => _rooms.Values.Sum(r => r.Guests.Count);
    public long SignalsRelayed => Interlocked.Read(ref _signals);
    public long Rejected => Interlocked.Read(ref _rejected);

    /// <summary>Antes de aceitar o WebSocket: limite total e por endereço (o mesmo IP não ocupa o servidor).</summary>
    public bool TryAdmit(IPAddress address)
    {
        if (_peers.Count >= _options.MaxConnections) { Interlocked.Increment(ref _rejected); return false; }
        var count = _perAddress.AddOrUpdate(address, 1, (_, c) => c + 1);
        if (count <= _options.MaxConnectionsPerAddress) return true;
        Release(address);
        Interlocked.Increment(ref _rejected);
        return false;
    }

    public void Release(IPAddress address)
    {
        if (_perAddress.AddOrUpdate(address, 0, (_, c) => c - 1) <= 0) _perAddress.TryRemove(new KeyValuePair<IPAddress, int>(address, 0));
    }

    /// <summary>Conexão nova: guarda o estado e devolve o desafio.</summary>
    public RvMessage Connect(IRvPeer peer)
    {
        var state = new State { Peer = peer, Nonce = RandomNumberGenerator.GetBytes(32), Tokens = _options.BurstMessages, LastRefill = _time.GetTimestamp() };
        _peers[peer.Id] = state;
        return new RvMessage { T = P.Types.Challenge, Nonce = Convert.ToBase64String(state.Nonce) };
    }

    public void Disconnect(IRvPeer peer)
    {
        if (!_peers.TryRemove(peer.Id, out var state) || state.Room is not { } room || !_rooms.TryGetValue(room, out var roomState)) return;
        lock (_roomGate)
        {
            if (state.Role == Role.Host && roomState.Host == state)
            {
                roomState.Host = null;
                foreach (var guest in roomState.Guests.Values) _ = guest.Peer.SendAsync(new RvMessage { T = P.Types.Left, From = "host" });
            }
            else if (state.Role == Role.Guest && roomState.Guests.TryRemove(peer.Id, out _) && roomState.Host is { } host)
                _ = host.Peer.SendAsync(new RvMessage { T = P.Types.Left, From = peer.Id });
            if (roomState.Host is null && roomState.Guests.IsEmpty) _rooms.TryRemove(room, out _);
        }
    }

    /// <summary>Trata uma mensagem. Mensagem inválida ou acima do ritmo: erro, e a conexão fecha se insistir.</summary>
    public async ValueTask HandleAsync(IRvPeer peer, RvMessage? message)
    {
        if (!_peers.TryGetValue(peer.Id, out var state)) return;
        if (!TakeToken(state))
        {
            await Fail(state, P.Errors.RateLimited, "Mensagens demais; espere um pouco.", close: ++state.Violations >= 3).ConfigureAwait(false);
            return;
        }
        if (message is null) { await Fail(state, P.Errors.BadRequest, "Mensagem inválida.", close: true).ConfigureAwait(false); return; }
        if (message.V != P.Version) { await Fail(state, P.Errors.Version, $"Este servidor fala a versão {P.Version} do protocolo.", close: true).ConfigureAwait(false); return; }
        switch (message.T)
        {
            case P.Types.Host when state.Role == Role.None:
                await RegisterHost(state, message).ConfigureAwait(false);
                break;
            case P.Types.Guest when state.Role == Role.None:
                await RegisterGuest(state, message).ConfigureAwait(false);
                break;
            case P.Types.Signal when state.Role != Role.None:
                await Relay(state, message).ConfigureAwait(false);
                break;
            case P.Types.Ping:
                await peer.SendAsync(new RvMessage { T = P.Types.Pong }).ConfigureAwait(false);
                break;
            case P.Types.Pong:
                break;
            default:
                await Fail(state, P.Errors.BadRequest, "Mensagem fora de ordem.", close: true).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask RegisterHost(State state, RvMessage message)
    {
        var key = SpaceSigner.DecodePublicKey(message.Key);
        byte[]? signature = null;
        try { signature = message.Sig is null ? null : Convert.FromBase64String(message.Sig); } catch (FormatException) { }
        if (key is null || signature is null || !SpaceSigner.Verify(key, P.HostProof(state.Nonce), signature))
        {
            await Fail(state, P.Errors.Unauthorized, "A assinatura do host não confere.", close: true).ConfigureAwait(false);
            return;
        }
        var room = P.RoomOf(key);
        State? replaced;
        lock (_roomGate)
        {
            var roomState = _rooms.GetOrAdd(room, _ => new RoomState());
            replaced = roomState.Host;
            roomState.Host = state;
            state.Role = Role.Host;
            state.Room = room;
        }
        // O mesmo host reconectou (provou a mesma chave): a conexão antiga sai.
        if (replaced is not null && replaced != state)
        {
            await replaced.Peer.SendAsync(new RvMessage { T = P.Types.Error, Code = P.Errors.Replaced, Message = "O host conectou de novo." }).ConfigureAwait(false);
            replaced.Role = Role.None;
            replaced.Peer.Close("substituído");
        }
        await state.Peer.SendAsync(new RvMessage { T = P.Types.Ready, Room = room, Ice = IceServersFor(state.Peer.Id) }).ConfigureAwait(false);
    }

    private async ValueTask RegisterGuest(State state, RvMessage message)
    {
        if (!P.IsRoom(message.Room))
        {
            await Fail(state, P.Errors.BadRequest, "Sala inválida.", close: true).ConfigureAwait(false);
            return;
        }
        string? problem = null;
        lock (_roomGate)
        {
            if (!_rooms.TryGetValue(message.Room!, out var roomState) || roomState.Host is null) problem = P.Errors.HostOffline;
            else if (roomState.Guests.Count >= _options.MaxGuestsPerRoom) problem = P.Errors.Full;
            else
            {
                roomState.Guests[state.Peer.Id] = state;
                state.Role = Role.Guest;
                state.Room = message.Room;
            }
        }
        if (problem is not null)
        {
            await Fail(state, problem, problem == P.Errors.HostOffline ? "O host não está conectado ao servidor de sinalização." : "Gente demais esperando nesta sala.", close: true).ConfigureAwait(false);
            return;
        }
        await state.Peer.SendAsync(new RvMessage { T = P.Types.Ready, Room = message.Room, Ice = IceServersFor(state.Peer.Id) }).ConfigureAwait(false);
    }

    private async ValueTask Relay(State state, RvMessage message)
    {
        if (message.Data is not { Length: > 0 and <= 6000 } data || !_rooms.TryGetValue(state.Room!, out var roomState))
        {
            await Fail(state, P.Errors.BadRequest, "Sinal inválido.", close: false).ConfigureAwait(false);
            return;
        }
        State? target = state.Role == Role.Guest
            ? message.To == "host" ? roomState.Host : null
            : message.To is { } to && roomState.Guests.TryGetValue(to, out var guest) ? guest : null;
        if (target is null)
        {
            await Fail(state, state.Role == Role.Guest ? P.Errors.HostOffline : P.Errors.BadRequest, "O destino não está na sala.", close: false).ConfigureAwait(false);
            return;
        }
        Interlocked.Increment(ref _signals);
        await target.Peer.SendAsync(new RvMessage { T = P.Types.Signal, From = state.Role == Role.Guest ? state.Peer.Id : "host", Data = data }).ConfigureAwait(false);
    }

    private RvIceServers IceServersFor(string id)
    {
        var turn = new List<RvTurnServer>();
        if (_options.TurnSecret is { Length: > 0 } secret)
        {
            var expires = _time.GetUtcNow() + _options.TurnTtl;
            foreach (var (url, region) in _options.TurnUrls)
            {
                var (username, credential) = TurnRestCredentials.Create(secret, id, expires);
                turn.Add(new RvTurnServer { Url = url, Username = username, Credential = credential, Region = region });
            }
        }
        return new RvIceServers { Stun = _options.StunUrls, Turn = turn, TtlSeconds = (int)_options.TurnTtl.TotalSeconds };
    }

    private bool TakeToken(State state)
    {
        var now = _time.GetTimestamp();
        var elapsed = _time.GetElapsedTime(state.LastRefill, now).TotalSeconds;
        state.LastRefill = now;
        state.Tokens = Math.Min(_options.BurstMessages, state.Tokens + elapsed * _options.MessagesPerSecond);
        if (state.Tokens < 1) return false;
        state.Tokens--;
        return true;
    }

    private async ValueTask Fail(State state, string code, string text, bool close)
    {
        Interlocked.Increment(ref _rejected);
        await state.Peer.SendAsync(new RvMessage { T = P.Types.Error, Code = code, Message = text }).ConfigureAwait(false);
        if (close) state.Peer.Close(code);
    }
}
