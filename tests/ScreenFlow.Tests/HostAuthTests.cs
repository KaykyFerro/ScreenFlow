using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(Segurança) "host-auth-v1": o host assina o Challenge e quem assiste confere antes do PIN.</summary>
public sealed class HostAuthTests
{
    private static byte[] Transcript(string viewer = "chave-viewer", string host = "chave-host", string nonce = "nonce")
        => SessionCrypto.Transcript(viewer, host, nonce);

    [Fact]
    public void AValidHostSignatureVerifies()
    {
        using var signer = SpaceSigner.Create();
        var (key, signature) = HostAuth.Sign(signer, Transcript(), pinRequired: true, membersOnly: false, "PC da Ana");
        Assert.Equal(signer.PublicKeyText, key);
        Assert.True(HostAuth.Verify(key, signature, Transcript(), true, false, "PC da Ana", out var verified));
        Assert.Equal(signer.PublicKey, verified);
    }

    [Fact]
    public void ChangingTheTranscriptPinRequiredMembersOnlyOrNameBreaksTheSignature()
    {
        using var signer = SpaceSigner.Create();
        var (key, signature) = HostAuth.Sign(signer, Transcript(), pinRequired: true, membersOnly: false, "PC da Ana");
        Assert.False(HostAuth.Verify(key, signature, Transcript(viewer: "outro-viewer"), true, false, "PC da Ana", out _));
        Assert.False(HostAuth.Verify(key, signature, Transcript(host: "outra-chave-ecdh"), true, false, "PC da Ana", out _));
        Assert.False(HostAuth.Verify(key, signature, Transcript(nonce: "outro-nonce"), true, false, "PC da Ana", out _));
        // Quem está no meio não troca "pede PIN" por "não pede", nem o "só para membros", nem o nome.
        Assert.False(HostAuth.Verify(key, signature, Transcript(), false, false, "PC da Ana", out _));
        Assert.False(HostAuth.Verify(key, signature, Transcript(), true, true, "PC da Ana", out _));
        Assert.False(HostAuth.Verify(key, signature, Transcript(), true, false, "PC do Beto", out var none));
        Assert.Empty(none);
    }

    [Fact]
    public void AnotherKeyOrGarbageDoesNotVerify()
    {
        using var signer = SpaceSigner.Create();
        using var other = SpaceSigner.Create();
        var (_, signature) = HostAuth.Sign(signer, Transcript(), false, false, "PC");
        Assert.False(HostAuth.Verify(other.PublicKeyText, signature, Transcript(), false, false, "PC", out _));
        Assert.False(HostAuth.Verify(null, signature, Transcript(), false, false, "PC", out _));
        Assert.False(HostAuth.Verify(signer.PublicKeyText, null, Transcript(), false, false, "PC", out _));
        Assert.False(HostAuth.Verify(signer.PublicKeyText, "não é base64!", Transcript(), false, false, "PC", out _));
        Assert.False(HostAuth.Verify("AAAA", signature, Transcript(), false, false, "PC", out _));
        Assert.False(HostAuth.Verify(signer.PublicKeyText, Convert.ToBase64String(new byte[64]), Transcript(), false, false, "PC", out _));
    }

    [Fact]
    public void AMemberSignatureIsNotAHostSignature()
    {
        using var signer = SpaceSigner.Create();
        var transcript = Transcript();
        // A mesma chave assinando como quem assiste (transmissão só para membros) não vale como prova de host.
        var member = StreamAccess.CreateMemberProof(signer, Guid.NewGuid(), transcript);
        Assert.False(HostAuth.Verify(member.PublicKey, member.Signature, transcript, false, false, "PC", out _));
        Assert.False(HostAuth.Verify(member.PublicKey, member.Signature, transcript, true, true, "PC", out _));
        // E o contrário: o que o host assina não começa como o que o membro assina.
        var statement = HostAuth.Statement(transcript, false, false, "PC");
        Assert.False(statement.AsSpan().StartsWith("SF membro assiste1|"u8));
        Assert.True(statement.AsSpan().StartsWith("SF host transmite1|"u8));
    }

    private static readonly byte[] KeyA = [0x04, .. Enumerable.Repeat((byte)1, 64)];
    private static readonly byte[] KeyB = [0x04, .. Enumerable.Repeat((byte)2, 64)];

