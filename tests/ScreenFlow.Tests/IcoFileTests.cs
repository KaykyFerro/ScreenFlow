using ScreenFlow.Core;
using Xunit;

namespace ScreenFlow.Tests;

public class IcoFileTests
{
    private static byte[] FakePng(int extra) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Enumerable.Repeat((byte)extra, extra)];

    [Fact]
    public void Build_WritesHeaderDirectoryAndImages()
    {
        var small = FakePng(3);
        var big = FakePng(5);
        var ico = IcoFile.Build([(16, small), (256, big)]);
        Assert.Equal(6 + 16 * 2 + small.Length + big.Length, ico.Length);
        Assert.Equal(0, BitConverter.ToUInt16(ico, 0));
        Assert.Equal(1, BitConverter.ToUInt16(ico, 2));
        Assert.Equal(2, BitConverter.ToUInt16(ico, 4));
        // Primeira entrada: 16x16, 32 bits, tamanho e posição do PNG.
        Assert.Equal(16, ico[6]);
        Assert.Equal(16, ico[7]);
        Assert.Equal(32, BitConverter.ToUInt16(ico, 6 + 6));
        Assert.Equal(small.Length, BitConverter.ToInt32(ico, 6 + 8));
        Assert.Equal(38, BitConverter.ToInt32(ico, 6 + 12));
        // 256 vira 0 no diretório.
        Assert.Equal(0, ico[22]);
        Assert.Equal(38 + small.Length, BitConverter.ToInt32(ico, 22 + 12));
        Assert.Equal(big, ico[(38 + small.Length)..]);
    }

    [Fact]
    public void Build_RefusesBadInput()
    {
        Assert.Throws<ArgumentException>(() => IcoFile.Build([]));
        Assert.Throws<ArgumentException>(() => IcoFile.Build([(0, FakePng(1))]));
        Assert.Throws<ArgumentException>(() => IcoFile.Build([(300, FakePng(1))]));
        Assert.Throws<ArgumentException>(() => IcoFile.Build([(16, FakePng(1)), (16, FakePng(2))]));
        Assert.Throws<ArgumentException>(() => IcoFile.Build([(16, new byte[] { 1, 2, 3 })]));
    }

    [Fact]
    public void NameFor_ChangesWithTheColor()
    {
        Assert.Equal("screenflow-22c55e.ico", IcoFile.NameFor(0x22, 0xC5, 0x5E));
        Assert.NotEqual(IcoFile.NameFor(1, 2, 3), IcoFile.NameFor(1, 2, 4));
    }
}
