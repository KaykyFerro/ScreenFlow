using System.Net;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

public sealed class IceSignalTests
{
    private static IceSignal Sample(SpaceSigner signer, byte[]? inviteId = null) => new(
        IceSignalKind.Offer, IceSignal.NewSessionId(), DateTimeOffset.UtcNow, "ufr4g", new string('s', 24),
        [
            new IceCandidate(IceCandidateType.Host, new IPEndPoint(IPAddress.Parse("192.168.1.10"), 47820), 2130706431, "abc"),
            new IceCandidate(IceCandidateType.ServerReflexive, new IPEndPoint(IPAddress.Parse("2804:14c:5a:1::10"), 47820), 1694498815, "def"),
        ],
        signer.PublicKey, inviteId);

    [Fact]
    public void Signed_signal_round_trips_and_keeps_candidates()
    {
        using var signer = SpaceSigner.Create();
        var signal = Sample(signer);

        var decoded = IceSignal.TryDecode(signal.Encode(signer));

        Assert.NotNull(decoded);
        Assert.Equal(signal.SessionId, decoded!.Signal.SessionId);
        Assert.Equal("ufr4g", decoded.Signal.Ufrag);
        Assert.Equal(2, decoded.Signal.Candidates.Count);
        Assert.Equal(signal.Candidates[1].Endpoint, decoded.Signal.Candidates[1].Endpoint);
        Assert.Equal(signer.PublicKey, decoded.Signal.SenderKey);
        Assert.Null(decoded.Mac);
        Assert.True(decoded.Signal.IsFresh(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Any_changed_byte_breaks_the_signature()
    {
        using var signer = SpaceSigner.Create();
        var data = Sample(signer).Encode(signer);
        for (var i = 0; i < data.Length; i += 7)
        {
            var copy = (byte[])data.Clone();
            copy[i] ^= 0x20;
            Assert.Null(IceSignal.TryDecode(copy));
        }
    }

    [Fact]
    public void A_relay_or_signaling_server_cannot_swap_the_sender_key()
    {
        using var guest = SpaceSigner.Create();
        using var attacker = SpaceSigner.Create();
        var data = Sample(guest).Encode(guest);
        // Troca a chave pelo atacante sem poder assinar com a do convidado.
        var keyAt = data.AsSpan().IndexOf(guest.PublicKey);
        attacker.PublicKey.CopyTo(data, keyAt);
        Assert.Null(IceSignal.TryDecode(data));
    }

    [Fact]
    public void Invite_mac_is_verified_by_the_host_without_spending_a_use()
    {
        using var guest = SpaceSigner.Create();
        var book = new InviteBook();
        var now = DateTimeOffset.UtcNow;
        var (_, credential) = book.Create(now, TimeSpan.FromHours(1), 1, false)!.Value;
        var data = Sample(guest, credential.Id).Encode(guest, IceSignal.InviteMacKey(credential.Secret));

        var decoded = IceSignal.TryDecode(data)!;

        Assert.Equal(credential.Id, decoded.Signal.InviteId);
        Assert.True(book.VerifyOfferMac(decoded.Signal.InviteId!, decoded.MacCoveredBody, decoded.Mac!, now));
        Assert.True(book.VerifyOfferMac(decoded.Signal.InviteId!, decoded.MacCoveredBody, decoded.Mac!, now), "conferir não gasta vaga");
        Assert.True(book.TryRedeem(credential, now, out _));
        // Com a vaga usada, o convite não autoriza mais pedidos de caminho.
        Assert.False(book.VerifyOfferMac(decoded.Signal.InviteId!, decoded.MacCoveredBody, decoded.Mac!, now));
    }

    [Fact]
    public void Wrong_invite_secret_fails_the_mac()
    {
        using var guest = SpaceSigner.Create();
        var book = new InviteBook();
        var now = DateTimeOffset.UtcNow;
        var (_, credential) = book.Create(now, TimeSpan.FromHours(1), 5, false)!.Value;
        var data = Sample(guest, credential.Id).Encode(guest, IceSignal.InviteMacKey(new byte[16]));

        var decoded = IceSignal.TryDecode(data)!;

        Assert.False(book.VerifyOfferMac(decoded.Signal.InviteId!, decoded.MacCoveredBody, decoded.Mac!, now));
    }

    [Fact]
    public void Old_signals_and_repeats_are_rejected()
    {
        using var signer = SpaceSigner.Create();
        var old = Sample(signer) with { Time = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10) };
        Assert.False(IceSignal.TryDecode(old.Encode(signer))!.Signal.IsFresh(DateTimeOffset.UtcNow));

        var guard = new IceReplayGuard();
        var session = IceSignal.NewSessionId();
        Assert.True(guard.FirstTime(session, IceSignalKind.Offer, DateTimeOffset.UtcNow));
        Assert.False(guard.FirstTime(session, IceSignalKind.Offer, DateTimeOffset.UtcNow));
        Assert.True(guard.FirstTime(session, IceSignalKind.Answer, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Garbage_never_throws()
    {
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var data = new byte[random.Next(0, 600)];
            random.NextBytes(data);
            if (data.Length >= 4 && i % 2 == 0) "SFI1"u8.CopyTo(data);
            Assert.Null(IceSignal.TryDecode(data));
        }
    }

    [Fact]
    public void Invite_with_rendezvous_uses_sfn2_and_without_stays_sfn1()
    {
        using var host = SpaceSigner.Create();
        var endpoints = new[] { new IPEndPoint(IPAddress.Parse("203.0.113.10"), 47820) };
        var plain = new Invite(new byte[16], new byte[16], new byte[16], DateTimeOffset.UtcNow.AddHours(1), host.PublicKey, "Rede", endpoints, false);
        var withUrl = plain with { Rendezvous = "wss://sinal.exemplo.com.br/v1" };

        var tokenPlain = plain.Encode(host);
        var tokenUrl = withUrl.Encode(host);

        Assert.StartsWith("SFN1", System.Text.Encoding.ASCII.GetString(Base64Url.Decode(tokenPlain)!, 0, 4));
        Assert.StartsWith("SFN2", System.Text.Encoding.ASCII.GetString(Base64Url.Decode(tokenUrl)!, 0, 4));
        Assert.Equal(InviteError.None, Invite.TryDecode(tokenPlain, DateTimeOffset.UtcNow, out var a));
        Assert.Null(a!.Rendezvous);
        Assert.Equal(InviteError.None, Invite.TryDecode(tokenUrl, DateTimeOffset.UtcNow, out var b));
        Assert.Equal("wss://sinal.exemplo.com.br/v1", b!.Rendezvous);
        Assert.Equal(endpoints, b.Endpoints);
    }

    [Theory]
    [InlineData("ws://sinal.exemplo.com.br", false)]
    [InlineData("https://sinal.exemplo.com.br", false)]
    [InlineData("wss://usuario:senha@sinal.exemplo.com.br", false)]
    [InlineData("wss://sinal.exemplo.com.br/v1", true)]
    [InlineData("ws://127.0.0.1:8080/v1", true)]
    [InlineData("", false)]
    public void Only_safe_rendezvous_urls_are_accepted(string url, bool ok) => Assert.Equal(ok, Invite.IsValidRendezvous(url));

    [Fact]
    public void Changing_the_rendezvous_url_breaks_the_invite_signature()
    {
        using var host = SpaceSigner.Create();
        var invite = new Invite(new byte[16], new byte[16], new byte[16], DateTimeOffset.UtcNow.AddHours(1), host.PublicKey, "Rede", [], false, "wss://aaaa.exemplo.com.br");
        var data = Base64Url.Decode(invite.Encode(host))!;
        var at = data.AsSpan().IndexOf("aaaa"u8);
        "bbbb"u8.CopyTo(data.AsSpan(at));
        Assert.Equal(InviteError.BadSignature, Invite.TryDecode(Base64Url.Encode(data), DateTimeOffset.UtcNow, out _));
    }
}
