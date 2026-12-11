using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

/// <summary>Um trecho de rede simulado: entrega datagramas a quem está ligado num endereço.</summary>
internal interface ISimNetwork
{
    void Send(byte[] data, IPEndPoint from, IPEndPoint to);
    void Bind(IPEndPoint endpoint, Action<byte[], IPEndPoint> receive);
    void Unbind(IPEndPoint endpoint);
}

/// <summary>A internet simulada: entrega direto, com perda e atraso opcionais. Sem NAT.</summary>
internal sealed class SimInternet : ISimNetwork
{
    private readonly ConcurrentDictionary<IPEndPoint, Action<byte[], IPEndPoint>> _bound = new();
    private readonly Random _random = new(1234);
    private readonly object _gate = new();
    public double Loss { get; set; }
    public TimeSpan Latency { get; set; }
    /// <summary>Atraso de um sentido por enlace (origem, destino); null = <see cref="Latency"/>.</summary>
    public Func<IPEndPoint, IPEndPoint, TimeSpan?>? LinkLatency { get; set; }
    public long Delivered;
    /// <summary>Descarta o que essa regra mandar (ex.: cortar só o caminho direto entre dois NATs).</summary>
    public Func<IPEndPoint, IPEndPoint, bool>? Drop { get; set; }

    public void Bind(IPEndPoint endpoint, Action<byte[], IPEndPoint> receive) => _bound[endpoint] = receive;
    public void Unbind(IPEndPoint endpoint) => _bound.TryRemove(endpoint, out _);

    public void Send(byte[] data, IPEndPoint from, IPEndPoint to)
    {
        lock (_gate) if (Loss > 0 && _random.NextDouble() < Loss) return;
        if (Drop?.Invoke(from, to) == true) return;
        if (!_bound.TryGetValue(to, out var receive)) return;
        Interlocked.Increment(ref Delivered);
        var latency = LinkLatency?.Invoke(from, to) ?? Latency;
        if (latency <= TimeSpan.Zero) receive(data, from);
        else _ = Task.Delay(latency).ContinueWith(_ => receive(data, from), TaskScheduler.Default);
    }
}

public enum SimMapping { EndpointIndependent, EndpointDependent }

public enum SimFiltering { Open, AddressRestricted, PortRestricted }

/// <summary>
/// Um NAT (RFC 4787) entre uma rede interna e a de fora. Com <c>translate: false</c> é só um firewall com estado (o IPv6 de casa):
/// o endereço não muda, mas só entra resposta de quem o PC já contatou.
/// </summary>
internal sealed class SimNat : ISimNetwork
{
    private sealed class Mapping(IPEndPoint inside, IPEndPoint outside)
    {
        public IPEndPoint Inside { get; } = inside;
        public IPEndPoint Outside { get; } = outside;
        public HashSet<IPEndPoint> Contacted { get; } = [];
    }

    private readonly ISimNetwork _outer;
    private readonly IPAddress _public;
    private readonly SimMapping _mapping;
    private readonly SimFiltering _filtering;
    private readonly bool _translate;
    private readonly ConcurrentDictionary<IPEndPoint, Action<byte[], IPEndPoint>> _inside = new();
    private readonly Dictionary<string, Mapping> _mappings = [];
    private readonly object _gate = new();
    private int _nextPort = 40000;

    public SimNat(ISimNetwork outer, IPAddress publicAddress, SimMapping mapping, SimFiltering filtering, bool translate = true)
    {
        _outer = outer;
        _public = publicAddress;
        _mapping = mapping;
        _filtering = filtering;
        _translate = translate;
    }

    /// <summary>UDP bloqueado (firewall corporativo): nada sai nem entra.</summary>
    public volatile bool Blocked;
    public int MappingCount { get { lock (_gate) return _mappings.Count; } }

    public void Bind(IPEndPoint endpoint, Action<byte[], IPEndPoint> receive) => _inside[endpoint] = receive;
    public void Unbind(IPEndPoint endpoint) => _inside.TryRemove(endpoint, out _);

    /// <summary>Simula o roteador trocando todas as portas (reinício, expiração): as conexões abertas param de receber.</summary>
    public void Rebind()
    {
        lock (_gate)
        {
            foreach (var mapping in _mappings.Values) _outer.Unbind(mapping.Outside);
            _mappings.Clear();
            _nextPort += 1000;
        }
    }

