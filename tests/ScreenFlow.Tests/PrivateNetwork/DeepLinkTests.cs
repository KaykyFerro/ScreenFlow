using System.IO.Pipes;
using System.Text;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

public sealed class DeepLinkTests
{
    private static readonly string Token = new('A', 60);
    private static string Link => Invite.LinkPrefix + Token;

    [Fact]
    public void A_plain_launch_is_not_a_link()
    {
        Assert.Equal(DeepLinkKind.None, DeepLink.Parse([]).Kind);
        Assert.Equal(DeepLinkKind.None, DeepLink.Parse(["--bandeja"]).Kind);
        Assert.Equal(DeepLinkKind.None, DeepLink.Parse(["--servidor", "x"]).Kind);
    }

    [Fact]
    public void The_only_argument_being_a_valid_link_is_accepted()
    {
        var request = DeepLink.Parse([Link]);
        Assert.Equal(DeepLinkKind.Invite, request.Kind);
        Assert.Equal(Token, request.Token);
        Assert.Equal(DeepLinkKind.Invite, DeepLink.Parse([Link.Replace("screenflow", "SCREENFLOW")]).Kind);     // esquema não diferencia maiúsculas
    }

    [Theory]
    [InlineData("--bandeja")]
    [InlineData("--servidor")]
    [InlineData("--entrar")]
    public void Extra_arguments_next_to_a_link_reject_everything(string extra)
    {
        Assert.Equal(DeepLinkKind.Rejected, DeepLink.Parse([Link, extra]).Kind);
        Assert.Equal(DeepLinkKind.Rejected, DeepLink.Parse([extra, Link]).Kind);
    }

