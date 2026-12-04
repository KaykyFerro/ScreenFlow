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
public sealed class ReactionBook
{
    public const int MaxMessages = 2000;
    public const int MaxReactorsPerEmoji = 64;

    private readonly object _gate = new();
    private readonly Dictionary<(Guid Author, ulong Id), HashSet<Guid>[]> _messages = [];
    private readonly Queue<(Guid Author, ulong Id)> _order = new();

    /// <summary>Coloca (<paramref name="add"/>) ou tira a reação de <paramref name="reactor"/>. Devolve se algo mudou.</summary>
    public bool Set(Guid author, ulong messageId, int emoji, Guid reactor, bool add)
    {
        if (!ChatReactionSet.IsValid(emoji) || reactor == Guid.Empty) return false;
        lock (_gate)
        {
            var key = (author, messageId);
            if (!_messages.TryGetValue(key, out var sets))
            {
                if (!add) return false;
                if (_messages.Count >= MaxMessages)
                {
                    while (_order.Count > 0 && _messages.Count >= MaxMessages) _messages.Remove(_order.Dequeue());
                }
                sets = new HashSet<Guid>[ChatReactionSet.Emojis.Count];
                for (var i = 0; i < sets.Length; i++) sets[i] = [];
                _messages[key] = sets;
                _order.Enqueue(key);
            }
            var who = sets[emoji];
            if (add) return who.Count < MaxReactorsPerEmoji && who.Add(reactor);
            return who.Remove(reactor);
        }
    }

    /// <summary>Para cada emoji com alguém: o número do emoji, quantos reagiram e se <paramref name="me"/> está entre eles.</summary>
    public IReadOnlyList<(int Emoji, int Count, bool Mine)> For(Guid author, ulong messageId, Guid me)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue((author, messageId), out var sets)) return [];
            var list = new List<(int, int, bool)>();
            for (var i = 0; i < sets.Length; i++)
                if (sets[i].Count > 0) list.Add((i, sets[i].Count, sets[i].Contains(me)));
            return list;
        }
    }

    public bool Has(Guid author, ulong messageId, int emoji, Guid reactor)
    {
        lock (_gate)
            return ChatReactionSet.IsValid(emoji) && _messages.TryGetValue((author, messageId), out var sets) && sets[emoji].Contains(reactor);
    }

    public void Forget(Guid author, ulong messageId)
    {
        lock (_gate) _messages.Remove((author, messageId));
    }
}
