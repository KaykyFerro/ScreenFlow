using System.Security.Cryptography;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.8.0) Os achados da revisão final independente, cada um com o teste que o reproduzia.</summary>
public sealed class ReviewFixesTests
{
    [Fact]
    public void CallCipherNeverRepeatsNonceWhenVoiceRestarts()
    {
        var call = CallSignal.NewCallId();
        var secret = CallSignal.NewSecret();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var sender = new CallMediaCipher(secret, call, a);
        var receiver = new CallMediaCipher(secret, call, b);
        var frame = RandomNumberGenerator.GetBytes(60);

        for (uint i = 0; i < 50; i++) Assert.True(receiver.TryOpen(a, i, sender.Seal(i, frame, default), out _, out _));
        // A voz foi religada (troca de microfone): o VoiceEngine novo recomeça a sequência em 0.
        var first = sender.Seal(0, frame, default);
        var again = sender.Seal(0, frame, default);
        // Mesma sequência, mesma chave: a época tem que mudar (nonce do AES-GCM nunca se repete).
        Assert.NotEqual(first.AsSpan(0, CallMediaCipher.EpochBytes).ToArray(), again.AsSpan(0, CallMediaCipher.EpochBytes).ToArray());
        Assert.NotEqual(first, again);
        // E quem ouve volta a aceitar os quadros depois de religar (antes: 0 de 400).
        var accepted = 0;
        for (uint i = 1; i < 400; i++) if (receiver.TryOpen(a, i, sender.Seal(i, frame, default), out _, out _)) accepted++;
        Assert.Equal(399, accepted);
    }

    [Fact]
    public void ImpostorWithSameNameFromAnotherAddressIsNotSilentlyMerged()
    {
        var requests = new RemoteControlRequests();
        var at = new DateTimeOffset(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);
        var real = new RemoteControlRequest(Guid.NewGuid(), "Ana", RemoteControlScope.Mouse, at, "26.1.2.3", IdentityVerified: false);
        var impostor = real with { ViewerId = Guid.NewGuid(), Address = "26.9.9.9", At = at.AddSeconds(5) };
        Assert.Equal(RequestOutcome.New, requests.Submit(real));
        Assert.Equal(RequestOutcome.New, requests.Submit(impostor));
        // Recusar o impostor não bloqueia a pessoa de verdade (outro endereço) quando ela reconecta.
        requests.Deny(impostor.ViewerId, impostor.Name, at.AddSeconds(6));
        Assert.Equal(RequestOutcome.Duplicate, requests.Submit(real with { ViewerId = Guid.NewGuid(), At = at.AddSeconds(7) }));
        Assert.Equal(RequestOutcome.Blocked, requests.Submit(impostor with { ViewerId = Guid.NewGuid(), At = at.AddSeconds(8) }));
    }

    [Fact]
    public void FirewallScriptRemovesStaleCustomPortRulesOfThisProgramOnly()
    {
        const string exe = @"C:\Users\O'Brien\AppData\Local\Programs\ScreenFlow\ScreenFlow.exe";
        var script = FirewallRules.Script(FirewallRules.DefaultApp, null, exe);
        Assert.Contains("Get-NetFirewallRule -Direction Inbound -DisplayName 'ScreenFlow *'", script);
        Assert.Contains(@".Program -eq 'C:\Users\O''Brien\AppData\Local\Programs\ScreenFlow\ScreenFlow.exe'", script);
        // A limpeza vem antes de recriar as regras atuais.
        Assert.True(script.IndexOf("Remove-NetFirewallRule", StringComparison.Ordinal) < script.IndexOf("add rule", StringComparison.Ordinal));
    }

    [Fact]
    public void LargeRealKeyframeIsAcceptedByTheViewer()
    {
        // 6 MB (encoder que estourou o VBV) cabe; o Count forjado de 65.535 continua recusado.
        Assert.True(6_000_000 / Packetizer.DefaultPayloadSize + 1 <= Packetizer.MaximumReceivedPacketsPerFrame);
        Assert.True(Packetizer.MaximumReceivedPacketsPerFrame < ushort.MaxValue);
    }

    [Fact]
    public void RetransmissionsArePacedAtMostThreeTimesTheNormalRate()
    {
        // 500 retransmissões de 1.200 B num ritmo de 20 Mbps (2,5 MB/s). Antes saíam em ~13 ms (~370 Mbps); agora no
        // máximo a 3× o ritmo normal: ~80 ms.
        var now = TimeSpan.Zero;
        var queue = new PacedQueue<int>(20_000_000 / 8.0, now);
        for (var i = 0; i < 500; i++) queue.EnqueueUrgent(i, 1_200, now);
        var batch = new List<int>();
        while (batch.Count < 500 && now < TimeSpan.FromSeconds(2))
        {
            now += TimeSpan.FromMilliseconds(1);
            queue.Take(now, batch);
        }
        Assert.Equal(500, batch.Count);
        var mbps = 500 * 1_200 * 8 / now.TotalSeconds / 1_000_000;
        Assert.InRange(mbps, 20, 20 * PacedQueue<int>.UrgentBoost * 1.15);
    }
}