    [Theory]
    // presença, fixada, mostrada → decisão
    [InlineData(null, null, "A", HostTrustDecision.New)]
    [InlineData(null, "A", "A", HostTrustDecision.Match)]
    [InlineData(null, "A", "B", HostTrustDecision.Changed)]
    [InlineData(null, "A", null, HostTrustDecision.Downgrade)]
    [InlineData(null, null, null, HostTrustDecision.Legacy)]
    [InlineData("A", null, "A", HostTrustDecision.Match)]
    [InlineData("A", null, "B", HostTrustDecision.Changed)]
    [InlineData("A", "B", "A", HostTrustDecision.Changed)] // a presença nunca sobrepõe a fixada (outro membro poderia anunciá-la)
    [InlineData("B", "A", "A", HostTrustDecision.Changed)] // presença divergente da chave mostrada também avisa
    [InlineData("A", "A", "B", HostTrustDecision.Changed)]
    [InlineData("A", null, null, HostTrustDecision.Legacy)] // pessoa conhecida com app antigo, nada fixado
    [InlineData("A", "A", null, HostTrustDecision.Downgrade)]
    public void TrustTable(string? presence, string? pinned, string? presented, HostTrustDecision expected)
    {
        static byte[] Key(string? name) => name switch { "A" => KeyA, "B" => KeyB, _ => [] };
        Assert.Equal(expected, HostTrust.Evaluate(Key(presence), Key(pinned), Key(presented)));
    }

    [Fact]
    public void AnOldChallengeWithoutTheNewFieldsReadsAsNulls()
    {
        // Como um host 1.7.x manda (sem hostKey nem hostSignature).
        var old = """{"t":"challenge","hostName":"PC antigo","publicKey":"chave","nonce":"n","pinRequired":true,"membersOnly":false}"""u8;
        var challenge = Assert.IsType<ChallengeMessage>(ControlFraming.Deserialize(old));
        Assert.Null(challenge.HostKey);
        Assert.Null(challenge.HostSignature);
        Assert.True(challenge.PinRequired);

        // E o novo, de ida e volta.
        using var signer = SpaceSigner.Create();
        var (key, signature) = HostAuth.Sign(signer, Transcript(), true, false, "PC");
        var frame = ControlFraming.Serialize(new ChallengeMessage("PC", "chave", "n", true, false, key, signature));
        var back = Assert.IsType<ChallengeMessage>(ControlFraming.Deserialize(frame.AsSpan(4)));
        Assert.Equal((key, signature), (back.HostKey, back.HostSignature));
        // Um Hello que anuncia o recurso.
        var hello = new HelloMessage(1, "1.8.0", "PC", [], 1, 1, 1, 1, "k", [HostAuth.Feature]);
        Assert.True(hello.Supports("HOST-AUTH-V1"));
    }

    [Fact]
    public void PinsAreKeyedByAddressAndPortAndBounded()
    {
        var pins = new Dictionary<string, TrustedHostKey>();
        var t0 = DateTimeOffset.UnixEpoch;
        Assert.Equal("26.1.2.3:47801", HostKeyPins.Key(" 26.1.2.3 ", 47801));
        Assert.Equal("pc-ana:47801", HostKeyPins.Key("PC-Ana", 47801));
        HostKeyPins.Pin(pins, "26.1.2.3:47801", KeyA, t0);
        Assert.Equal(KeyA, HostKeyPins.Find(pins, "26.1.2.3:47801"));
        Assert.Null(HostKeyPins.Find(pins, "26.1.2.3:47802"));
        Assert.Null(HostKeyPins.Find(null, "26.1.2.3:47801"));
        Assert.Throws<ArgumentException>(() => HostKeyPins.Pin(pins, "x:1", new byte[10], t0));
        // Guardada mal formada vale como nada.
        pins["ruim:1"] = new TrustedHostKey("lixo", t0);
        Assert.Null(HostKeyPins.Find(pins, "ruim:1"));

        for (var i = 0; i < HostKeyPins.Capacity + 20; i++) HostKeyPins.Pin(pins, $"10.0.0.{i}:1", KeyB, t0.AddMinutes(i + 1));
        Assert.Equal(HostKeyPins.Capacity, pins.Count);
        // Saíram as vistas há mais tempo; a última fixada ficou.
        Assert.False(pins.ContainsKey("26.1.2.3:47801"));
        Assert.True(pins.ContainsKey($"10.0.0.{HostKeyPins.Capacity + 19}:1"));
    }
}
