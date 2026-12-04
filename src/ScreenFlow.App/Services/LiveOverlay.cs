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
        var list = viewers.ToList();
        var people = Resolve(Names(list), Links(list));
        var signature = string.Join('|', people.Select(p => $"{p.Name}:{(p.Photo is null ? 0 : RuntimeHelpers.GetHashCode(p.Photo))}:{p.Link.Describe()}:{p.Link.Severe}"));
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

    /// <summary>
    /// (1.7.6) Como está a conexão de cada pessoa ligada direto (perda de pacotes e ping). Quem assiste pelo servidor ScreenFlow não
    /// entra: a medição de quem transmite é até o servidor, não até a pessoa.
    /// </summary>
    public static IReadOnlyDictionary<string, LinkQuality> Links(IEnumerable<ViewerInfo> viewers)
    {
        var links = new Dictionary<string, LinkQuality>(StringComparer.OrdinalIgnoreCase);
        foreach (var viewer in viewers.Where(v => v.State == ViewerState.Streaming && !v.IsServer))
        {
            var name = viewer.Name.Trim();
            if (name.Length > 0) links.TryAdd(name, LinkQuality.From(viewer.LossRate, viewer.RoundTripMs));
        }
        return links;
    }

    /// <summary>Acha a foto de cada nome entre as pessoas dos servidores (a foto de quem ainda não mandou aparece como inicial).</summary>
    private static IReadOnlyList<LiveViewer> Resolve(IReadOnlyList<string> names, IReadOnlyDictionary<string, LinkQuality> links)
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
        return names.Select(name =>
        {
            var link = links.TryGetValue(name, out var quality) ? quality : default;
            return known.TryGetValue(name, out var person)
                ? new LiveViewer(name, person.Photo, person.Id, link)
                : new LiveViewer(name, null, KeyFor(name), link);
        }).ToList();
    }

    /// <summary>Um Guid sempre igual para o mesmo nome (a cor do avatar sem foto não muda).</summary>
    private static Guid KeyFor(string name) => new(MD5.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant())));
}
