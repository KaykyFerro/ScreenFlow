using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.5.0) O formato dos campos dos anexos ([tipo][tamanho (2 bytes, big-endian)][valor]) é o mesmo na sala e no privado,
/// e as versões que já saíram leem assim: não pode mudar.
/// </summary>
public sealed class RoomFieldsTests
{
    [Fact]
    public void Write_UsesTypeThenBigEndianLengthThenValue()
    {
        using var stream = new MemoryStream();
        RoomFields.Write(stream, 4, [0xAA, 0xBB, 0xCC]);
        RoomFields.Write(stream, 2, []);
        Assert.Equal(new byte[] { 4, 0, 3, 0xAA, 0xBB, 0xCC, 2, 0, 0 }, stream.ToArray());
    }

    [Fact]
    public void Write_LongValueKeepsTheWholeLength()
    {
        using var stream = new MemoryStream();
        RoomFields.Write(stream, 3, new byte[300]);
        var bytes = stream.ToArray();
        Assert.Equal(RoomFields.HeaderBytes + 300, bytes.Length);
        Assert.Equal(new byte[] { 3, 1, 44 }, bytes[..3]);
    }

    [Fact]
    public void Write_RejectsValuesThatDoNotFitInTwoBytes()
    {
        using var stream = new MemoryStream();
        Assert.Throws<ArgumentException>(() => RoomFields.Write(stream, 2, new byte[ushort.MaxValue + 1]));
        Assert.Equal(0, stream.Length);
    }
}
