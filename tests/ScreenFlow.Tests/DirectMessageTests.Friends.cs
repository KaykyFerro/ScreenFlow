using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) Amigos: pedido, aceitação, recusa, desfazer, bloqueio, limites e o que não aparece na conversa.</summary>
public sealed partial class DirectMessageTests
{
    private static string? Ask(Person from, Person to) => from.Chat.RequestFriend(to.Id, to.Name, to.AnnouncedKey, Now);

    [Fact]
    public void FriendRequestIsAcceptedAndBothSidesBecomeFriends()
    {
        var (_, ana, bia) = Pair();
        Guid? arrived = null;
        bia.Chat.FriendRequestReceived += id => arrived = id;
        Assert.Null(Ask(ana, bia));
        Assert.Equal(FriendState.Outgoing, ana.Store.Find(bia.Id)!.Friend);
        Assert.Equal(FriendState.Incoming, bia.Store.Find(ana.Id)!.Friend);
        Assert.Equal(ana.Id, arrived);
        bia.Chat.AcceptFriend(ana.Id, Now);
        Assert.Equal(FriendState.Friends, bia.Store.Find(ana.Id)!.Friend);
        Assert.Equal(FriendState.Friends, ana.Store.Find(bia.Id)!.Friend);
    }

    [Fact]
    public void FriendPacketsNeverShowUpAsMessages()
    {
        var (_, ana, bia) = Pair();
        var seen = new List<DirectRecord>();
        ana.Chat.MessageChanged += (_, r) => seen.Add(r);
        bia.Chat.MessageChanged += (_, r) => seen.Add(r);
        Ask(ana, bia);
        bia.Chat.AcceptFriend(ana.Id, Now);
        Assert.Empty(seen);
        Assert.Equal(0, bia.Store.Find(ana.Id)!.Unread);
        Assert.Null(bia.Store.Find(ana.Id)!.LastPreview);
    }

    [Fact]
    public void RequestsCrossingEachOtherMakeFriends()
    {
        var (network, ana, bia) = Pair();
        network.Offline.Add(bia.Id);
        Assert.Null(Ask(ana, bia));
        network.Offline.Remove(bia.Id);
        network.Offline.Add(ana.Id);
        Assert.Null(Ask(bia, ana));
        network.Offline.Remove(ana.Id);
        ana.Chat.PeerAppeared(bia.Id, Now);
        bia.Chat.PeerAppeared(ana.Id, Now);
        ana.Chat.Tick(Now);
        bia.Chat.Tick(Now);
        Assert.Equal(FriendState.Friends, ana.Store.Find(bia.Id)!.Friend);
        Assert.Equal(FriendState.Friends, bia.Store.Find(ana.Id)!.Friend);
    }

    [Fact]
    public void DecliningOrUnfriendingEndsItOnBothSides()
    {
        var (_, ana, bia) = Pair();
        Ask(ana, bia);
        bia.Chat.EndFriend(ana.Id, Now);
        Assert.Equal(FriendState.None, ana.Store.Find(bia.Id)!.Friend);
        Assert.Equal(FriendState.None, bia.Store.Find(ana.Id)!.Friend);
        Ask(ana, bia);
        bia.Chat.AcceptFriend(ana.Id, Now);
        ana.Chat.EndFriend(bia.Id, Now);
        Assert.Equal(FriendState.None, bia.Store.Find(ana.Id)!.Friend);
    }

    [Fact]
    public void AcceptWithoutARequestDoesNothing()
    {
        var (_, ana, bia) = Pair();
        ana.Chat.Open(bia.Id, bia.Name, bia.AnnouncedKey);
        bia.Chat.Open(ana.Id, ana.Name, ana.AnnouncedKey);
        // bia "aceita" sem ter recebido pedido: nada muda na lista dela, e a ana não vira amiga por isso.
        bia.Chat.AcceptFriend(ana.Id, Now);
        Assert.Equal(FriendState.None, bia.Store.Find(ana.Id)!.Friend);
        Assert.Equal(FriendState.None, ana.Store.Find(bia.Id)!.Friend);
    }

