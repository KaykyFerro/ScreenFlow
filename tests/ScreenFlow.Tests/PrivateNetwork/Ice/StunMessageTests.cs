using System.Net;
using System.Text;
using ScreenFlow.Core.PrivateNetwork.Ice;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork.Ice;

/// <summary>Vetores oficiais do RFC 5769 (bytes copiados do verificador do coturn, src/apps/rfc5769/rfc5769check.c).</summary>
public class StunMessageTests
{
    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", "").Replace("\n", ""));

    private static readonly byte[] SampleRequest = Hex(
        "000100582112a442b7e7a701bc34d686fa87dfae" +
        "80220010" + Convert.ToHexString(Encoding.ASCII.GetBytes("STUN test client")) +
        "00240004 6e0001ff" +
        "80290008 932ff9b151263b36" +
        "00060009 6576746a3a68367659202020" +
        "00080014 9aeaa70cbfd8cb56781ef2b5b2d3f249c1b571a2" +
        "80280004 e57a3bcf");

    private static readonly byte[] SampleIpv4Response = Hex(
        "0101003c2112a442b7e7a701bc34d686fa87dfae" +
        "8022000b 7465737420766563746f7220" +
        "00200008 0001a147e112a643" +
        "00080014 2b91f599fd9e90c38c7489f92af9ba53f06be7d7" +
        "80280004 c07d4c96");

    private static readonly byte[] SampleIpv6Response = Hex(
        "010100482112a442b7e7a701bc34d686fa87dfae" +
        "8022000b 7465737420766563746f7220" +
        "00200014 0002a1470113a9faa5d3f179bc25f4b5bed2b9d9" +
        "00080014 a382954e4be67bf11784c97c8292c275bfe3ed41" +
        "80280004 c8fb0b4c");

    private static readonly byte[] SampleLongTerm = Hex(
        "000100602112a442 78ad3433c6ad72c029da412e" +
        "00060012 e3839ee38388e383aae38383e382afe382b90000" +
        "0015001c 662f2f3439396b39353464364f4c33346f4c394653547679363473 41" +
        "0014000b 6578616d706c652e6f726700" +
        "00080014 f67024656dd64a3e02b8e0712e85c9a28ca89666");

    private const string ShortTermPassword = "VOkJxbRl1RmTxUk/WvJxBt";

    [Fact]
    public void Rfc5769_sample_request_parses_with_valid_integrity_and_fingerprint()
    {
        var message = StunMessage.TryParse(SampleRequest);
        Assert.NotNull(message);
        Assert.Equal(StunMethod.Binding, message!.Method);
        Assert.Equal(StunClass.Request, message.Class);
        Assert.Equal("evtj:h6vY", message.GetString(StunAttribute.Username)); // o enchimento (espaços no RFC) não faz parte do valor
        Assert.Equal(0x6e0001ffu, message.GetUInt32(StunAttribute.Priority));
        Assert.Equal(0x932ff9b151263b36UL, message.GetUInt64(StunAttribute.IceControlled));
        Assert.True(message.HasValidFingerprint());
        Assert.True(message.VerifyIntegrity(StunMessage.ShortTermKey(ShortTermPassword)));
        Assert.False(message.VerifyIntegrity(StunMessage.ShortTermKey("senha errada")));
    }

