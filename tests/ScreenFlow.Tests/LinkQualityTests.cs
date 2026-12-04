using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.6) O aviso AO VIVO mostra a perda de pacotes de quem perde ou tem o ping acima de 100 ms.</summary>
public class LinkQualityTests
{
    [Theory]
    [InlineData(0.0, 20, false)]
    [InlineData(0.004, 40, false)]
    [InlineData(0.005, 40, true)]
    [InlineData(0.0, 100, false)]
    [InlineData(0.0, 101, true)]
    [InlineData(0.05, 300, true)]
    public void OnlyAboveTheLimitsIsShown(double lossRate, double ping, bool poor)
        => Assert.Equal(poor, LinkQuality.From(lossRate, ping).Poor);

    [Fact]
    public void TextShowsTheLossAndTheHighPing()
    {
        Assert.Equal(string.Empty, LinkQuality.From(0.001, 30).Describe());
        Assert.Equal("2,3% perda", LinkQuality.From(0.023, 60).Describe());
        Assert.Equal("0% perda · 134 ms", LinkQuality.From(0, 134).Describe());
        Assert.Equal("12% perda · 310 ms", LinkQuality.From(0.12, 310).Describe());
    }

    [Fact]
    public void SeverityIsRedForBigLossOrVeryHighPing()
    {
        Assert.False(LinkQuality.From(0.01, 120).Severe);
        Assert.True(LinkQuality.From(0.03, 20).Severe);
        Assert.True(LinkQuality.From(0, 251).Severe);
    }

    [Fact]
    public void NonsenseNumbersAreSafe()
    {
        Assert.False(LinkQuality.From(double.NaN, double.PositiveInfinity).Poor);
        Assert.Equal(100, LinkQuality.From(5, 0).LossPercent);
        Assert.False(LinkQuality.From(-1, -5).Poor);
    }
}
