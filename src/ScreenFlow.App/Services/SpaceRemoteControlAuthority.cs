using ScreenFlow.Core.Control;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) Liga o controle remoto aos cargos do servidor: só quem tem <see cref="SpacePermission.RequestRemoteControl"/> pode
/// pedir (e ser liberado). Quem transmite continua sendo quem libera, pela janela do controle remoto.
/// </summary>
internal sealed class SpaceRemoteControlAuthority(RoomServer server) : IRemoteControlAuthority
{
    public bool MayRequestRemoteControl(Guid? member) => member is { } id && server.Rules.Can(id, SpacePermission.RequestRemoteControl);
}