    public void Send(byte[] data, IPEndPoint from, IPEndPoint to)
    {
        if (Blocked) return;
        if (_inside.TryGetValue(to, out var local)) { local(data, from); return; }
        Mapping mapping;
        lock (_gate)
        {
            var key = _mapping == SimMapping.EndpointIndependent || !_translate ? from.ToString() : from + ">" + to;
            if (!_mappings.TryGetValue(key, out mapping!))
            {
                var outside = _translate ? new IPEndPoint(_public, _nextPort++) : from;
                mapping = new Mapping(from, outside);
                _mappings[key] = mapping;
                var captured = mapping;
                _outer.Bind(outside, (d, source) => Inbound(captured, d, source));
            }
            mapping.Contacted.Add(to);
        }
        _outer.Send(data, mapping.Outside, to);
    }

    private void Inbound(Mapping mapping, byte[] data, IPEndPoint source)
    {
        if (Blocked) return;
        lock (_gate)
        {
            var allowed = _filtering switch
            {
                SimFiltering.Open => true,
                SimFiltering.AddressRestricted => mapping.Contacted.Any(c => c.Address.Equals(source.Address)),
                _ => mapping.Contacted.Contains(source),
            };
            if (!allowed) return;
        }
        if (_inside.TryGetValue(mapping.Inside, out var receive)) receive(data, source);
    }
}

/// <summary>Um socket UDP simulado com um endereço por família (como o socket dual-stack do túnel).</summary>
internal sealed class SimSocket : IDatagramTransport
{
    private readonly Channel<(byte[] Data, IPEndPoint From)> _received = Channel.CreateUnbounded<(byte[], IPEndPoint)>();
    private readonly List<(ISimNetwork Network, IPEndPoint Endpoint)> _bindings = [];
    private readonly bool _dual;

    public SimSocket(int port, params (ISimNetwork Network, IPAddress Address)[] addresses)
    {
        Port = port;
        foreach (var (network, address) in addresses)
        {
            var endpoint = new IPEndPoint(address, port);
            network.Bind(endpoint, (data, from) => _received.Writer.TryWrite((data, from)));
            _bindings.Add((network, endpoint));
        }
        _dual = addresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6);
    }

    public int Port { get; }
    public IReadOnlyList<IPAddress> Addresses => _bindings.Select(b => b.Endpoint.Address).ToList();
    public IReadOnlyList<LocalAddress> Locals => Addresses.Select(a => new LocalAddress("Ethernet", a, true)).ToList();

    public IPEndPoint LocalEndPoint => _dual ? new IPEndPoint(IPAddress.IPv6Any, Port) : new IPEndPoint(IPAddress.Any, Port);

    public void Send(ReadOnlySpan<byte> data, IPEndPoint to)
    {
        if (to.Address.IsIPv4MappedToIPv6) to = new IPEndPoint(to.Address.MapToIPv4(), to.Port);
        // O sistema escolhe a origem pela família do destino.
        var binding = _bindings.FirstOrDefault(b => b.Endpoint.AddressFamily == to.AddressFamily);
        if (binding.Network is null) return;
        binding.Network.Send(data.ToArray(), binding.Endpoint, to);
    }

    public async ValueTask<(int Length, IPEndPoint From)> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellation)
    {
        try
        {
            var (data, from) = await _received.Reader.ReadAsync(cancellation);
            data.AsSpan(0, Math.Min(data.Length, buffer.Length)).CopyTo(buffer.Span);
            return (Math.Min(data.Length, buffer.Length), from);
        }
        catch (ChannelClosedException) { throw new OperationCanceledException(); }
    }

    public void Dispose()
    {
        foreach (var (network, endpoint) in _bindings) network.Unbind(endpoint);
        _received.Writer.TryComplete();
    }
}

/// <summary>Servidor STUN simulado: responde Binding com o endereço de onde o pedido veio.</summary>
internal sealed class SimStunServer
{
    public SimStunServer(ISimNetwork network, IPEndPoint endpoint)
    {
        Endpoint = endpoint;
        network.Bind(endpoint, (data, from) =>
        {
            if (StunMessage.TryParse(data) is not { Class: StunClass.Request, Method: StunMethod.Binding } request) return;
            Requests++;
            var response = new StunBuilder(StunMethod.Binding, StunClass.Success, request.TransactionId)
                .AddXorAddress(StunAttribute.XorMappedAddress, from).Build();
            network.Send(response, endpoint, from);
        });
    }