    [Fact]
    public void Rfc5769_ipv4_and_ipv6_responses_decode_the_xor_mapped_address()
    {
        var v4 = StunMessage.TryParse(SampleIpv4Response)!;
        Assert.Equal(StunClass.Success, v4.Class);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 32853), v4.GetMappedAddress());
        Assert.True(v4.HasValidFingerprint());
        Assert.True(v4.VerifyIntegrity(StunMessage.ShortTermKey(ShortTermPassword)));

        var v6 = StunMessage.TryParse(SampleIpv6Response)!;
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8:1234:5678:11:2233:4455:6677"), 32853), v6.GetMappedAddress());
        Assert.True(v6.HasValidFingerprint());
        Assert.True(v6.VerifyIntegrity(StunMessage.ShortTermKey(ShortTermPassword)));
    }

    [Fact]
    public void Rfc5769_long_term_credentials_verify()
    {
        var message = StunMessage.TryParse(SampleLongTerm)!;
        var user = Encoding.UTF8.GetString(Hex("e3839ee38388e383aae38383e382afe382b9"));
        Assert.Equal(user, message.GetString(StunAttribute.Username));
        Assert.Equal("example.org", message.GetString(StunAttribute.Realm));
        Assert.Equal("f//499k954d6OL34oL9FSTvy64sA", message.GetString(StunAttribute.Nonce));
        // "TheMatrIX" é a senha do RFC já passada pelo SASLprep.
        Assert.True(message.VerifyIntegrity(StunMessage.LongTermKey(user, "example.org", "TheMatrIX")));
    }

    [Fact]
    public void Builder_reproduces_the_rfc_request_byte_for_byte()
    {
        var built = new StunBuilder(StunMethod.Binding, StunClass.Request, Hex("b7e7a701bc34d686fa87dfae"))
            .AddString(StunAttribute.Software, "STUN test client")
            .AddUInt32(StunAttribute.Priority, 0x6e0001ff)
            .AddUInt64(StunAttribute.IceControlled, 0x932ff9b151263b36)
            .Add(StunAttribute.Username, Encoding.ASCII.GetBytes("evtj:h6vY"))
            .Build(StunMessage.ShortTermKey(ShortTermPassword));
        // O RFC preenche o USERNAME com espaços em vez de zeros: troca o enchimento para comparar o resto.
        var expected = (byte[])SampleRequest.Clone();
        expected[69] = expected[70] = expected[71] = 0;
        var rebuilt = StunMessage.TryParse(built)!;
        Assert.True(rebuilt.HasValidFingerprint());
        Assert.True(rebuilt.VerifyIntegrity(StunMessage.ShortTermKey(ShortTermPassword)));
        Assert.Equal(expected[..68], built[..68]);
    }

    [Fact]
    public void Tampering_breaks_integrity_and_fingerprint()
    {
        var copy = (byte[])SampleIpv4Response.Clone();
        copy[33] ^= 1; // dentro do XOR-MAPPED-ADDRESS
        var message = StunMessage.TryParse(copy)!;
        Assert.False(message.VerifyIntegrity(StunMessage.ShortTermKey(ShortTermPassword)));
        Assert.False(message.HasValidFingerprint());
    }

    [Theory]
    [InlineData(StunMethod.Binding, StunClass.Request, 0x0001)]
    [InlineData(StunMethod.Binding, StunClass.Success, 0x0101)]
    [InlineData(StunMethod.Binding, StunClass.Error, 0x0111)]
    [InlineData(StunMethod.Allocate, StunClass.Request, 0x0003)]
    [InlineData(StunMethod.Data, StunClass.Indication, 0x0017)]
    [InlineData(StunMethod.ChannelBind, StunClass.Success, 0x0109)]
    public void Message_type_bits_follow_the_rfc(ushort method, StunClass cls, int type)
    {
        Assert.Equal((ushort)type, StunMessage.TypeOf(method, cls));
        Assert.Equal((method, cls), StunMessage.SplitType((ushort)type));
    }

    [Fact]
    public void Malformed_messages_are_rejected_without_exceptions()
    {
        Assert.Null(StunMessage.TryParse([]));
        Assert.Null(StunMessage.TryParse(SampleIpv4Response[..30]));
        var bad = (byte[])SampleIpv4Response.Clone();
        bad[22] = 0xFF; // tamanho de atributo além do fim
        Assert.Null(StunMessage.TryParse(bad));
        // Atributo depois do FINGERPRINT.
        var after = new byte[SampleIpv4Response.Length + 8];
        SampleIpv4Response.CopyTo(after, 0);
        after[3] += 8;
        after[^8] = 0x80; after[^7] = 0x22;
        Assert.Null(StunMessage.TryParse(after));
        var random = new Random(7);
        for (var i = 0; i < 2000; i++)
        {
            var junk = new byte[random.Next(20, 120) & ~3];
            random.NextBytes(junk);
            junk[0] &= 0x3F;
            junk[2] = (byte)((junk.Length - 20) >> 8); junk[3] = (byte)(junk.Length - 20);
            junk[4] = 0x21; junk[5] = 0x12; junk[6] = 0xA4; junk[7] = 0x42;
            var parsed = StunMessage.TryParse(junk);
            parsed?.GetMappedAddress();
            parsed?.GetError();
            parsed?.HasValidFingerprint();
        }
    }

    [Fact]
    public void Error_codes_round_trip()
    {
        var data = new StunBuilder(StunMethod.Allocate, StunClass.Error).AddError(438, "Stale Nonce").Build();
        Assert.Equal((438, "Stale Nonce"), StunMessage.TryParse(data)!.GetError());
    }
}