    [Theory]
    [InlineData("screenflow://network/join/")]
    [InlineData("screenflow://network/join/curto")]
    [InlineData("screenflow://outra/coisa/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA?x=1")]
    [InlineData("screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA#frag")]
    [InlineData("screenflow://user@network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\" --servidor x")]   // aspas dentro do endereço
    [InlineData("screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA --servidor x")]       // um argumento só, com espaço
    [InlineData(" screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("texto screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Anything_that_is_not_exactly_the_link_is_rejected(string argument)
        => Assert.Equal(DeepLinkKind.Rejected, DeepLink.Parse([argument]).Kind);

    // ---- o canal entre a segunda e a primeira cópia ----

    private static string NewPipe() => "sf-test-" + Guid.NewGuid().ToString("N");

    private static async Task<string?> Receive(DeepLinkChannel channel, Func<bool> send)
    {
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.InviteReceived += token => received.TrySetResult(token);
        channel.Start();
        Assert.True(await Wait.Until(send, 5000));
        var winner = await Task.WhenAny(received.Task, Task.Delay(3000));
        return winner == received.Task ? received.Task.Result : null;
    }

    [Fact]
    public async Task A_second_copy_delivers_the_token_to_the_first()
    {
        var name = NewPipe();
        using var channel = new DeepLinkChannel(name);
        Assert.Equal(Token, await Receive(channel, () => DeepLinkChannel.TrySend(name, Token, TimeSpan.FromMilliseconds(300))));
    }

    [Fact]
    public void Sending_with_nobody_listening_fails_fast_instead_of_hanging()
    {
        var started = Environment.TickCount64;
        Assert.False(DeepLinkChannel.TrySend(NewPipe(), Token, TimeSpan.FromMilliseconds(200)));
        Assert.True(Environment.TickCount64 - started < 3000);
    }

    [Fact]
    public void A_token_that_is_not_a_token_is_never_sent()
    {
        var name = NewPipe();
        using var channel = new DeepLinkChannel(name);
        channel.Start();
        Assert.False(DeepLinkChannel.TrySend(name, "curto", TimeSpan.FromMilliseconds(200)));
        Assert.False(DeepLinkChannel.TrySend(name, Token + "\n--servidor", TimeSpan.FromMilliseconds(200)));
        Assert.False(DeepLinkChannel.TrySend(name, "../../" + Token, TimeSpan.FromMilliseconds(200)));
    }

    [Theory]
    [InlineData("SFLINK1 curto\n")]
    [InlineData("OUTRO AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")]
    [InlineData("SFLINK1 AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]                    // sem fim de linha
    [InlineData("SFLINK1 AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA --servidor x\n")]
    [InlineData("SFLINK1 screenflow://network/join/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")]
    public async Task Garbage_written_straight_to_the_pipe_is_ignored_and_the_channel_survives(string garbage)
    {
        var name = NewPipe();
        using var channel = new DeepLinkChannel(name);
        var received = new List<string>();
        channel.InviteReceived += t => { lock (received) received.Add(t); };
        channel.Start();

        Assert.True(await Wait.Until(() =>
        {
            try
            {
                using var raw = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                raw.Connect(200);
                var bytes = Encoding.UTF8.GetBytes(garbage);
                raw.Write(bytes, 0, bytes.Length);
                raw.Flush();
                return true;
            }
            catch (Exception e) when (e is TimeoutException or IOException) { return false; }
        }, 5000));
        await Task.Delay(300);
        lock (received) Assert.Empty(received);

        // E um envio correto depois do lixo ainda funciona.
        Assert.True(await Wait.Until(() => DeepLinkChannel.TrySend(name, Token, TimeSpan.FromMilliseconds(300)), 5000));
        Assert.True(await Wait.Until(() => { lock (received) return received.Count == 1; }, 3000));
    }

    [Fact]
    public async Task A_message_bigger_than_the_limit_is_dropped_and_the_channel_survives()
    {
        var name = NewPipe();
        using var channel = new DeepLinkChannel(name);
        var received = new List<string>();
        channel.InviteReceived += t => { lock (received) received.Add(t); };
        channel.Start();

        // Conectar pode precisar de nova tentativa (o servidor ainda está subindo). Depois de conectado, o servidor largar a
        // mensagem grande fecha o pipe com dados não lidos: no Windows o Write do cliente lança IOException, no Linux o
        // buffer do socket absorve. Os dois são o comportamento certo, então a falha na escrita não é erro do teste.
        Assert.True(await Wait.Until(() =>
        {
            NamedPipeClientStream? raw = null;
            try
            {
                raw = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                raw.Connect(200);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                raw?.Dispose();
                return false;
            }
            using (raw)
            {
                try
                {
                    var bytes = Encoding.ASCII.GetBytes("SFLINK1 " + new string('A', 5000) + "\n");
                    raw.Write(bytes, 0, bytes.Length);
                    raw.Flush();
                }
                catch (IOException) { /* o servidor largou a mensagem e fechou o pipe */ }
            }
            return true;
        }, 5000));
        await Task.Delay(300);
        lock (received) Assert.Empty(received);

        Assert.True(await Wait.Until(() => DeepLinkChannel.TrySend(name, Token, TimeSpan.FromMilliseconds(300)), 5000));
        Assert.True(await Wait.Until(() => { lock (received) return received.Count == 1; }, 3000));
    }

    [Fact]
    public void Pipe_names_differ_per_session_and_user_and_are_safe_characters()
    {
        var a = DeepLinkChannel.PipeNameFor(1, "Ana");
        Assert.NotEqual(a, DeepLinkChannel.PipeNameFor(2, "Ana"));
        Assert.NotEqual(a, DeepLinkChannel.PipeNameFor(1, "Beto"));
        Assert.Equal(a, DeepLinkChannel.PipeNameFor(1, "ANA"));
        Assert.Matches("^[A-Za-z0-9._]+$", DeepLinkChannel.PipeNameFor(7, "Usuário com espaço\\e barra"));
    }

    [Fact]
    public void Disposing_stops_the_listener()
    {
        var name = NewPipe();
        var channel = new DeepLinkChannel(name);
        channel.Start();
        channel.Dispose();
        Assert.False(DeepLinkChannel.TrySend(name, Token, TimeSpan.FromMilliseconds(300)));
    }
}