    public IPEndPoint Endpoint { get; }
    public int Requests;
}

/// <summary>
/// Servidor TURN mínimo (RFC 8656) para os testes: autenticação de longo prazo, alocação (IPv4, IPv6 ou as duas), permissões,
/// canais, Send/Data indication e ChannelData. Guarda o que passou por ele para o teste provar que os dados estavam cifrados.
/// </summary>
internal sealed class SimTurnServer
{
    private sealed class Allocation
    {
        public required IPEndPoint Client { get; init; }
        public List<IPEndPoint> Relayed { get; } = [];
        public HashSet<IPAddress> Permissions { get; } = [];
        public Dictionary<ushort, IPEndPoint> Channels { get; } = [];
    }

    private const string Realm = "sim.test";
    private const string Nonce = "nonce-0001";
    private readonly ISimNetwork _network;
    private readonly IPAddress? _relayV4;
    private readonly IPAddress? _relayV6;
    private readonly string _user;
    private readonly string _password;
    private readonly ConcurrentDictionary<IPEndPoint, Allocation> _allocations = new();
    private int _nextPort = 50000;

    public SimTurnServer(ISimNetwork network, IPEndPoint endpoint, IPAddress? relayV4, IPAddress? relayV6, string user, string password)
    {
        _network = network;
        Endpoint = endpoint;
        _relayV4 = relayV4;
        _relayV6 = relayV6;
        _user = user;
        _password = password;
        network.Bind(endpoint, OnClient);
    }

    public IPEndPoint Endpoint { get; }
    /// <summary>Com segredo, aceita as credenciais temporárias do coturn (use-auth-secret) em vez do usuário fixo.</summary>
    public byte[]? RestSecret { get; init; }
    public ConcurrentQueue<byte[]> Forwarded { get; } = new();
    public int Allocations => _allocations.Count;

    private byte[] Key => StunMessage.LongTermKey(_user, Realm, _password);

    private byte[]? KeyFor(StunMessage message)
    {
        var username = message.GetString(StunAttribute.Username);
        if (username is null) return null;
        if (RestSecret is null) return username == _user ? Key : null;
        var colon = username.IndexOf(':');
        if (colon <= 0 || !long.TryParse(username[..colon], out var expiry) || DateTimeOffset.FromUnixTimeSeconds(expiry) < DateTimeOffset.UtcNow) return null;
        var password = Convert.ToBase64String(System.Security.Cryptography.HMACSHA1.HashData(RestSecret, System.Text.Encoding.UTF8.GetBytes(username)));
        return StunMessage.LongTermKey(username, Realm, password);
    }