    [Fact]
    public void StrangerCannotAcceptOrRemoveWithoutAContact()
    {
        var (network, ana, bia) = Pair();
        var caio = new Person(network, "Caio", Path.Combine(_folder, "caio"));
        network.People[caio.Id] = caio;
        // Caio nunca pediu nada: um "aceitar" ou "desfazer" dele não cria contato na ana.
        caio.Chat.Open(ana.Id, ana.Name, ana.AnnouncedKey);
        caio.Store.Find(ana.Id)!.Friend = FriendState.Incoming;
        caio.Chat.AcceptFriend(ana.Id, Now);
        Assert.Null(ana.Store.Find(caio.Id));
        caio.Store.Find(ana.Id)!.Friend = FriendState.Friends;
        caio.Chat.EndFriend(ana.Id, Now);
        Assert.Null(ana.Store.Find(caio.Id));
    }

    [Fact]
    public void BlockedPersonCannotAskAgain()
    {
        var (_, ana, bia) = Pair();
        Ask(ana, bia);
        bia.Chat.BlockFriend(ana.Id, Now);
        Assert.Equal(FriendState.None, ana.Store.Find(bia.Id)!.Friend);
        Assert.Null(Ask(ana, bia));
        Assert.Equal(FriendState.Blocked, bia.Store.Find(ana.Id)!.Friend);
        bia.Chat.UnblockFriend(ana.Id);
        Assert.Equal(FriendState.None, bia.Store.Find(ana.Id)!.Friend);
    }

    [Fact]
    public void TooManyPendingRequestsAreNotKept()
    {
        var network = new TestNetwork();
        var target = new Person(network, "Alvo", Path.Combine(_folder, "alvo"));
        network.People[target.Id] = target;
        var senders = new List<Person>();
        for (var i = 0; i < DirectChat.MaxIncoming + 5; i++)
        {
            var sender = new Person(network, "P" + i, Path.Combine(_folder, "p" + i));
            network.People[sender.Id] = sender;
            // Um de cada vez, com o tempo avançando para o limite de conversas novas não atrapalhar o teste.
            target.Store.Upsert(sender.Id, sender.Name);
            target.Store.Find(sender.Id)!.IdentityKey = sender.AnnouncedKey;
            sender.Chat.Open(target.Id, target.Name, target.AnnouncedKey);
            sender.Chat.RequestFriend(target.Id, target.Name, target.AnnouncedKey, Now);
            senders.Add(sender);
        }
        Assert.Equal(DirectChat.MaxIncoming, target.Store.Contacts.Count(c => c.Friend == FriendState.Incoming));
    }

    [Fact]
    public void ClearingAFriendConversationKeepsTheFriend()
    {
        var (_, ana, bia) = Pair();
        Ask(ana, bia);
        bia.Chat.AcceptFriend(ana.Id, Now);
        ana.Chat.Send(bia.Id, new DirectPayload("oi"), Now);
        Assert.Single(bia.Store.Load(ana.Id), r => r.Friend == FriendAction.None);
        bia.Chat.Remove(ana.Id);
        Assert.Equal(FriendState.Friends, bia.Store.Find(ana.Id)!.Friend);
        Assert.Empty(bia.Store.Load(ana.Id));
    }

    [Fact]
    public void FriendStateSurvivesARestart()
    {
        var (_, ana, bia) = Pair();
        Ask(ana, bia);
        bia.Chat.AcceptFriend(ana.Id, Now);
        var reopened = new DirectStore(Path.Combine(_folder, "ana"), Enumerable.Repeat((byte)7, 32).ToArray());
        Assert.Equal(FriendState.Friends, reopened.Find(bia.Id)!.Friend);
    }

    [Fact]
    public void FriendPayloadRoundTripsAndCarriesNoContent()
    {
        var (_, ana, bia) = Pair();
        var key = ana.Identity.PairKey(bia.AnnouncedKey, ana.Id, bia.Id)!;
        var sealedBody = DirectCrypto.SealMessage(key, ana.Id, bia.Id, 5, Now, new DirectPayload("texto escondido", Friend: FriendAction.Request));
        var other = bia.Identity.PairKey(ana.AnnouncedKey, bia.Id, ana.Id)!;
        Assert.True(DirectCrypto.TryOpenMessage(other, ana.Id, bia.Id, sealedBody, out _, out _, out var payload));
        Assert.Equal(FriendAction.Request, payload.Friend);
        Assert.Equal(string.Empty, payload.Text);
    }
}
