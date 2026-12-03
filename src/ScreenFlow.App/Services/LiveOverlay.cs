using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using ScreenFlow.App.Windows;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.6.0) Liga e atualiza o aviso "AO VIVO" com as fotos de quem assiste (<see cref="LiveOverlayWindow"/>). Quem
/// transmite chama <see cref="Start"/> quando entra no ar, <see cref="Update"/> a cada mudança em quem assiste e
/// <see cref="Stop"/> ao encerrar. Tudo na thread da interface.
/// </summary>
public sealed class LiveOverlayController
{
    private LiveOverlayWindow? _window;
    private CaptureTarget? _target;
    private StreamMode _mode;
    private string _signature = string.Empty;

    /// <summary>O aviso só faz sentido sobre uma tela transmitida (não na festa de música nem na câmera sozinha).</summary>
    public static bool Applies(StreamMode mode) => mode == StreamMode.Screen;

    public void Start(CaptureTarget target, StreamMode mode)
    {
        _target = target;
        _mode = mode;
        _signature = string.Empty;
    }

    public void Stop()
    {
        _target = null;
        _signature = string.Empty;
        var window = _window;
        _window = null;
        window?.Dismiss();
    }

    /// <summary>Mostra, atualiza ou esconde o aviso conforme o que está ligado e quem assiste agora.</summary>
    public void Update(IEnumerable<ViewerInfo> viewers)
    {
        if (_target is null || AppServices.DemoMode || !Applies(_mode) || !AppServices.Settings.Current.LiveOverlay)
        {
            var window = _window;
            _window = null;
            _signature = string.Empty;
            window?.Dismiss();
            return;
        }
        var people = Resolve(Names(viewers));
        var signature = string.Join('|', people.Select(p => $"{p.Name}:{(p.Photo is null ? 0 : RuntimeHelpers.GetHashCode(p.Photo))}"));
        if (_window is null)
        {
            _window = new LiveOverlayWindow();
            _window.SetMonitor(LiveOverlayWindow.MonitorFor(_target, AppServices.Monitors()));
            _signature = string.Empty;
        }
        if (signature != _signature)
        {
            _signature = signature;
            _window.SetViewers(people);
        }
        _window.Present();
    }

    /// <summary>
    /// Os nomes de quem assiste: cada pessoa conectada direto e, nas linhas do servidor ScreenFlow, quem assiste por ele.
    /// Sem repetir (a ordem de chegada vale).
    /// </summary>
    public static IReadOnlyList<string> Names(IEnumerable<ViewerInfo> viewers)
    {
        var names = new List<string>();
        foreach (var viewer in viewers.Where(v => v.State == ViewerState.Streaming))
        {
            if (viewer.IsServer)
            {
                foreach (var name in viewer.AudienceNames ?? []) Add(names, name);
            }
            else Add(names, viewer.Name);
        }
        return names;

        static void Add(List<string> list, string name)
        {
            var clean = name.Trim();
            if (clean.Length > 0 && !list.Contains(clean, StringComparer.OrdinalIgnoreCase)) list.Add(clean);
        }
    }

    /// <summary>Acha a foto de cada nome entre as pessoas dos servidores (a foto de quem ainda não mandou aparece como inicial).</summary>
    private static IReadOnlyList<LiveViewer> Resolve(IReadOnlyList<string> names)
    {
        var known = new Dictionary<string, RoomPersonRow>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var server in AppServices.Room.AllServers)
                foreach (var person in server.People)
                    known.TryAdd(person.Name, person);
        }
        catch (Exception exception)
        {
            Log.Warn($"Não deu para achar as fotos de quem assiste: {exception.Message}");
        }
        return names.Select(name => known.TryGetValue(name, out var person)
            ? new LiveViewer(name, person.Photo, person.Id)
            : new LiveViewer(name, null, KeyFor(name))).ToList();
    }

    /// <summary>Um Guid sempre igual para o mesmo nome (a cor do avatar sem foto não muda).</summary>
    private static Guid KeyFor(string name) => new(MD5.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant())));
}
