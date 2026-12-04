namespace ScreenFlow.Core.Room;

/// <summary>
/// (1.7.0) As reações às mensagens do chat. Só existe uma lista fixa de emojis (na rede vai só o número dela), assim ninguém
/// manda texto livre pelo pacote e todos os PCs mostram a mesma coisa.
/// </summary>
public static class ChatReactionSet
{
    public static readonly IReadOnlyList<string> Emojis = ["👍", "❤️", "😂", "😮", "😢", "🔥", "🎉", "👀"];

    public static bool IsValid(int index) => index >= 0 && index < Emojis.Count;
}

/// <summary>
/// Quem reagiu com o quê em cada mensagem (de todos os canais). Guarda só na memória: reações não voltam para quem entra
/// depois. Tem limites para um PC mal-educado não encher a memória dos outros.
/// </summary>
/// <remarks>
/// (1.7.0) Cada reação que chega pela rede vem com a hora assinada: só vale a mais nova de cada pessoa e emoji, assim um
/// pacote antigo repetido não põe de volta uma reação que a pessoa tirou.
/// </remarks>
public sealed class ReactionBook
{
    public const int MaxMessages = 2000;
    public const int MaxReactorsPerEmoji = 64;

    private sealed class Entry(long order)
    {
        public readonly long Order = order;
        public readonly HashSet<Guid>[] Sets = CreateSets();
        public readonly Dictionary<(Guid Reactor, int Emoji), long> Stamps = [];

        private static HashSet<Guid>[] CreateSets()
        {
            var sets = new HashSet<Guid>[ChatReactionSet.Emojis.Count];
            for (var i = 0; i < sets.Length; i++) sets[i] = [];
            return sets;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<(Guid Author, ulong Id), Entry> _messages = [];
    private readonly Queue<((Guid Author, ulong Id) Key, long Order)> _order = new();
    private long _nextOrder;

    /// <summary>
    /// Coloca (<paramref name="add"/>) ou tira a reação de <paramref name="reactor"/>. Com <paramref name="stamp"/> (a hora
    /// assinada do pacote), só vale se for mais nova que a última desta pessoa com este emoji. Devolve se algo mudou.
    /// </summary>
    public bool Set(Guid author, ulong messageId, int emoji, Guid reactor, bool add, long? stamp = null)
    {
        if (!ChatReactionSet.IsValid(emoji) || reactor == Guid.Empty) return false;
        lock (_gate)
        {
            var key = (author, messageId);
            if (!_messages.TryGetValue(key, out var entry))
            {
                if (!add) return false;
                while (_messages.Count >= MaxMessages && _order.TryDequeue(out var old))
                {
                    // A fila pode ter chaves já esquecidas (ou recriadas depois): só sai a que ainda é a mesma entrada.
                    if (_messages.TryGetValue(old.Key, out var current) && current.Order == old.Order) _messages.Remove(old.Key);
                }
                entry = new Entry(_nextOrder++);
                _messages[key] = entry;
                _order.Enqueue((key, entry.Order));
            }
            if (stamp is { } time)
            {
                if (entry.Stamps.TryGetValue((reactor, emoji), out var last) && time <= last) return false;
                entry.Stamps[(reactor, emoji)] = time;
            }
            var who = entry.Sets[emoji];
            if (add) return who.Count < MaxReactorsPerEmoji && who.Add(reactor);
            return who.Remove(reactor);
        }
    }

    /// <summary>A última hora assinada que valeu para <paramref name="reactor"/> neste emoji (0: nenhuma).</summary>
    public long LastStamp(Guid author, ulong messageId, int emoji, Guid reactor)
    {
        lock (_gate)
            return _messages.TryGetValue((author, messageId), out var entry) && entry.Stamps.TryGetValue((reactor, emoji), out var last) ? last : 0;
    }

    /// <summary>Para cada emoji com alguém: o número do emoji, quantos reagiram e se <paramref name="me"/> está entre eles.</summary>
    public IReadOnlyList<(int Emoji, int Count, bool Mine)> For(Guid author, ulong messageId, Guid me)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue((author, messageId), out var entry)) return [];
            var list = new List<(int, int, bool)>();
            for (var i = 0; i < entry.Sets.Length; i++)
                if (entry.Sets[i].Count > 0) list.Add((i, entry.Sets[i].Count, entry.Sets[i].Contains(me)));
            return list;
        }
    }

    public bool Has(Guid author, ulong messageId, int emoji, Guid reactor)
    {
        lock (_gate)
            return ChatReactionSet.IsValid(emoji) && _messages.TryGetValue((author, messageId), out var entry) && entry.Sets[emoji].Contains(reactor);
    }

    public void Forget(Guid author, ulong messageId)
    {
        lock (_gate) _messages.Remove((author, messageId));
    }
}
