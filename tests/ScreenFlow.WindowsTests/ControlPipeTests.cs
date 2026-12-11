using System.IO.Pipes;
using System.Security.Principal;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Platform.PrivateNetwork;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>(Rede privada) O pipe de comando do serviço com a ACL e a conferência de conta do Windows de verdade.</summary>
public sealed class ControlPipeTests
{
    private static string CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }

    [Theory]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001", true)]
    [InlineData("S-1-12-1-1234567890-123456789-1234567890-123456789", true)]
    [InlineData("S-1-1-0", false)]                 // Todos
    [InlineData("S-1-5-11", false)]                // Usuários autenticados
    [InlineData("S-1-5-32-545", false)]            // Usuários
    [InlineData("S-1-5-18", false)]                // SYSTEM (já tem acesso por regra própria)
    [InlineData("", false)]
    [InlineData("não é um SID", false)]
    [InlineData("S-1-5-21-abc", false)]
    public void Only_personal_accounts_can_be_authorized(string sid, bool expected)
        => Assert.Equal(expected, ServiceSetup.IsPersonalSid(sid));

    [Fact]
    public void The_service_name_is_the_one_the_installer_removes_on_uninstall()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ScreenFlow.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var installer = File.ReadAllText(Path.Combine(directory!.FullName, "installer", "ScreenFlow.iss"));
        Assert.Contains($"Services\\{ControlPipe.ServiceName}'", installer);
        Assert.Contains($"sc delete {ControlPipe.ServiceName}", installer);
    }

    [Fact]
    public async Task The_acl_pipe_admits_the_listed_account_and_the_authorizer_reads_the_callers_sid()
    {
        var name = "sf-test-pipe-" + Guid.NewGuid().ToString("N")[..10];
        var sid = CurrentSid();
        var factory = new ControlPipe.Factory([sid]);
        using var server = factory.Create(name);
        var authorize = ControlPipe.Authorizer([sid]);
        var reject = ControlPipe.Authorizer(["S-1-5-21-1-2-3-1001"]);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        // Todas as esperas têm limite: se a ACL do pipe recusar o cliente, o teste falha com uma mensagem em vez de travar o CI.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connecting = client.ConnectAsync(5000, limit.Token);
        await server.WaitForConnectionAsync(limit.Token);
        await connecting;
        // O pipe do Windows não tem buffer de entrada: a escrita só termina quando o outro lado lê. Por isso a leitura do servidor
        // começa antes da escrita do cliente (escrever e só depois ler travava o teste, e antes dos limites, travava o CI).
        var reading = ControlCodec.ReadAsync<ControlRequest>(server, limit.Token);
        await ControlCodec.WriteAsync(client, new ControlRequest { Op = ControlOp.Ping }, limit.Token);
        Assert.NotNull(await reading); // a personificação só vale depois de ler

        Assert.True(authorize(server));
        Assert.False(reject(server));
    }

    [Fact]
    public async Task A_client_whose_account_is_not_in_the_acl_is_told_so_instead_of_a_generic_failure()
    {
        var name = "sf-test-pipe-" + Guid.NewGuid().ToString("N")[..10];
        using var server = new ControlPipe.Factory(["S-1-5-21-1-2-3-1001"]).Create(name); // só outra conta e o SYSTEM
        await using var client = new ControlClient(name);
        var answer = await client.CallAsync(new ControlRequest { Op = ControlOp.Ping }, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.False(answer.Ok);
        Assert.Equal(ControlClient.AccessDeniedMessage, answer.Message);
    }

    [Fact]
    public void A_second_server_cannot_take_the_pipe_name_that_the_service_already_owns()
    {
        var name = "sf-test-pipe-" + Guid.NewGuid().ToString("N")[..10];
        var factory = new ControlPipe.Factory([CurrentSid()]);
        using var first = factory.Create(name);                       // a primeira instância usa FirstPipeInstance
        var intruder = new ControlPipe.Factory([CurrentSid()]);
        Assert.ThrowsAny<Exception>(() => intruder.Create(name).Dispose()); // outro processo (outra fábrica) não divide o nome
    }

    [Fact]
    public void Without_a_service_installed_the_state_is_not_installed_and_nobody_is_trusted_as_the_server()
    {
        Assert.Equal(InstalledState.NotInstalled, ServiceSetup.Query());
        Assert.Null(ControlPipe.ServiceImagePath());
        var name = "sf-test-pipe-" + Guid.NewGuid().ToString("N")[..10];
        using var server = new ControlPipe.Factory([CurrentSid()]).Create(name);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        client.Connect(3000);
        Assert.False(ControlPipe.VerifyServer(client)); // um processo qualquer no lugar do serviço não é aceito
    }
}
