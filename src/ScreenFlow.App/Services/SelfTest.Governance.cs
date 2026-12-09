using System.Net;
using ScreenFlow.Core;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

public static partial class SelfTest
{
    private const int GovernanceHubA = 47925, GovernanceHubB = 47926;
    private const int MembersMediaPort = 47927, MembersControlPort = 47928, MembersDiscoveryPort = 47929;

    /// <summary>
    /// (1.6.0) Cargos e transmissão só para membros, de verdade, entre duas salas do mesmo servidor no 127.0.0.1: A vira o
    /// dono, cria um cargo e dá para B (B recebe e confere as assinaturas); A transmite só para o servidor e B assiste
    /// (começando por um IP onde ninguém atende, para conferir a corrida entre os endereços); alguém sem a chave do
    /// servidor é recusado; A expulsa B e B some da lista de A, para de chegar o chat dele e a transmissão recusa ele.
    /// </summary>
    private static async Task<bool> GovernanceTestAsync(Action<string> line)
    {
        line("Cargos e transmissão só para membros: dois PCs de mentira no mesmo servidor, no 127.0.0.1.");
        var selfA = Guid.NewGuid();
        var selfB = Guid.NewGuid();
        var secret = SpaceKeys.FromNetwork("rede-cargos-autoteste", "senha do autoteste");
        var tag = RoomKeys.Tag(secret);
        using var signerA = SpaceSigner.Create();
        using var signerB = SpaceSigner.Create();
        var governanceA = new SpaceGovernance(tag);
        var governanceB = new SpaceGovernance(tag);
        using var hubA = new RoomHub(GovernanceHubA);
        using var hubB = new RoomHub(GovernanceHubB);
        NetworkRoom Room(Guid self, string name, RoomHub hub, SpaceGovernance governance, SpaceSigner signer)
        {
            var room = new NetworkRoom(self, hub.Port, new RoomLocalState(name), hub)
            {
                BroadcastTargets = () => [],
                OutputEnabled = false,
                SpaceChannels = new SpaceChannelTable(),
                Governance = governance,
                SigningKey = signer.PublicKeyText,
            };
            room.UseSpaceKey(secret);
            return room;
        }
        var roomA = Room(selfA, "Autoteste A", hubA, governanceA, signerA);
        var roomB = Room(selfB, "Autoteste B", hubB, governanceB, signerB);
        HostSession? host = null;
        try
        {
            hubA.Start();
            hubB.Start();
            roomA.Start();
            roomB.Start();
            if (!roomA.IsRunning || !roomB.IsRunning)
            {
                line($"FALHOU: a sala do servidor não abriu ({roomA.Error ?? roomB.Error}).");
                return false;
            }
            roomA.AddManualPeer(IPAddress.Loopback, GovernanceHubB);
            roomB.AddManualPeer(IPAddress.Loopback, GovernanceHubA);
            var metOk = await WaitAsync(() => roomA.Peers.Any(p => p.Id == selfB) && roomB.Peers.Any(p => p.Id == selfA)
                && roomA.SigningKeyOf(selfB) == signerB.PublicKeyText, 10);
            if (!metOk) line("FALHOU: A e B não se acharam no servidor (ou a chave de assinatura de B não chegou em A).");

            // A vira o dono e B recebe a certidão.
            var now = DateTimeOffset.UtcNow;
            var charter = governanceA.Claim(signerA, selfA, now, out var problem);
            roomA.PublishCharters();
            var ownerOk = charter is not null && await WaitAsync(() => governanceB.State.IsOwner(selfA), 6);
            if (!ownerOk) line($"FALHOU: B não ficou sabendo que A é o dono ({problem ?? "a certidão não chegou"}).");

            // Um cargo "Moderador" (expulsar e apagar mensagens) dado para B.
            var role = governanceA.SaveRole(signerA, selfA, null, new RoleDefinition("Moderador", 0x8B6CFF, SpacePermission.Kick | SpacePermission.ManageMessages, 10), now, out problem);
            var grant = role is null ? null : governanceA.SetMemberRoles(signerA, selfA, selfB, signerB.PublicKey, [role.Key], now, out problem);
            if (role is not null && grant is not null) roomA.PublishGovernance([role, grant]);
            var roleOk = grant is not null && await WaitAsync(() => governanceB.State.Can(selfB, SpacePermission.Kick) && governanceB.State.RolesOf(selfB).Any(r => r.Name == "Moderador"), 6);
            if (!roleOk) line($"FALHOU: o cargo dado por A não chegou em B ({problem ?? "não chegou"}).");
            // B não consegue se dar mais poder do que tem (o registro dele é recusado na hora).
            var escalation = governanceB.SaveRole(signerB, selfB, null, new RoleDefinition("Dono 2", 0, SpacePermission.Administrator, 20), now, out _);
            var escalationOk = escalation is null;
            if (!escalationOk) line("FALHOU: B conseguiu criar um cargo acima do dele.");

            // A transmite só para o servidor; B assiste começando por um IP onde ninguém atende.
            var access = StreamAccess.ServerAccess(secret, selfA);
            host = new HostSession(new HostOptions(
                "Autoteste só membros", IPAddress.Loopback, IPAddress.Loopback, MembersMediaPort, MembersControlPort, MembersDiscoveryPort,
                null, false, 4,
                new CaptureTarget(CaptureKind.Monitor, string.Empty, "Festa de música", 0, 0, 0), null, Resolution.P720, 30, 0,
                null, null, [],
                true, 160, false, 10, 0,
                StreamMode.AudioOnly, 160, profile => new ToneAudioSource(profile),
                ServerAccess: access,
                MemberGate: (member, key) =>
                {
                    var state = governanceA.State;
                    if (state.IsExcluded(member, DateTimeOffset.UtcNow)) return "Você foi expulso deste servidor por um tempo.";
                    return state.KeyOf(member) is { } known && !known.AsSpan().SequenceEqual(key) ? "A chave deste PC não é a que o servidor conhece para você." : null;
                })) { Identity = HostIdentity };
            await Task.Run(host.Start);
            var watchOk = await WatchAsync("127.0.0.3", ["127.0.0.1"], access, signerB, selfB, expectConnected: true, line);
            if (!watchOk) line("FALHOU: B (do servidor) não conseguiu assistir à transmissão só para membros.");
            var strangerOk = await WatchAsync("127.0.0.1", null, StreamAccess.ServerAccess(SpaceKeys.FromNetwork("outra-rede", "senha"), selfA), signerB, Guid.NewGuid(), expectConnected: false, line);
            if (!strangerOk) line("FALHOU: alguém com a chave de outro servidor entrou na transmissão só para membros.");

            // A (o dono) expulsa B por 1 hora: B some da lista de A, o chat dele para de chegar e a transmissão recusa ele.
            var kick = governanceA.Sanction(signerA, selfA, selfB, TimeSpan.FromHours(1), "autoteste", DateTimeOffset.UtcNow, out problem);
            if (kick is not null) roomA.PublishGovernance([kick]);
            roomA.ApplyExclusions();
            var gotChat = 0;
            roomA.MessageReceived += message =>
            {
                if (message.AuthorId == selfB) Interlocked.Increment(ref gotChat);
            };
            var kickedOk = kick is not null && await WaitAsync(() => governanceB.State.IsExcluded(selfB, DateTimeOffset.UtcNow), 6) && roomA.Peers.All(p => p.Id != selfB);
            roomB.SendChat("Depois de expulso");
            await Task.Delay(2500);
            var silentOk = Volatile.Read(ref gotChat) == 0 && roomA.Peers.All(p => p.Id != selfB);
            if (!kickedOk || !silentOk) line($"FALHOU: a expulsão não valeu (B sabe: {governanceB.State.IsExcluded(selfB, DateTimeOffset.UtcNow)}, A ainda vê B: {roomA.Peers.Any(p => p.Id == selfB)}, mensagens de B em A: {gotChat}; {problem}).");
            var refusedOk = await WatchAsync("127.0.0.1", null, access, signerB, selfB, expectConnected: false, line);
            if (!refusedOk) line("FALHOU: B expulso ainda entrou na transmissão só para membros.");

            var ok = metOk && ownerOk && roleOk && escalationOk && watchOk && strangerOk && kickedOk && silentOk && refusedOk;
            line(ok
                ? "PASSOU: A virou o dono, o cargo Moderador chegou assinado em B, B não subiu de cargo sozinho, B assistiu à transmissão só para membros (pelo segundo IP), a chave de outro servidor foi recusada e, expulso, B sumiu da lista de A e foi recusado na transmissão."
                : "FALHOU: os cargos ou a transmissão só para membros não funcionaram como deveriam.");
            return ok;
        }
        catch (Exception exception)
        {
            Core.Diagnostics.Log.Error("Autoteste dos cargos falhou", exception);
            line($"FALHOU com erro nos cargos: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            if (host is not null) await host.DisposeAsync();
            await roomA.DisposeAsync();
            await roomB.DisposeAsync();
            line("Servidor dos cargos fechado.");
        }
    }

    /// <summary>Um viewer de teste na transmissão só para membros: true se o resultado (conectou ou foi recusado) foi o esperado.</summary>
    private static async Task<bool> WatchAsync(string hostIp, IReadOnlyList<string>? alternates, string access, SpaceSigner signer, Guid member, bool expectConnected, Action<string> line)
    {
        var viewer = new ViewerSession(new ViewerOptions(hostIp, MembersControlPort, "Autoteste membro", null, 0.8f, [], 1280, 720, 60,
            AudioOutput: false, AlternateHosts: alternates, ServerAccess: access,
            MemberProof: transcript => StreamAccess.CreateMemberProof(signer, member, transcript)));
        var outcome = new TaskCompletionSource<(bool Connected, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.StateChanged += (state, message) =>
        {
            if (state == ConnectionState.Connected) outcome.TrySetResult((true, message));
            if (state is ConnectionState.Error or ConnectionState.Closed) outcome.TrySetResult((false, message));
        };
        try
        {
            viewer.Start();
            var finished = await Task.WhenAny(outcome.Task, Task.Delay(TimeSpan.FromSeconds(15))) == outcome.Task;
            var (connected, message) = finished ? outcome.Task.Result : (false, "sem resposta em 15 segundos");
            line($"viewer só para membros ({hostIp}{(alternates is null ? string.Empty : $" e {string.Join(", ", alternates)}")}): {(connected ? "conectou" : "não entrou")} · {message}");
            return finished && connected == expectConnected;
        }
        finally
        {
            await viewer.DisposeAsync();
        }
    }
}
