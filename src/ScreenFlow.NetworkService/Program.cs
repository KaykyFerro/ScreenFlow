using System.ServiceProcess;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Platform.PrivateNetwork;

namespace ScreenFlow.NetworkService;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { Log.Configure(Path.Combine(ServicePaths.DataDirectory, "logs")); }
        catch (Exception) { /* sem pasta de log o serviço ainda sobe: o Windows registra a falha dele */ }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("Exceção não tratada no serviço da rede privada", e.ExceptionObject as Exception);
            Log.Flush();
        };

        // "--console": roda no terminal (administrador) para diagnóstico, sem o gerenciador de serviços.
        if (args.Contains("--console"))
        {
            using var host = ServiceHost.Start();
            if (host is null) return 2;
            Console.WriteLine("Serviço da rede privada rodando. Enter para parar.");
            Console.ReadLine();
            return 0;
        }

        ServiceBase.Run(new NetworkWindowsService());
        return 0;
    }
}

/// <summary>A casca do serviço do Windows: o trabalho de verdade está em <see cref="ServiceHost"/>.</summary>
internal sealed class NetworkWindowsService : ServiceBase
{
    private ServiceHost? _host;

    public NetworkWindowsService()
    {
        ServiceName = ControlPipe.ServiceName;
        CanStop = true;
        CanPauseAndContinue = false;
        CanHandlePowerEvent = false;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        _host = ServiceHost.Start();
        if (_host is null)
        {
            // Sem configuração ou sem o nome do pipe livre: não finge que subiu.
            ExitCode = 1064; // ERROR_EXCEPTION_IN_SERVICE
            throw new InvalidOperationException("O serviço da rede privada não conseguiu iniciar (veja o log em ProgramData\\ScreenFlow\\Network\\logs).");
        }
    }

    protected override void OnStop()
    {
        _host?.Dispose();
        _host = null;
        Log.Flush();
    }
}
