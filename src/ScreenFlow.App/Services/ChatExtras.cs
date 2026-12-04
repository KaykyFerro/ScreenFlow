using System.IO;
using System.Text.Json;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Services;

/// <summary>(1.7.0) De onde o chat tira os emojis do servidor (o servidor aberto).</summary>
public interface IEmojiSource
{
    SpaceEmoji? EmojiNamed(string name);
    SpaceEmoji? EmojiInSlot(int slot);
    System.Windows.Media.ImageSource? EmojiImage(SpaceEmoji emoji);
}

/// <summary>(1.7.0) Uma reação com emoji embaixo de uma mensagem: quantas pessoas e se uma delas é você.</summary>
public sealed class ReactionChip(int emoji, int count, bool mine, IEmojiSource? source = null) : RoomRowBase
{
    public int Index { get; } = emoji;

    /// <summary>(1.7.0) O emoji do servidor desta reação (null: é um emoji comum, ou o servidor não tem mais este emoji).</summary>
    private SpaceEmoji? ServerEmoji => SpaceEmojis.TrySlotOfReaction(Index, out var slot) ? source?.EmojiInSlot(slot) : null;

    /// <summary>A imagem do emoji do servidor, quando já chegou.</summary>
    public System.Windows.Media.ImageSource? Image => ServerEmoji is { } emoji ? source?.EmojiImage(emoji) : null;
    public bool HasImage => Image is not null;
    public bool HasText => Image is null;

    /// <summary>O emoji como texto: o comum, o ":nome:" do servidor enquanto a imagem não chega, ou "❔" se não é conhecido aqui.</summary>
    public string Emoji => Index < ChatReactionSet.Emojis.Count ? ChatReactionSet.Emojis[Index] : ServerEmoji?.Code ?? "❔";
    public int Count { get; } = count;
    public bool Mine { get; } = mine;
    public string Tip => Mine ? "Você reagiu. Clique para tirar." : "Clique para reagir também.";
}

/// <summary>
/// (1.7.0) As mensagens que você fixou. Ficam só neste PC (não são mandadas para ninguém) e valem por autor + id da mensagem.
/// </summary>
public sealed class PinStore
{
    public const int Max = 200;

    private readonly object _gate = new();
    private readonly string _file;
    private readonly HashSet<string> _pins = [];

    public PinStore(string? file = null)
    {
        _file = file ?? Path.Combine(AppInfo.DataDirectory, "pins.json");
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(_file)) is { } saved)
                foreach (var key in saved.Take(Max)) _pins.Add(key);
        }
        catch (Exception ex)
        {
            Log.Warn($"Não deu para ler as mensagens fixadas: {ex.Message}");
        }
    }

    private static string Key(Guid author, ulong id) => $"{author:N}:{id}";

    public bool IsPinned(Guid author, ulong id)
    {
        lock (_gate) return _pins.Contains(Key(author, id));
    }

    /// <summary>Fixa ou solta. Devolve se ficou fixada.</summary>
    public bool Toggle(Guid author, ulong id)
    {
        bool pinned;
        lock (_gate)
        {
            var key = Key(author, id);
            if (!_pins.Remove(key))
            {
                if (_pins.Count >= Max) return false;
                _pins.Add(key);
                pinned = true;
            }
            else pinned = false;
            Save();
        }
        return pinned;
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_file, JsonSerializer.Serialize(_pins.ToArray()));
        }
        catch (Exception ex)
        {
            Log.Warn($"Não deu para guardar as mensagens fixadas: {ex.Message}");
        }
    }
}
