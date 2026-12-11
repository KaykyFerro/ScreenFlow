using System.Net;
using ScreenFlow.Core.Room;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Services;

public static partial class SelfTest
{
    private const int ChatHubBase = 47930; // 47930 a 47934

    /// <summary>
    /// (1.6.0) O chat entre cinco PCs de mentira do mesmo servidor, no 127.0.0.1: resposta (o campo chega), "está
    /// digitando" e "está gravando", excluir (a própria; a de outra pessoa só com a permissão), e a enquete de expulsão
    /// (3 votos assinados passam; o alvo some em todos os PCs; o dono não sai por enquete).
    /// </summary>
    private static async Task<bool> ChatTestAsync(Action<string> line)
    {
        line("Chat do servidor: cinco PCs de mentira (dono, A, B, C e o alvo da enquete) no 127.0.0.1.");
        var secret = SpaceKeys.FromNetwork("rede-chat-autoteste", "senha do autoteste");
        var tag = RoomKeys.Tag(secret);
        var names = new[] { "Dono", "A", "B", "C", "Alvo" };
        var ids = names.Select(_ => Guid.NewGuid()).ToArray();
        var signers = names.Select(_ => SpaceSigner.Create()).ToArray();
        var governances = names.Select(_ => new SpaceGovernance(tag) { PollProofValidator = KickPolls.CreateValidator(tag.ToArray()) }).ToArray();
        var hubs = names.Select((_, i) => new RoomHub(ChatHubBase + i)).ToArray();
        var rooms = new NetworkRoom[names.Length];
        try
        {
            for (var i = 0; i < names.Length; i++)
            {
                rooms[i] = new NetworkRoom(ids[i], hubs[i].Port, new RoomLocalState("Autoteste " + names[i]), hubs[i])
                {
                    BroadcastTargets = () => [],
                    OutputEnabled = false,
                    SpaceChannels = new SpaceChannelTable(),
                    Governance = governances[i],
                    SigningKey = signers[i].PublicKeyText,
                    ControlSigner = signers[i],
                    PollSigner = signers[i],
                    KnownMemberKey = member =>
                    {
                        var index = Array.IndexOf(ids, member);
                        return index >= 0 ? signers[index].PublicKey : null;
                    },
                };
                rooms[i].UseSpaceKey(secret);
            }
            foreach (var hub in hubs) hub.Start();
            foreach (var room in rooms) room.Start();
            if (rooms.Any(r => !r.IsRunning))
            {
                line($"FALHOU: uma sala do chat não abriu ({rooms.Select(r => r.Error).FirstOrDefault(e => e is not null)}).");
                return false;
            }
            for (var i = 0; i < rooms.Length; i++)
                for (var j = 0; j < rooms.Length; j++)
                    if (i != j) rooms[i].AddManualPeer(IPAddress.Loopback, ChatHubBase + j);
            var met = await WaitAsync(() => rooms.All(r => r.Peers.Count == rooms.Length - 1), 12);
            if (!met)
            {
                line("FALHOU: os cinco PCs não se acharam em 12 segundos.");
                return false;
            }

            // O dono assina a certidão e todo mundo a recebe.
            var owner = governances[0].Claim(signers[0], ids[0], DateTimeOffset.UtcNow, out var problem);
            rooms[0].PublishCharters();
            var ownerOk = owner is not null && await WaitAsync(() => governances.All(g => g.State.IsOwner(ids[0])), 8);
            if (!ownerOk)
            {
                line($"FALHOU: a certidão do dono não chegou em todos ({problem}).");
                return false;
            }

            // Chaves de identidade registradas pelo dono: os PCs não aceitam IDs inventados como membros ou eleitores.
            var membersRegistered = true;
            for (var i = 1; i < rooms.Length; i++)
            {
                var grant = governances[0].SetMemberRoles(signers[0], ids[0], ids[i], signers[i].PublicKey, [],
                    DateTimeOffset.UtcNow.AddMilliseconds(i), out var memberProblem);
                if (grant is null)
                {
                    membersRegistered = false;
                    line($"FALHOU: o dono não conseguiu cadastrar a chave de {names[i]} ({memberProblem}).");
                    continue;
                }
                rooms[0].PublishGovernance([grant]);
            }
            var memberKeysOk = membersRegistered && await WaitAsync(() =>
                governances.Skip(1).All(g => ids.Skip(1).All(id => g.State.KeyOf(id) is not null)), 6);
            if (!memberKeysOk)
            {
                line("FALHOU: as chaves assinadas dos membros não chegaram em todos os PCs.");
                return false;
            }

            // Resposta: o campo chega com a mensagem.
            var original = rooms[1].SendChat("Quem vem jogar hoje?");
            await WaitAsync(() => rooms[2].ChatMessages.Any(m => m.MessageId == original?.MessageId), 6);
            var reply = rooms[2].SendChat("Eu vou!", reply: original is null ? null : ChatReplies.For(original));
            var replyOk = reply is not null && await WaitAsync(() => rooms[1].ChatMessages.Any(m => m.MessageId == reply.MessageId && m.Reply?.MessageId == original!.MessageId && m.Reply.AuthorId == ids[1]), 6);
            if (!replyOk) line("FALHOU: a mensagem de resposta não chegou com a citação.");

            // Digitando e gravando áudio.
            rooms[3].SetActivity(ChatActivity.Typing, null);
            var typingOk = await WaitAsync(() => rooms[1].Typing.Active(null, DateTimeOffset.UtcNow).Any(a => a.Id == ids[3] && a.Activity == ChatActivity.Typing), 6);
            rooms[3].SetActivity(ChatActivity.Recording, null);
            var recordingOk = await WaitAsync(() => rooms[1].Typing.Active(null, DateTimeOffset.UtcNow).Any(a => a.Id == ids[3] && a.Activity == ChatActivity.Recording), 6);
            rooms[3].SetActivity(ChatActivity.None, null);
            var stoppedOk = await WaitAsync(() => rooms[1].Typing.Active(null, DateTimeOffset.UtcNow).All(a => a.Id != ids[3]), 6);
            if (!typingOk || !recordingOk || !stoppedOk) line($"FALHOU: o aviso de digitando/gravando não andou (digitando {typingOk}, gravando {recordingOk}, parou {stoppedOk}).");

            // (1.7.0) Reação assinada: a de B chega em todos; tirar também chega.
            var reacted = rooms[2].ToggleReaction(ids[1], original!.MessageId, 0) is null
                && await WaitAsync(() => rooms.Where((_, i) => i != 4).All(r => r.Reactions.Has(ids[1], original.MessageId, 0, ids[2])), 6);
            var unreacted = reacted && rooms[2].ToggleReaction(ids[1], original.MessageId, 0) is null
                && await WaitAsync(() => rooms.Where((_, i) => i != 4).All(r => !r.Reactions.Has(ids[1], original.MessageId, 0, ids[2])), 6);
            var reactionOk = reacted && unreacted;
            if (!reactionOk) line($"FALHOU: a reação assinada não andou (colocou em todos {reacted}, tirou de todos {unreacted}).");

            // Excluir: B não pode apagar a mensagem de A (sem permissão); A pode apagar a própria.
            var forbidden = rooms[2].DeleteMessage(ids[1], original!.MessageId) is not null && rooms[1].ChatMessages.Any(m => m.MessageId == original.MessageId);
            var deletedEvent = 0;
            rooms[2].MessageDeleted += (_, _) => Interlocked.Increment(ref deletedEvent);
            var own = rooms[1].DeleteMessage(ids[1], original.MessageId);
            var deletedOk = own is null && await WaitAsync(() => rooms.All(r => !r.ChatMessages.Any(m => m.MessageId == original.MessageId)) && Volatile.Read(ref deletedEvent) > 0, 6);
            if (!forbidden || !deletedOk) line($"FALHOU: excluir mensagem (sem permissão bloqueado: {forbidden}; a própria sumiu de todos: {deletedOk}).");

            // Enquete: A abre contra o alvo; A, B e C votam; o alvo sai em todos os PCs. O dono não sai por enquete.
            var ownerPoll = rooms[1].StartKickPoll(ids[0]);
            var ownerSafe = ownerPoll is not null;
            var started = rooms[1].StartKickPoll(ids[4]);
            var pollOpened = started is null && await WaitAsync(() => rooms.All(r => r.Polls.Open(DateTimeOffset.UtcNow).Any(p => p.Target == ids[4])), 6);
            if (!pollOpened) line($"FALHOU: a enquete não abriu em todos os PCs ({started}).");
            var poll = rooms[2].Polls.Open(DateTimeOffset.UtcNow).FirstOrDefault(p => p.Target == ids[4]);
            var votes = poll is not null && rooms[2].VotePoll(poll.Id, true) is null && rooms[3].VotePoll(poll.Id, true) is null;
            var kicked = votes && await WaitAsync(() => governances.All(g => g.State.IsExcluded(ids[4], DateTimeOffset.UtcNow)), 8);
            var protectedOwner = governances.All(g => !g.State.IsExcluded(ids[0], DateTimeOffset.UtcNow));
            if (!kicked) line($"FALHOU: com 3 votos o alvo não saiu (votos {poll?.Yes ?? 0} de {poll?.Required ?? 0}).");

            // (1.8.3) Enquete de administração: B abre "proibir C de escrever"; o dono e D votam; passa com os pontos (dono = 2) e vale em todos.
            var muteSpec = new AdminActionSpec(AdminAction.MuteChat, ids[3], 300);
            var muteStart = rooms[1].StartAdminPoll(muteSpec);
            var muteOpened = muteStart is null && await WaitAsync(() => rooms.Take(4).All(r => r.AdminBook.Open(DateTimeOffset.UtcNow).Any(p => p.Spec == muteSpec)), 6);
            var mutePoll = rooms[0].AdminBook.Open(DateTimeOffset.UtcNow).FirstOrDefault(p => p.Spec == muteSpec);
            var muteVotes = mutePoll is not null && rooms[0].VoteAdminPoll(mutePoll.Id, true) is null;
            var muted = muteVotes && await WaitAsync(() => governances.Take(4).All(g => g.State.IsChatMuted(ids[3], DateTimeOffset.UtcNow)), 8);
            var silenced = muted && rooms[3].SendChat("ainda posso escrever?") is null && rooms[0].IsChatMuted(ids[3]);
            var ownerNotMuted = governances.All(g => !g.State.IsChatMuted(ids[0], DateTimeOffset.UtcNow));
            if (!muted || !silenced) line($"FALHOU: a enquete de administração não valeu (abriu em todos {muteOpened}; {muteStart}; silenciado em todos {muted}; sem escrever {silenced}).");

            // (1.8.3) Renomear o servidor por enquete: o dono abre, B e C votam; o nome novo chega a todos os PCs.
            var renameSpec = AdminPolls.Make(AdminAction.RenameServer, Guid.Empty, 0, "Casa do teste");
            var renameStart = rooms[0].StartAdminPoll(renameSpec, "Casa do teste");
            var renameOpened = renameStart is null && await WaitAsync(() => rooms.Take(4).All(r => r.AdminBook.Open(DateTimeOffset.UtcNow).Any(p => p.Spec == renameSpec)), 6);
            var renamePoll = rooms[1].AdminBook.Open(DateTimeOffset.UtcNow).FirstOrDefault(p => p.Spec == renameSpec);
            var renameVotes = renamePoll is not null && rooms[1].VoteAdminPoll(renamePoll.Id, true) is null && rooms[2].VoteAdminPoll(renamePoll.Id, true) is null;
            var renamed = renameVotes && await WaitAsync(() => governances.Take(4).All(g => g.State.Profile?.Name == "Casa do teste"), 8);
            if (!renamed) line($"FALHOU: o nome novo por enquete não chegou em todos (abriu {renameOpened}; {renameStart}; votos {renameVotes}).");

            // (1.8.3) Troca de dono por enquete: C abre "passar o servidor para C"; D e o dono votam; a certidão com prova chega a todos.
            var moveSpec = new AdminActionSpec(AdminAction.TransferOwner, ids[2], 0);
            var moveStart = rooms[2].StartAdminPoll(moveSpec);
            var moveOpened = moveStart is null && await WaitAsync(() => rooms.Take(4).All(r => r.AdminBook.Open(DateTimeOffset.UtcNow).Any(p => p.Spec == moveSpec)), 6);
            var movePoll = rooms[0].AdminBook.Open(DateTimeOffset.UtcNow).FirstOrDefault(p => p.Spec == moveSpec);
            var moveVotes = movePoll is not null && rooms[0].VoteAdminPoll(movePoll.Id, true) is null && rooms[3].VoteAdminPoll(movePoll.Id, true) is null;
            var moved = moveVotes && await WaitAsync(() => governances.Take(4).All(g => g.State.IsOwner(ids[2])), 10);
            if (!moved) line($"FALHOU: a troca de dono por enquete não chegou em todos (abriu {moveOpened}; {moveStart}; votos {moveVotes}).");

            var ok = ownerOk && replyOk && typingOk && recordingOk && stoppedOk && reactionOk && forbidden && deletedOk && ownerSafe && pollOpened && kicked && protectedOwner
                && muted && silenced && ownerNotMuted && renamed && moved;
            line(ok
                ? "PASSOU: a resposta chegou com a citação, digitando e gravando apareceram e sumiram, a reação assinada chegou e saiu, só quem pode excluiu, a enquete com 3 votos assinados tirou o alvo de todos os PCs, o dono ficou protegido, a enquete de administração proibiu alguém de escrever (dono vale 2 pontos), outra mudou o nome do servidor para todos e outra passou o servidor para outra pessoa com a prova dos votos."
                : "FALHOU: o chat do servidor não funcionou como deveria.");
            return ok;
        }
        catch (Exception exception)
        {
            Core.Diagnostics.Log.Error("Autoteste do chat falhou", exception);
            line($"FALHOU com erro no chat: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            foreach (var room in rooms) if (room is not null) await room.DisposeAsync();
            foreach (var hub in hubs) hub.Dispose();
            foreach (var signer in signers) signer.Dispose();
        }
    }
}
