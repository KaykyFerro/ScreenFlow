using System.Net;
using System.Net.Sockets;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Network;

namespace ScreenFlow.Infrastructure.Session;

/// <summary>
/// (Segurança) Os limites de quem ainda não provou nada: quantos handshakes ao mesmo tempo (<see cref="ConnectionGate"/>),
/// o prazo do handshake inteiro e quantas pessoas do mesmo IP podem esperar a aprovação de quem transmite.
/// </summary>
public sealed partial class HostSession
{
    /// <summary>Prazo do handshake inteiro (Hello, Challenge, Auth e as respostas), contado desde a conexão.</summary>
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Quantas pessoas do mesmo IP podem esperar a aprovação de quem transmite ao mesmo tempo.</summary>
    public const int MaxWaitingApprovalPerAddress = 2;

    private readonly ConnectionGate _handshakes = new();

    /// <summary>Uma vaga no limite de handshakes, ou null (a conexão é fechada na hora).</summary>
    private ConnectionGate.Lease? TryEnterHandshake(TcpClient client)
    {
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        if (_handshakes.TryEnter(address) is { } lease) return lease;
        Log.Debug($"Conexão de {address} recusada: handshakes demais ao mesmo tempo.");
        client.Dispose();
        return null;
    }

    private bool TooManyWaitingFrom(string ip)
        => _viewers.Values.Count(v => v.State == ViewerState.WaitingApproval && v.Address == ip) >= MaxWaitingApprovalPerAddress;
}
