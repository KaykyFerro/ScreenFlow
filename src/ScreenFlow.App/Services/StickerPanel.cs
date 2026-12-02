using System.Windows.Media;
using ScreenFlow.Core.Media;

namespace ScreenFlow.App.Services;

/// <summary>O que uma aba do painel de figurinhas mostra.</summary>
public enum StickerTabKind
{
    Recents,
    Favorites,
    Pack,
}

/// <summary>(1.5.0) Uma aba do painel de figurinhas: as recentes, as favoritas ou um pacote (com a capa dele).</summary>
public sealed class StickerTab : RoomRowBase
{
    private ImageSource? _cover;
    private bool _selected;

    public StickerTab(StickerTabKind kind, StickerPack? pack = null)
    {
        Kind = kind;
        Pack = pack;
    }

    public StickerTabKind Kind { get; }
    public StickerPack? Pack { get; }

    /// <summary>"recentes", "favoritas" ou o id do pacote (para continuar na mesma aba depois de mudar).</summary>
    public string Key => Kind switch
    {
        StickerTabKind.Recents => "recentes",
        StickerTabKind.Favorites => "favoritas",
        _ => Pack!.Id.ToString("N"),
    };

    public string Title => Kind switch
    {
        StickerTabKind.Recents => "Recentes",
        StickerTabKind.Favorites => "Favoritas",
        _ => Pack!.Name,
    };

    /// <summary>A dica: o nome do pacote, quantas tem e quem criou.</summary>
    public string Hint
    {
        get
        {
            if (Pack is not { } pack) return Title;
            var count = pack.Stickers.Count == 1 ? "1 figurinha" : $"{pack.Stickers.Count} figurinhas";
            var creator = pack.Creator.Length > 0 ? $" · de {pack.Creator}" : string.Empty;
            return $"{pack.Name} · {count}{creator}";
        }
    }

    public string Glyph => Kind switch
    {
        StickerTabKind.Recents => "",
        StickerTabKind.Favorites => "",
        _ => "",
    };

    /// <summary>Mostra o ícone enquanto a capa não abriu (ou quando o pacote está vazio).</summary>
    public bool HasGlyph => _cover is null;

    public ImageSource? Cover
    {
        get => _cover;
        set => Set(ref _cover, value, nameof(Cover), nameof(HasGlyph));
    }

    public bool IsSelected
    {
        get => _selected;
        set => Set(ref _selected, value, nameof(IsSelected));
    }
}

/// <summary>(1.5.0) Uma figurinha na grade do painel (a miniatura abre fora da thread da interface).</summary>
public sealed class StickerCell : RoomRowBase
{
    private ImageSource? _thumbnail;

    public StickerCell(StickerInfo info, Guid? packId)
    {
        Info = info;
        PackId = packId;
    }

    public StickerInfo Info { get; }

    /// <summary>O pacote da aba em que ela está (null: recentes, favoritas ou busca).</summary>
    public Guid? PackId { get; }

    public bool Animated => Info.Animated;
    public bool HasAudio => Info.HasAudio;

    public string Hint => Info.Name.Length > 0 ? $"{Info.Name} · {Info.Description}" : Info.Description;

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set => Set(ref _thumbnail, value, nameof(Thumbnail));
    }

    /// <summary>"Animada · com som (0:04) · 412 KB · 384×384".</summary>
    public string Details => $"{Info.Description} · {Math.Max(1, (int)Math.Round(Info.Size / 1024.0))} KB · {Info.Width}×{Info.Height}";
}
