using System.IO.Pipes;
using ScreenFlow.Core.PrivateNetwork;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>O canal de comando entre o app e o serviço: o que o servidor aceita, recusa e valida (sem o Windows).</summary>
public sealed class ControlChannelTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-ctl-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IAsyncDisposable> _toClose = [];
    private readonly string _pipe = "sf-test-" + Guid.NewGuid().ToString("N")[..12];

    public ControlChannelTests() => Directory.CreateDirectory(_dir);

    public async ValueTask DisposeAsync()
    {
        foreach (var item in Enumerable.Reverse(_toClose)) await item.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private (NetworkController Controller, FakePlatform Platform) Controller(string name, byte key)
    {
        var platform = new FakePlatform();
        var controller = new NetworkController(platform, new NetworkStore(Path.Combine(_dir, name), new FakeProtector(keyByte: key)) { AllowLoopback = true });
        _toClose.Add(controller);
        return (controller, platform);
    }

    private ControlServer Serve(NetworkController controller, Func<NamedPipeServerStream, bool>? authorize = null)
    {
        var server = new ControlServer(_pipe, new ControlDispatcher(controller),
            name => new NamedPipeServerStream(name, PipeDirection.InOut, ControlServer.MaxClients, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly),
            authorize ?? (_ => true));
        server.Start();
        _toClose.Add(server);
        return server;
    }

    private ControlClient Client(Func<NamedPipeClientStream, bool>? verify = null)
    {
        var client = new ControlClient(_pipe, verify);
        _toClose.Add(client);
        return client;
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Ping_and_snapshot_round_trip()
    {
        Serve(Controller("a", 1).Controller);
        var client = Client();
        var ping = await client.CallAsync(new ControlRequest { Op = ControlOp.Ping }, Timeout, CancellationToken.None);
        Assert.True(ping.Ok);
        Assert.Equal(ControlCodec.Version, ping.ServiceProtocol);
        var snapshot = await client.CallAsync(new ControlRequest { Op = ControlOp.Snapshot }, Timeout, CancellationToken.None);
        Assert.Equal(NetworkRole.None, snapshot.Snapshot!.Role);
    }

    [Fact]
    public async Task Without_a_service_the_client_answers_unavailable_instead_of_throwing()
    {
        var client = Client();
        var answer = await client.CallAsync(new ControlRequest { Op = ControlOp.Ping }, TimeSpan.FromSeconds(3), CancellationToken.None);
        Assert.False(answer.Ok);
        Assert.Equal(ControlClient.NotRunningMessage, answer.Message);
        Assert.Equal(0, answer.ServiceProtocol);
    }

    [Fact]
    public async Task A_caller_who_is_not_authorized_is_dropped_before_any_request_runs()
    {
        var (controller, platform) = Controller("a", 1);
        var server = Serve(controller, _ => false);
        var client = Client();
        var answer = await client.CallAsync(new ControlRequest { Op = ControlOp.HostStart, Text = "Intruso" }, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(answer.Ok);
        Assert.Contains("não está autorizada", answer.Message);   // a tela diz o motivo, em vez de "caiu"
        Assert.Empty(platform.Devices);                // nada foi executado
        Assert.Equal(NetworkRole.None, controller.Role);
        Assert.True(await Wait.Until(() => server.Rejected >= 1));
    }

    [Fact]
    public async Task A_service_that_fails_verification_never_receives_the_request()
    {
        var (controller, platform) = Controller("a", 1);
        Serve(controller);
        var client = Client(verify: _ => false);
        var answer = await client.CallAsync(new ControlRequest { Op = ControlOp.HostStart }, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(answer.Ok);
        Assert.Equal(ControlClient.NotTheServiceMessage, answer.Message);
        Assert.Empty(platform.Devices);
    }

    [Fact]
    public async Task Garbage_oversized_and_truncated_frames_drop_only_that_connection()
    {
        Serve(Controller("a", 1).Controller);
        foreach (var bad in new byte[][]
        {
            [0, 0, 0xFF, 0xFF, 1, 2, 3],                                   // tamanho de 64 KiB+ declarado
            [0x7F, 0xFF, 0xFF, 0xFF],                                       // tamanho absurdo
            [0, 0, 0, 5, (byte)'n', (byte)'a', (byte)'o', (byte)'!', (byte)'!'], // não é JSON
            [0, 0, 0, 0],                                                   // tamanho zero
            [0, 0],                                                         // cabeçalho cortado
        })
        {
            using var raw = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await raw.ConnectAsync(3000);
            try { await raw.WriteAsync(bad); await raw.FlushAsync(); } catch (IOException) { }
            raw.Close();
        }
        // O servidor continua de pé e atende normalmente.
        var answer = await Client().CallAsync(new ControlRequest { Op = ControlOp.Ping }, Timeout, CancellationToken.None);
        Assert.True(answer.Ok);
    }

    [Fact]
    public async Task The_service_validates_what_the_app_sends()
    {
        var (controller, platform) = Controller("a", 1);
        Serve(controller);
        var client = Client();

        async Task<ControlResponse> Call(ControlRequest r) => await client.CallAsync(r, Timeout, CancellationToken.None);
        Assert.False((await Call(new ControlRequest { Op = (ControlOp)999 })).Ok);
        Assert.False((await Call(new ControlRequest { Op = ControlOp.HostStart, Prefix = "isto não é uma faixa" })).Ok);
        Assert.False((await Call(new ControlRequest { Op = ControlOp.HostStart, Prefix = "192.168.50.0/24" })).Ok);       // fora de 10/8
        Assert.False((await Call(new ControlRequest { Op = ControlOp.HostStart, Prefix = "10.0.0.0/31" })).Ok);           // máscara pequena demais
        Assert.False((await Call(new ControlRequest { Op = ControlOp.HostStart, Number = 80 })).Ok);                       // porta de sistema
        Assert.False((await Call(new ControlRequest { Op = ControlOp.HostStart, Text = new string('x', 5000) })).Ok);      // texto grande
        foreach (var wrong in new[] { "192.168.1.1", "10.1.2.3", "100.72.0.9", "127.0.0.1", "isto não é um IP", "2001:db8::1:2:3:4" })
            Assert.False((await Call(new ControlRequest { Op = ControlOp.HostStart, Extra = wrong })).Ok, wrong);          // só IPv4 público informado
        Assert.Empty(platform.Devices);                                                                                    // nenhuma recusa criou adaptador
        Assert.Equal(NetworkRole.None, controller.Role);

        Assert.True((await Call(new ControlRequest { Op = ControlOp.HostStart, Text = "Casa", Prefix = "10.77.5.0/24" })).Ok);
        Assert.Equal("10.77.5.0/24", platform.LastDevice!.Value.Prefix.ToString());
        Assert.False((await Call(new ControlRequest { Op = ControlOp.MemberPermissions, Text = "x", Number = 1 << 20 })).Ok); // bit desconhecido
        Assert.False((await Call(new ControlRequest { Op = ControlOp.InviteCreate, Minutes = 60 * 24 * 31, Number = 1 })).Ok);
        var ok = await Call(new ControlRequest { Op = ControlOp.InviteCreate, Minutes = 60, Number = 2 });
        Assert.True(ok.Ok);
        Assert.StartsWith(Invite.LinkPrefix, ok.Link);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(ok.Snapshot), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_host_and_a_guest_service_talk_to_each_other_through_two_pipes()
    {
        var host = Controller("host", 1).Controller;
        var guestSide = Controller("guest", 2).Controller;
        var hostPipe = _pipe + "-h";
        var guestPipe = _pipe + "-g";
        foreach (var (controller, pipe) in new[] { (host, hostPipe), (guestSide, guestPipe) })
        {
            var server = new ControlServer(pipe, new ControlDispatcher(controller),
                name => new NamedPipeServerStream(name, PipeDirection.InOut, ControlServer.MaxClients, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly), _ => true);
            server.Start();
            _toClose.Add(server);
        }
        var hostApp = new ControlClient(hostPipe);
        var guestApp = new ControlClient(guestPipe);
        _toClose.Add(hostApp);
        _toClose.Add(guestApp);

        Assert.True((await hostApp.CallAsync(new ControlRequest { Op = ControlOp.HostStart, Text = "Casa" }, Timeout, CancellationToken.None)).Ok);
        var invite = await hostApp.CallAsync(new ControlRequest { Op = ControlOp.InviteCreate, Minutes = 30, Number = 2 }, Timeout, CancellationToken.None);
        var join = await guestApp.CallAsync(new ControlRequest { Op = ControlOp.Join, Text = invite.Link }, TimeSpan.FromSeconds(25), CancellationToken.None);
        Assert.True(join.Ok, join.Message);
        Assert.Equal(JoinOutcomeKind.Connected, join.Outcome);

        var seen = false;
        for (var i = 0; i < 50 && !seen; i++)
        {
            var snap = (await hostApp.CallAsync(new ControlRequest { Op = ControlOp.Snapshot }, Timeout, CancellationToken.None)).Snapshot!;
            seen = snap.Members.Any(m => m.State == PeerState.Online && m.Path == PathKind.Ipv4Direct);
            if (!seen) await Task.Delay(100);
        }
        Assert.True(seen, "o anfitrião não viu o convidado online por um caminho medido");

        Assert.True((await guestApp.CallAsync(new ControlRequest { Op = ControlOp.Leave }, Timeout, CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task The_client_reconnects_after_the_service_restarts()
    {
        var (controller, _) = Controller("a", 1);
        var first = Serve(controller);
        var client = Client();
        Assert.True((await client.CallAsync(new ControlRequest { Op = ControlOp.Ping }, Timeout, CancellationToken.None)).Ok);
        await first.DisposeAsync();
        Serve(controller);
        Assert.True((await client.CallAsync(new ControlRequest { Op = ControlOp.Ping }, Timeout, CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task Clients_beyond_the_limit_are_refused_and_slots_come_back_when_clients_leave()
    {
        Serve(Controller("a", 1).Controller);
        var clients = Enumerable.Range(0, ControlServer.MaxClients + 2).Select(_ => Client()).ToList();
        var results = new List<ControlResponse>();
        foreach (var c in clients) results.Add(await c.CallAsync(new ControlRequest { Op = ControlOp.Ping }, TimeSpan.FromSeconds(5), CancellationToken.None));
        // As conexões ficam abertas: só MaxClients cabem; as demais recebem "indisponível" e o servidor não cai.
        Assert.Equal(ControlServer.MaxClients, results.Count(r => r.Ok));
        Assert.Equal(2, results.Count(r => !r.Ok));

        foreach (var c in clients) await c.DisposeAsync();           // as vagas voltam
        var later = Client();
        var ok = false;
        for (var i = 0; i < 40 && !ok; i++)
        {
            ok = (await later.CallAsync(new ControlRequest { Op = ControlOp.Ping }, TimeSpan.FromSeconds(3), CancellationToken.None)).Ok;
            if (!ok) await Task.Delay(100);
        }
        Assert.True(ok);
    }
}
