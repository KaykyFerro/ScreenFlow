using System.Security.Cryptography;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using ScreenFlow.NetBench;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

public sealed class NetBenchCliTests
{
    [Theory]
    [InlineData("eco --rendezvous wss://sinal.exemplo/v1", true)]
    [InlineData("eco --rendezvous ws://sinal.exemplo/v1", false)]          // sem TLS fora do loopback
    [InlineData("eco --rendezvous wss://u:s@sinal.exemplo/v1", false)]    // credencial no endereço
    [InlineData("eco", false)]
    [InlineData("medir screenflow://network/join/abc --sondas 50 --json", true)]
    [InlineData("medir --sondas 50", false)]
    [InlineData("medir x --sondas 0", false)]
    [InlineData("medir x --rajada-kib 999999", false)]
    [InlineData("medir x --porta 70000", false)]
    [InlineData("apagar tudo", false)]
    public void Arguments_are_validated(string line, bool valid)
        => Assert.Equal(valid, NetBenchCli.Options.Parse(line.Split(' ')) is not null);

    [Fact]
    public async Task Bad_invite_is_refused_without_touching_the_network()
    {
        var output = new StringWriter();
        Assert.Equal(65, await NetBenchCli.RunAsync(["medir", "screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"], output, CancellationToken.None));
        Assert.Contains("Convite inválido", output.ToString());
        Assert.Equal(64, await NetBenchCli.RunAsync([], output, CancellationToken.None));
    }

    [Fact]
    public void Measurement_invite_without_endpoints_round_trips()
    {
        using var signer = SpaceSigner.Create();
        var invite = new Invite(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16), DateTimeOffset.UtcNow.AddHours(1),
            signer.PublicKey, "Medição ScreenFlow", [], false, "wss://sinal.exemplo/v1");
        var token = InviteLink.ExtractToken(Invite.LinkPrefix + invite.Encode(signer));
        Assert.Equal(InviteError.None, Invite.TryDecode(token, DateTimeOffset.UtcNow, out var back));
        Assert.Empty(back!.Endpoints);
        Assert.Equal("wss://sinal.exemplo/v1", back.Rendezvous);
    }
}
