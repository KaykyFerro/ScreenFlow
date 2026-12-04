using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

public class WindowsStartupTests
{
    private const string Exe = @"C:\Program Files\ScreenFlow\ScreenFlow.exe";

    [Fact]
    public void Command_QuotesThePathAndStartsInTheTray()
    {
        Assert.Equal("\"C:\\Program Files\\ScreenFlow\\ScreenFlow.exe\" --bandeja", WindowsStartup.Command(Exe));
        Assert.True(WindowsStartup.PointsTo(WindowsStartup.Command(Exe), Exe));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("C:\\a\"b.exe")]
    public void Command_RefusesBadPaths(string path) => Assert.Throws<ArgumentException>(() => WindowsStartup.Command(path));

    [Theory]
    [InlineData("\"c:\\program files\\screenflow\\screenflow.exe\" --bandeja", true)]
    [InlineData("C:\\Tools\\ScreenFlow.exe --bandeja", false)]
    [InlineData("\"C:\\Program Files\\ScreenFlow\\ScreenFlow.exe.bak\"", false)]
    [InlineData("\"", false)]
    [InlineData(null, false)]
    public void PointsTo_OnlyThisCopy(string? command, bool expected) => Assert.Equal(expected, WindowsStartup.PointsTo(command, Exe));

    [Fact]
    public void PointsTo_UnquotedPathWithoutSpaces()
        => Assert.True(WindowsStartup.PointsTo(@"C:\SF\ScreenFlow.exe --bandeja", @"C:\SF\ScreenFlow.exe"));

    [Fact]
    public void StartsInTray_ReadsTheArgument()
    {
        Assert.True(WindowsStartup.StartsInTray(["--bandeja"]));
        Assert.True(WindowsStartup.StartsInTray(["--MINIMIZED"]));
        Assert.False(WindowsStartup.StartsInTray(["--capturas", "x"]));
        Assert.False(WindowsStartup.StartsInTray([]));
    }
}
