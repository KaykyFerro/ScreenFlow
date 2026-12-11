using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>
/// (1.8.3) O volume de um app (o do misturador do Windows, "Volume do app"): lê e muda o volume das sessões de som dos
/// processos do app em todas as saídas ligadas. O app é achado pelo mesmo id dos controles de mídia (<see cref="MediaApps.Matches"/>),
/// o que cobre navegadores que tocam por vários processos.
/// </summary>
public static class AppVolume
{
    /// <summary>O volume do app (0 a 1; a maior entre as sessões), ou null se ele não tem sessão de som agora.</summary>
    public static float? Get(string? appId)
    {
        float? best = null;
        ForEachSession(appId, volume =>
        {
            var level = volume.Volume;
            best = best is { } current ? Math.Max(current, level) : level;
        });
        return best;
    }

    /// <summary>Muda o volume (0 a 1) de todas as sessões do app. Devolve se mudou alguma.</summary>
    public static bool Set(string? appId, float level)
    {
        level = Math.Clamp(level, 0f, 1f);
        var changed = false;
        ForEachSession(appId, volume =>
        {
            volume.Volume = level;
            changed = true;
        });
        return changed;
    }

    private static void ForEachSession(string? appId, Action<SimpleAudioVolume> action)
    {
        if (string.IsNullOrWhiteSpace(appId)) return;
        try
        {
            var pathCache = new Dictionary<int, bool>();
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var manager = device.AudioSessionManager;
                    manager.RefreshSessions();
                    var sessions = manager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        try
                        {
                            if (session.IsSystemSoundsSession) continue;
                            var pid = (int)session.GetProcessID;
                            if (pid == Environment.ProcessId) continue; // nunca o próprio ScreenFlow
                            if (!pathCache.TryGetValue(pid, out var matches))
                            {
                                var path = ProcessTable.ImagePath(pid);
                                matches = path is not null && MediaApps.Matches(appId, MutedApp.NormalizeExe(path));
                                pathCache[pid] = matches;
                            }
                            if (matches) action(session.SimpleAudioVolume);
                        }
                        catch (Exception exception) when (exception is COMException or InvalidCastException) { }
                    }
                }
                catch (Exception exception) { Log.Debug($"Volume do app: uma saída de som não leu ({exception.Message})."); }
                finally { try { device.Dispose(); } catch { } }
            }
        }
        catch (Exception exception) { Log.Debug($"Volume do app não leu as sessões: {exception.Message}"); }
    }
}
