using System.Net;
using System.Security.Cryptography;
using System.Windows.Threading;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

/// <summary>Um servidor público visto na rede, como a janela "Descobrir servidores" mostra.</summary>
public sealed record PublicServerListing(string Key, string Name, int Members, string Source, bool Joined, bool Requesting);

/// <summary>
/// (1.7.0) Servidores públicos na mesma rede (Radmin, Tailscale ou rede local). O dono liga "servidor público" e este PC
/// anuncia o servidor (nome, quantas pessoas, assinado) a cada poucos segundos; quem quer entrar pede, e o dono responde
/// com o convite cifrado só para quem pediu. A chave do servidor nunca vai no anúncio.
/// </summary>
/// <remarks>
/// Tudo que chega pela rede é conferido (formato, hora, assinatura) e limitado antes de fazer qualquer coisa: poucos
/// anúncios por origem, poucos pedidos por minuto e poucas listas guardadas.
/// </remarks>
public sealed class PublicServerService : IDisposable
{
    private static readonly TimeSpan AdEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PendingFor = TimeSpan.FromSeconds(20);

    private sealed record Pending(ECDiffieHellman Key, byte[] PublicKey, PublicServerAd Ad, DateTimeOffset Until);

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly PublicServerBook _book = new();
    private readonly PublicServerLimiter _adLimiter = new(perSource: 8, total: 300, window: TimeSpan.FromSeconds(10));
    private readonly PublicServerLimiter _joinLimiter = new(perSource: 2, total: 20, window: TimeSpan.FromMinutes(1));
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = [];
    private RoomHub? _hub;
    private bool _started;