    private void OnClient(byte[] data, IPEndPoint from)
    {
        if (data.Length >= 4 && data[0] is >= 0x40 and <= 0x4F)
        {
            if (!_allocations.TryGetValue(from, out var a)) return;
            var channel = BinaryPrimitives.ReadUInt16BigEndian(data);
            var size = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
            if (!a.Channels.TryGetValue(channel, out var peer) || 4 + size > data.Length) return;
            Relay(a, data.AsSpan(4, size).ToArray(), peer);
            return;
        }
        if (StunMessage.TryParse(data) is not { } message) return;
        if (message.Class == StunClass.Indication && message.Method == StunMethod.Send)
        {
            if (_allocations.TryGetValue(from, out var a) && message.GetXorAddress(StunAttribute.XorPeerAddress) is { } peer)
                Relay(a, message.Get(StunAttribute.Data).ToArray(), peer);
            return;
        }
        if (message.Class != StunClass.Request) return;
        if (message.Method == StunMethod.Binding)
        {
            Reply(new StunBuilder(StunMethod.Binding, StunClass.Success, message.TransactionId).AddXorAddress(StunAttribute.XorMappedAddress, from).Build(), from);
            return;
        }
        var key = KeyFor(message);
        if (!message.Has(StunAttribute.MessageIntegrity) || key is null || !message.VerifyIntegrity(key))
        {
            Reply(new StunBuilder(message.Method, StunClass.Error, message.TransactionId).AddError(401, "Unauthorized")
                .AddString(StunAttribute.Realm, Realm).AddString(StunAttribute.Nonce, Nonce).Build(), from);
            return;
        }
        var ok = new StunBuilder(message.Method, StunClass.Success, message.TransactionId);
        switch (message.Method)
        {
            case StunMethod.Allocate:
            {
                if (_allocations.ContainsKey(from)) { Error(message, from, 437, "Allocation Mismatch"); return; }
                var allocation = new Allocation { Client = from };
                var wantsV6 = message.GetUInt32(StunAttribute.AdditionalAddressFamily) == 0x02u << 24;
                if (_relayV4 is not null) allocation.Relayed.Add(new IPEndPoint(_relayV4, Interlocked.Increment(ref _nextPort)));
                if (_relayV6 is not null && (wantsV6 || _relayV4 is null)) allocation.Relayed.Add(new IPEndPoint(_relayV6, Interlocked.Increment(ref _nextPort)));
                foreach (var relayed in allocation.Relayed)
                {
                    var r = relayed;
                    _network.Bind(r, (d, peer) => FromPeer(allocation, r, d, peer));
                    ok.AddXorAddress(StunAttribute.XorRelayedAddress, r);
                }
                _allocations[from] = allocation;
                ok.AddXorAddress(StunAttribute.XorMappedAddress, from).AddUInt32(StunAttribute.Lifetime, 600);
                break;
            }
            case StunMethod.CreatePermission:
            {
                if (!_allocations.TryGetValue(from, out var a)) { Error(message, from, 437, "Allocation Mismatch"); return; }
                foreach (var peer in message.GetXorAddresses(StunAttribute.XorPeerAddress)) lock (a) a.Permissions.Add(peer.Address);
                break;
            }
            case StunMethod.ChannelBind:
            {
                if (!_allocations.TryGetValue(from, out var a) || message.GetXorAddress(StunAttribute.XorPeerAddress) is not { } peer) { Error(message, from, 400, "Bad Request"); return; }
                var channel = BinaryPrimitives.ReadUInt16BigEndian(message.Get(StunAttribute.ChannelNumber));
                lock (a) { a.Channels[channel] = peer; a.Permissions.Add(peer.Address); }
                break;
            }
            case StunMethod.Refresh:
            {
                if (message.GetUInt32(StunAttribute.Lifetime) == 0 && _allocations.TryRemove(from, out var gone))
                    foreach (var relayed in gone.Relayed) _network.Unbind(relayed);
                ok.AddUInt32(StunAttribute.Lifetime, 600);
                break;
            }
            default:
                Error(message, from, 400, "Bad Request");
                return;
        }
        Reply(ok.Build(key), from);
    }

    private void Error(StunMessage message, IPEndPoint to, int code, string reason)
        => Reply(new StunBuilder(message.Method, StunClass.Error, message.TransactionId).AddError(code, reason).Build(Key), to);

    private void Reply(byte[] data, IPEndPoint to) => _network.Send(data, Endpoint, to);

    private void Relay(Allocation allocation, byte[] payload, IPEndPoint peer)
    {
        var source = allocation.Relayed.FirstOrDefault(r => r.AddressFamily == peer.AddressFamily);
        if (source is null) return;
        lock (allocation) if (!allocation.Permissions.Contains(peer.Address)) return;
        Forwarded.Enqueue(payload);
        _network.Send(payload, source, peer);
    }

    private void FromPeer(Allocation allocation, IPEndPoint relayed, byte[] data, IPEndPoint peer)
    {
        ushort? channel = null;
        lock (allocation)
        {
            if (!allocation.Permissions.Contains(peer.Address)) return;
            foreach (var (number, bound) in allocation.Channels) if (bound.Equals(peer)) channel = number;
        }
        Forwarded.Enqueue(data);
        if (channel is { } c)
        {
            var framed = new byte[4 + data.Length];
            BinaryPrimitives.WriteUInt16BigEndian(framed, c);
            BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(2), (ushort)data.Length);
            data.CopyTo(framed, 4);
            Reply(framed, allocation.Client);
            return;
        }
        Reply(new StunBuilder(StunMethod.Data, StunClass.Indication).AddXorAddress(StunAttribute.XorPeerAddress, peer)
            .Add(StunAttribute.Data, data).Build(fingerprint: false), allocation.Client);
    }
}
