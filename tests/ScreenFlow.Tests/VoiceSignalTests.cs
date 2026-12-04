using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.2) O ping da voz: o aviso de ida e volta e as barras do sinal.</summary>
public sealed class VoiceSignalTests
{
    private static readonly Guid Ana = new("0f1e2d3c-4b5a-4968-8776-a5b4c3d2e1f0");

    [Theory]
    [InlineData(false, 1234567890123L)]
    [InlineData(true, -5L)]
    public void PingRoundTripsThroughThePacket(bool reply, long stamp)
    {
        var packet = RoomPacket.ChatControl(Ana, new PingNotice(reply, stamp));
        Assert.True(RoomPacket.TryReadHeader(packet, out var type, out var sender));
        Assert.Equal(RoomPacketType.ChatControl, type);
        Assert.Equal(Ana, sender);
        Assert.True(RoomPacket.TryReadChatControl(RoomPacket.Body(packet), out var read));
        Assert.Equal(new PingNotice(reply, stamp), read);
    }

    [Fact]
    public void MalformedPingIsRejected()
    {
        var body = RoomPacket.Body(RoomPacket.ChatControl(Ana, new PingNotice(false, 7))).ToArray();
        Assert.False(RoomPacket.TryReadChatControl(body[..^1], out _));
        body[1] = 2;
        Assert.False(RoomPacket.TryReadChatControl(body, out _));
    }

    [Theory]
    [InlineData(null, 0, "TextSubtle")]
    [InlineData(12.0, 3, "Success")]
    [InlineData(80.0, 3, "Success")]
    [InlineData(81.0, 2, "Amber")]
    [InlineData(160.0, 2, "Amber")]
    [InlineData(400.0, 1, "Danger")]
    public void BarsAndColorFollowThePing(double? ping, int bars, string brush)
    {
        var level = SignalLevel.Of(ping);
        Assert.Equal(bars, level.Bars);
        Assert.Equal(brush, level.Brush);
    }
}
