using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

public sealed class EmbedLinksTests
{
    private static EmbedInfo Resolve(string url)
    {
        Assert.True(ChatLinks.TryParse(url, out var uri));
        Assert.True(EmbedLinks.TryResolve(uri, out var info), url);
        return info;
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&playsinline=1")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&playsinline=1")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=90", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&playsinline=1&start=90")]
    [InlineData("https://m.youtube.com/shorts/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&playsinline=1")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=1m2s&list=x", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&playsinline=1&start=62")]
    [InlineData("https://www.instagram.com/reel/C1a2B3c4D5e/?igsh=abc", "https://www.instagram.com/p/C1a2B3c4D5e/embed/")]
    [InlineData("https://www.tiktok.com/@alguem/video/7301234567890123456", "https://www.tiktok.com/embed/v2/7301234567890123456")]
    [InlineData("https://vimeo.com/123456789", "https://player.vimeo.com/video/123456789")]
    [InlineData("https://drive.google.com/file/d/1AbCdEfGhIjKlMnOp/view?usp=sharing", "https://drive.google.com/file/d/1AbCdEfGhIjKlMnOp/preview")]
    [InlineData("https://docs.google.com/presentation/d/1AbCdEfGhIjKlMnOp/edit", "https://docs.google.com/presentation/d/1AbCdEfGhIjKlMnOp/embed")]
    public void KnownSitesGetTheOfficialEmbedAddress(string link, string embed) => Assert.Equal(embed, Resolve(link).EmbedUrl.AbsoluteUri);

    [Theory]
    [InlineData("https://example.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtube.com.evil.example/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://evil.example/youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=curto")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ\"onload=\"x")]
    [InlineData("https://www.youtube.com/@canal")]
    [InlineData("https://www.youtube.com:8443/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.tiktok.com/@alguem")]
    [InlineData("https://drive.google.com/drive/folders/1AbCdEfGhIjKlMnOp")]
    [InlineData("https://drive.google.com/uc?export=download&id=1AbCdEfGhIjKlMnOp")]
    [InlineData("https://www.instagram.com/alguem/")]
    public void OtherSitesAndOtherShapesStayPlainLinks(string link)
    {
        Assert.True(ChatLinks.TryParse(link, out var uri));
        Assert.False(EmbedLinks.TryResolve(uri, out _));
    }

    [Fact]
    public void PlayerOnlyNavigatesToItsOwnSites()
    {
        var info = Resolve("https://youtu.be/dQw4w9WgXcQ");
        Assert.True(EmbedLinks.IsAllowedNavigation(info, "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ"));
        Assert.False(EmbedLinks.IsAllowedNavigation(info, "https://evil.example/"));
        Assert.False(EmbedLinks.IsAllowedNavigation(info, "http://www.youtube.com/"));
        Assert.False(EmbedLinks.IsAllowedNavigation(info, "file:///C:/Windows/win.ini"));
        Assert.False(EmbedLinks.IsAllowedNavigation(info, "javascript:alert(1)"));
        Assert.False(EmbedLinks.IsAllowedNavigation(info, "https://www.youtube.com.evil.example/"));
    }

    [Theory]
    [InlineData("90", 90)]
    [InlineData("1m2s", 62)]
    [InlineData("1h", 3600)]
    [InlineData("abc", 0)]
    [InlineData("-5", 0)]
    [InlineData("99999999999", 0)]
    public void StartTimeIsClamped(string text, int seconds) => Assert.Equal(seconds, EmbedLinks.ParseSeconds(text));
}
