using ScreenFlow.Infrastructure.Media;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>(1.8.3) Voz, avisos e transmissões têm, cada um, a sua sessão e o seu nome no misturador de volume do Windows.</summary>
public sealed class AudioSessionIdentityTests
{
    [Fact]
    public void EachRoleHasItsOwnSessionAndName()
    {
        var roles = Enum.GetValues<AudioRole>();
        Assert.Equal(roles.Length, roles.Select(AudioOutputs.SessionOf).Distinct().Count());
        Assert.Equal(roles.Length, roles.Select(AudioOutputs.NameOf).Distinct().Count());
        Assert.DoesNotContain(Guid.Empty, roles.Select(AudioOutputs.SessionOf));
    }
}
