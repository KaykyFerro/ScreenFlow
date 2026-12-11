using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Platform.PrivateNetwork;
using ScreenFlow.Infrastructure.Security;

namespace ScreenFlow.NetworkService;

/// <summary>Monta e segura tudo que o serviço usa: identidade da rede, controlador, e o pipe de comando. Dispose fecha a rede e o adaptador.</summary>
internal sealed class ServiceHost : IDisposable
{
    private readonly NetworkController _controller;
    private readonly ControlServer _server;
    private readonly WindowsNetworkPlatform _platform;

    private ServiceHost(NetworkController controller, ControlServer server, WindowsNetworkPlatform platform)
    {
        _controller = controller;
        _server = server;
        _platform = platform;
    }

    public static ServiceHost? Start()
    {
        var config = ServiceConfig.Load();
        if (config is null)
        {
            Log.Error("Serviço da rede privada: configuração ausente ou sem contas autorizadas (service.json).");
            return null;
        }
        try
        {
            // A identidade e os convites ficam em ProgramData (só SYSTEM/administradores leem), cifrados pelo DPAPI do SYSTEM.
            var store = new NetworkStore(ServicePaths.DataDirectory, new WindowsSecretProtector("ScreenFlow.Network.v1"));
            var platform = new WindowsNetworkPlatform();
            var controller = new NetworkController(platform, store);
            var factory = new ControlPipe.Factory(config.AllowedSids);
            var server = new ControlServer(ControlPipe.Name, new ControlDispatcher(controller), factory.Create, ControlPipe.Authorizer(config.AllowedSids));
            server.Start();
            Log.Info($"Serviço da rede privada iniciado ({config.AllowedSids.Count} conta(s) autorizada(s)).");
            return new ServiceHost(controller, server, platform);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Error("Serviço da rede privada não iniciou", e);
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            _server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            _controller.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Log.Warn($"Serviço da rede privada: erro ao encerrar ({e.GetType().Name})."); }
        Log.Info("Serviço da rede privada encerrado.");
    }
}
