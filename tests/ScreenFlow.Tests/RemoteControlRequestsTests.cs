using ScreenFlow.Core.Control;
using ScreenFlow.Core.Protocol;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(Segurança) Pedidos de controle remoto: escopos pedidos, prazo, recusa com espera, repetidos e o registro.</summary>
public sealed class RemoteControlRequestsTests
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);

    private static RemoteControlRequest Ask(Guid id, string name, DateTimeOffset at, RemoteControlScope scopes = RemoteControlScope.Mouse | RemoteControlScope.Keyboard)
        => new(id, name, scopes, at, "26.1.2.3", IdentityVerified: false);

    [Fact]
    public void ANewRequestIsPendingAndLogged()
    {
        var requests = new RemoteControlRequests();
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Alice, "Alice", T0, RemoteControlScope.Gamepad)));
        var pending = Assert.Single(requests.Pending);
        Assert.Equal((Alice, RemoteControlScope.Gamepad, "26.1.2.3", false), (pending.ViewerId, pending.Scopes, pending.Address, pending.IdentityVerified));
        var log = Assert.Single(requests.History);
        Assert.Equal(RemoteControlAction.Requested, log.Action);
        Assert.Equal(T0, log.At);
    }

    [Fact]
    public void RepeatedRequestsAndReconnectionsDoNotNotifyAgainWithinTheInterval()
    {
        var requests = new RemoteControlRequests();
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Alice, "Alice", T0)));
        // O mesmo viewer pedindo de novo dentro do intervalo: substitui sem avisar e sem esticar o prazo.
        Assert.Equal(RequestOutcome.Duplicate, requests.Submit(Ask(Alice, "Alice", T0.AddSeconds(2), RemoteControlScope.All)));
        Assert.Equal(RemoteControlScope.All, Assert.Single(requests.Pending).Scopes);
        Assert.Equal(T0, requests.Pending[0].At);
        // Reconectou (id novo, mesmo nome, qualquer caixa): aparece, mas sem aviso novo.
        var again = Guid.NewGuid();
        Assert.Equal(RequestOutcome.Duplicate, requests.Submit(Ask(again, "ALICE", T0.AddSeconds(3))));
        Assert.Equal(2, requests.Pending.Count);
        Assert.True(requests.Forget(Alice));
        Assert.Equal(again, Assert.Single(requests.Pending).ViewerId);
        // Outra pessoa avisa normalmente.
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Bob, "Bob", T0.AddSeconds(4))));
        Assert.Equal(2, requests.History.Count(e => e.Action == RemoteControlAction.Requested));
    }

    [Fact]
    public void AskingAgainAfterTheIntervalNotifiesAgainWithoutDuplicatingThePendingRequest()
    {
        var requests = new RemoteControlRequests();
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Alice, "Alice", T0)));
        // Ninguém respondeu e a pessoa clicou de novo: antes do intervalo, calado; depois, o aviso aparece outra vez.
        Assert.Equal(RequestOutcome.Duplicate, requests.Submit(Ask(Alice, "Alice", T0.Add(RemoteControlRequests.RenotifyInterval).AddTicks(-1))));
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Alice, "Alice", T0.Add(RemoteControlRequests.RenotifyInterval))));
        Assert.Single(requests.Pending);
        Assert.Equal(T0, requests.Pending[0].At);
        // E o intervalo conta do último aviso, não do primeiro: clicar sem parar não enche a tela.
        var second = T0.Add(RemoteControlRequests.RenotifyInterval);
        Assert.Equal(RequestOutcome.Duplicate, requests.Submit(Ask(Alice, "Alice", second.AddSeconds(1))));
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Alice, "Alice", second.Add(RemoteControlRequests.RenotifyInterval))));
        Assert.Equal(3, requests.History.Count(e => e.Action == RemoteControlAction.Requested));
    }

    [Fact]
    public void PendingRequestsExpireOnTheTick()
    {
        var requests = new RemoteControlRequests();
        requests.Submit(Ask(Alice, "Alice", T0));
        requests.Submit(Ask(Bob, "Bob", T0.AddSeconds(90)));
        Assert.Empty(requests.Tick(T0.Add(RemoteControlRequests.PendingTimeout).AddTicks(-1)));
        var expired = Assert.Single(requests.Tick(T0.Add(RemoteControlRequests.PendingTimeout)));
        Assert.Equal(Alice, expired.ViewerId);
        Assert.Equal(Bob, Assert.Single(requests.Pending).ViewerId);
        Assert.Contains(requests.History, e => e.ViewerId == Alice && e.Action == RemoteControlAction.RequestExpired);
        Assert.Single(requests.Tick(T0.AddSeconds(90).Add(RemoteControlRequests.PendingTimeout)));
        Assert.Empty(requests.Pending);
    }

    [Fact]
    public void DenyBlocksTheSamePersonAndNameForTheCooldown()
    {
        var requests = new RemoteControlRequests();
        requests.Submit(Ask(Alice, "Alice", T0, RemoteControlScope.All));
        var denied = requests.Deny(Alice, "Alice", T0.AddSeconds(5));
        Assert.Equal(RemoteControlScope.All, denied?.Scopes);
        Assert.Empty(requests.Pending);
        var log = requests.History[^1];
        Assert.Equal((RemoteControlAction.Denied, Alice, "Alice", RemoteControlScope.All), (log.Action, log.ViewerId, log.Name, log.Scopes));

        Assert.Equal(RequestOutcome.Blocked, requests.Submit(Ask(Alice, "Alice", T0.AddSeconds(7))));
        // Reconectar com outro id e o mesmo nome também não passa.
        Assert.Equal(RequestOutcome.Blocked, requests.Submit(Ask(Guid.NewGuid(), "alice", T0.AddSeconds(8))));
        Assert.True(requests.IsBlocked(Alice, "", T0.AddSeconds(9)));
        Assert.Empty(requests.Pending);
        // Outra pessoa não é afetada.
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Bob, "Bob", T0.AddSeconds(9))));
        // Passada a espera (5 s), pode pedir de novo.
        Assert.False(requests.IsBlocked(Alice, "Alice", T0.AddSeconds(5).Add(RemoteControlRequests.DenyCooldown)));
        Assert.NotEqual(RequestOutcome.Blocked, requests.Submit(Ask(Alice, "Alice", T0.AddSeconds(5).Add(RemoteControlRequests.DenyCooldown))));
    }

    [Fact]
    public void DenyWithoutARequestStillBlocksAndApproveLiftsIt()
    {
        var requests = new RemoteControlRequests();
        Assert.Null(requests.Deny(Alice, "Alice", T0));
        Assert.True(requests.IsBlocked(Alice, "Alice", T0.AddSeconds(1)));
        requests.Approve(Alice, "Alice", RemoteControlScope.Mouse, T0.AddSeconds(2));
        Assert.False(requests.IsBlocked(Alice, "Alice", T0.AddSeconds(3)));
        Assert.Equal(RemoteControlAction.Granted, requests.History[^1].Action);
        Assert.Equal(RemoteControlScope.Mouse, requests.History[^1].Scopes);
    }

    [Fact]
    public void ApproveRemovesThePendingRequestAndTheNextRequestNotifies()
    {
        var requests = new RemoteControlRequests();
        requests.Submit(Ask(Alice, "Alice", T0));
        requests.Approve(Alice, "Alice", RemoteControlScope.Keyboard, T0.AddSeconds(3));
        Assert.Empty(requests.Pending);
        // Depois de um corte, pedir de novo avisa (não é repetido).
        Assert.Equal(RequestOutcome.New, requests.Submit(Ask(Alice, "Alice", T0.AddSeconds(30))));
    }

    [Fact]
    public void HistoryAndPendingAreBounded()
    {
        var requests = new RemoteControlRequests();
        for (var i = 0; i < RemoteControlRequests.MaxHistory + 50; i++)
            requests.Submit(Ask(Guid.NewGuid(), $"P{i}", T0.AddMilliseconds(i)));
        Assert.Equal(RemoteControlRequests.MaxHistory, requests.History.Count);
        Assert.Equal(RemoteControlRequests.MaxPending, requests.Pending.Count);
    }

    [Fact]
    public void RequestMessageCarriesScopesAndOldViewersMeanMouseAndKeyboard()
    {
        // App antigo (até 1.7.8): só o "wantsGamepad".
        var old = (ControlRequestMessage)ControlFraming.Deserialize("""{"t":"ctlask","wantsGamepad":false}"""u8);
        Assert.Null(old.Scope);
        Assert.Equal((int)(RemoteControlScope.Mouse | RemoteControlScope.Keyboard), old.RequestedScope);
        var oldPad = (ControlRequestMessage)ControlFraming.Deserialize("""{"t":"ctlask","wantsGamepad":true}"""u8);
        Assert.Equal((int)RemoteControlScope.All, oldPad.RequestedScope);

        var message = new ControlRequestMessage(true, (int)RemoteControlScope.Gamepad);
        var frame = ControlFraming.Serialize(message);
        var back = (ControlRequestMessage)ControlFraming.Deserialize(frame.AsSpan(4));
        Assert.Equal((int)RemoteControlScope.Gamepad, back.RequestedScope);
        // Bits que não existem não passam.
        Assert.Equal((int)RemoteControlScope.Keyboard, new ControlRequestMessage(Scope: 0x7FFF_FFF2).RequestedScope);
        Assert.Equal(ControlGrantMessage.NoteDenied, ((ControlGrantMessage)ControlFraming.Deserialize(ControlFraming.Serialize(new ControlGrantMessage(0, ControlGrantMessage.NoteDenied)).AsSpan(4))).Note);
    }
}