    public PublicServerService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = AdEvery };
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>A lista mudou (servidor novo, saiu, ou mudou de nome ou de gente).</summary>
    public event Action? Changed;

    /// <summary>Entrou (ou não) num servidor pelo pedido: a mensagem para mostrar.</summary>
    public event Action<string, bool>? Result;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _timer.Start();
        Tick();
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _timer.Stop();
        Detach();
        lock (_gate)
        {
            foreach (var pending in _pending.Values) pending.Key.Dispose();
            _pending.Clear();
        }
    }

    public void Dispose() => Stop();

    // ───────────────────────── Para quem quer entrar ─────────────────────────

    /// <summary>Os servidores públicos vistos agora, sem os que este PC já tem.</summary>
    public IReadOnlyList<PublicServerListing> Listings()
    {
        var mine = AppServices.Room.AllServers.Where(s => s.Space is not null).Select(s => s.Space!.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var self = AppServices.Room.SelfId;
        lock (_gate)
        {
            return [.. _book.Current(DateTimeOffset.UtcNow)
                .Where(e => e.Ad.Owner != self)
                .Select(e => new PublicServerListing(e.Ad.Key, e.Ad.Name, e.Ad.Members, e.Source, mine.Contains(e.Ad.TagText), _pending.ContainsKey(e.Ad.Key)))];
        }
    }

    /// <summary>Pede ao dono para entrar no servidor da lista. A resposta chega em <see cref="Result"/>. Devolve o motivo se nem pediu.</summary>
    public string? RequestJoin(string key)
    {
        var hub = _hub;
        if (hub is null) return "A sala da rede está parada.";
        var now = DateTimeOffset.UtcNow;
        PublicServerAd ad;
        string source;
        lock (_gate)
        {
            if (_book.Find(key, now) is not { } found) return "Esse servidor parou de aparecer. Tente de novo em alguns segundos.";
            (ad, source) = found;
            if (_pending.ContainsKey(key)) return "O pedido já foi enviado. Aguarde a resposta do dono.";
            if (_pending.Count >= 4) return "Aguarde os pedidos anteriores terminarem.";
        }
        if (AppServices.Room.AllServers.Any(s => s.Space is { } space && space.Tag.Equals(ad.TagText, StringComparison.OrdinalIgnoreCase))) return "Você já está neste servidor.";
        if (!IPEndPoint.TryParse(source, out var target)) return "Não deu para achar o endereço do dono.";
        var ephemeral = PublicServerPackets.NewEphemeral(out var publicKey);
        lock (_gate) _pending[key] = new Pending(ephemeral, publicKey, ad, now + PendingFor);
        hub.SendTo(PublicServerPackets.Join(AppServices.Room.SelfId, ad.Tag, publicKey, now), target);
        Changed?.Invoke();
        return null;
    }

    // ───────────────────────── Ligação com a porta da sala ─────────────────────────

    private void Tick()
    {
        var hub = AppServices.Room.Hub;
        if (!ReferenceEquals(hub, _hub))
        {
            Detach();
            if (hub is not null)
            {
                _hub = hub;
                hub.PublicPacket += OnPacket;
            }
        }
        var now = DateTimeOffset.UtcNow;
        var expired = false;
        lock (_gate)
        {
            foreach (var key in _pending.Where(p => p.Value.Until < now).Select(p => p.Key).ToList())
            {
                _pending[key].Key.Dispose();
                _pending.Remove(key);
                expired = true;
            }
        }
        if (expired)
        {
            Result?.Invoke("O dono não respondeu ao pedido. Ele precisa estar com o ScreenFlow aberto e o servidor público ligado.", false);
            Changed?.Invoke();
        }
        Announce(now);
        Changed?.Invoke();
    }

    private void Detach()
    {
        if (_hub is { } hub) hub.PublicPacket -= OnPacket;
        _hub = null;
    }

    /// <summary>Anuncia os servidores públicos que este PC é dono (e só eles).</summary>
    private void Announce(DateTimeOffset now)
    {
        if (_hub is not { } hub || AppServices.DemoMode) return;
        foreach (var server in AppServices.Room.AllServers)
        {
            if (!server.IsPublic || server.Space is not { Connected: true, Secret: { } secret }) continue;
            try
            {
                var packet = PublicServerPackets.Ad(server.SelfId, AppServices.Signer, RoomKeys.Tag(secret), server.SharedName, server.OnlineCount, now);
                hub.BroadcastOpen(packet);
            }
            catch (Exception exception) { Log.Debug($"Anúncio do servidor público: {exception.Message}"); }
        }
    }

    // Roda na thread da porta da sala: confere e limita; o que mexe no app vai para a thread da interface.
    private void OnPacket(byte[] packet, IPEndPoint from)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var source = from.Address.ToString();
            switch ((RoomPacketType)packet[3])
            {
                case RoomPacketType.PublicServerAd:
                    if (!_adLimiter.Allow(source, now) || !PublicServerPackets.TryReadAd(packet, now, out var ad)) return;
                    bool changed;
                    lock (_gate) changed = _book.Accept(ad, from.ToString(), now);
                    if (changed) _dispatcher.BeginInvoke(() => Changed?.Invoke());
                    break;
                case RoomPacketType.PublicServerJoin:
                    if (!_joinLimiter.Allow(source, now)) return;
                    if (!PublicServerPackets.TryReadJoin(packet, now, out var requester, out var tag, out var key)) return;
                    _dispatcher.BeginInvoke(() => AnswerJoin(requester, tag, key, from));
                    break;
                case RoomPacketType.PublicServerInvite:
                    if (!_adLimiter.Allow("invite:" + source, now)) return;
                    OpenInvite(packet, now);
                    break;
            }
        }
        catch (Exception exception) { Log.Debug($"Pacote de servidor público descartado: {exception.Message}"); }
    }

    /// <summary>Alguém pediu para entrar num servidor público seu: responde com o convite cifrado só para ele.</summary>
    private void AnswerJoin(Guid requester, byte[] tag, byte[] key, IPEndPoint to)
    {
        if (_hub is not { } hub || requester == AppServices.Room.SelfId) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var server in AppServices.Room.AllServers)
        {
            if (!server.IsPublic || server.Space is not { Secret: { } secret } || !RoomKeys.Tag(secret).AsSpan().SequenceEqual(tag)) continue;
            // Quem foi expulso ou banido não recebe o convite de novo.
            if (server.Rules.IsExcluded(requester, now)) return;
            if (server.InviteCode() is not { } code) return;
            hub.SendTo(PublicServerPackets.Invite(server.SelfId, AppServices.Signer, requester, tag, key, code, now), to);
            return;
        }
    }

    /// <summary>Chegou a resposta de um dono: se é a de um pedido nosso e tudo confere, entra no servidor.</summary>
    private void OpenInvite(byte[] packet, DateTimeOffset now)
    {
        if (!RoomPacket.TryReadHeader(packet, out _, out var owner)) return;
        // Pode haver mais de um pedido nosso para servidores do mesmo dono: tenta cada um (a resposta só abre no certo).
        List<(string Key, Pending Pending)> candidates;
        lock (_gate) candidates = [.. _pending.Where(p => p.Value.Ad.Owner == owner).Select(p => (p.Key, p.Value))];
        Pending? match = null;
        string? matchKey = null;
        string code = "";
        foreach (var (key, pending) in candidates)
        {
            try
            {
                if (!PublicServerPackets.TryOpenInvite(packet, now, pending.Ad, AppServices.Room.SelfId, pending.Key, pending.PublicKey, out _, out code)) continue;
            }
            catch (ObjectDisposedException) { continue; } // o pedido venceu enquanto a resposta era conferida
            match = pending;
            matchKey = key;
            break;
        }
        if (match is null || matchKey is null) return;
        lock (_gate)
        {
            if (!_pending.Remove(matchKey)) return;
        }
        match.Key.Dispose();
        _dispatcher.BeginInvoke(() =>
        {
            var (server, problem) = AppServices.Room.JoinInviteServer(code, null, null, []);
            Result?.Invoke(server is null ? problem ?? "Não deu para entrar no servidor." : $"Você entrou em {server.DisplayName}. Quem estiver nele aparece em alguns segundos.", server is not null);
            Changed?.Invoke();
        });
    }
}
