using ScreenFlow.Core.Chat;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.2) GIFs e figurinhas do KLIPY e os emojis do padrão Unicode.</summary>
public sealed class KlipyApiTests
{
    private const string Key = "Abc123_test-KEY";

    [Fact]
    public void SearchAndTrendingUrlsFollowTheDocs()
    {
        var search = KlipyApi.SearchUri(Key, KlipyKind.Gifs, "gato feliz", 2, "c1", "BR");
        Assert.Equal("https", search.Scheme);
        Assert.Equal("api.klipy.com", search.Host);
        Assert.Equal($"/api/v1/{Key}/gifs/search", search.AbsolutePath);
        Assert.Contains("q=gato%20feliz", search.Query);
        Assert.Contains("page=2", search.Query);
        Assert.Contains("customer_id=c1", search.Query);
        Assert.Contains("locale=br", search.Query);

        var trending = KlipyApi.SearchUri(Key, KlipyKind.Stickers, "  ", 1, "c1", null);
        Assert.Equal($"/api/v1/{Key}/stickers/trending", trending.AbsolutePath);
        Assert.DoesNotContain("q=", trending.Query);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("abc/../../admin1234")]
    [InlineData("abc?x=1&y=2345678")]
    public void InvalidKeysAreRefused(string? key)
    {
        Assert.False(KlipyApi.IsValidKey(key));
        if (key is not null) Assert.Throws<ArgumentException>(() => KlipyApi.SearchUri(key, KlipyKind.Gifs, "x", 1, "c", null));
    }

    [Fact]
    public void ParseKeepsGifsAndSkipsAdsAndForeignUrls()
    {
        const string json = """
        {"result":true,"data":{"data":[
          {"id":1,"slug":"cat-1","title":"Cat","type":"gif","file":{
            "md":{"gif":{"url":"https://static.klipy.com/a/md.gif","width":320,"height":240,"size":500000}},
            "xs":{"gif":{"url":"https://static.klipy.com/a/xs.gif","width":90,"height":68,"size":40000}}}},
          {"id":2,"slug":"ad-1","type":"ad","file":{"md":{"gif":{"url":"https://static.klipy.com/b/md.gif","width":1,"height":1,"size":1}}}},
          {"id":3,"slug":"evil","type":"gif","file":{"md":{"gif":{"url":"https://evil.example/x.gif","width":1,"height":1,"size":1}}}},
          {"id":4,"slug":"huge","type":"gif","file":{
            "md":{"gif":{"url":"https://static.klipy.com/c/md.gif","width":800,"height":600,"size":99000000}},
            "sm":{"gif":{"url":"https://static.klipy.com/c/sm.gif","width":200,"height":150,"size":900000}}}}
        ],"current_page":1,"per_page":24,"has_next":true}}
        """;
        var page = KlipyApi.Parse(json);
        Assert.True(page.HasNext);
        Assert.Equal(["cat-1", "huge"], page.Items.Select(i => i.Slug));
        var cat = page.Items[0];
        Assert.Equal("https://static.klipy.com/a/xs.gif", cat.Preview.ToString());
        Assert.Equal("https://static.klipy.com/a/md.gif", cat.File.ToString());
        Assert.Equal(320, cat.Width);
        // O md passa do limite do chat: vai o sm.
        Assert.Equal("https://static.klipy.com/c/sm.gif", page.Items[1].File.ToString());
    }

    [Fact]
    public void RejectedKeyBecomesAFriendlyError()
    {
        var error = Assert.Throws<InvalidOperationException>(() => KlipyApi.Parse("""{"result":false,"errors":{"message":["The provided API key is invalid."]}}"""));
        Assert.Contains("chave", error.Message);
    }

    [Fact]
    public void EmojiCatalogParsesGroupsAndSearchesByName()
    {
        var all = EmojiCatalog.Parse("# comentário\n#Carinhas\n😀\tgrinning face\n😂\tface with tears of joy\n#Animais\n🐱\tcat face\n");
        Assert.Equal(3, all.Count);
        Assert.Equal("Animais", all[2].Group);
        Assert.Equal(["😂"], EmojiCatalog.Search(all, "tears JOY").Select(e => e.Emoji));
        Assert.Equal(3, EmojiCatalog.Search(all, " ").Count());
    }

    [Fact]
    public void ShippedEmojiListLoads()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "ScreenFlow.App", "Assets", "emoji.txt"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "src", "ScreenFlow.App", "Assets", "emoji.txt");
        var all = EmojiCatalog.Parse(File.ReadAllText(path));
        Assert.True(all.Count > 1500);
        Assert.Contains(all, e => e.Emoji == "😀");
        Assert.Equal(9, all.Select(e => e.Group).Distinct().Count());
    }
}
