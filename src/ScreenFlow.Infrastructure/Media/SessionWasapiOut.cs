using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>Para que o Windows mostra cada saída do app: três "dispositivos" no misturador de volume (1.8.3).</summary>
public enum AudioRole { Voice, Notifications, Streams }

/// <summary>
/// (1.8.3) Saída WASAPI compartilhada, por eventos, que abre o fluxo com um identificador de sessão e um nome próprios. O
/// <see cref="WasapiOut"/> do NAudio abre sempre na sessão padrão do processo, então voz, avisos e transmissões apareciam como uma
/// entrada só no misturador do Windows (e dividiam o mesmo volume). Aqui cada função (<see cref="AudioRole"/>) tem a sua, com o
/// volume dela guardado pelo Windows. O formato da fonte vai direto ao Windows, que converte para o do dispositivo
/// (AutoConvertPcm), então não há reamostragem nossa.
/// </summary>
public sealed class SessionWasapiOut : IWavePlayer
{
    private readonly MMDevice _device;
    private readonly Guid _session;
    private readonly string _displayName;
    private readonly int _latencyMs;
    private readonly object _gate = new();
    private AudioClient? _client;
    private AudioRenderClient? _render;
    private IWaveProvider? _source;
    private EventWaitHandle? _frameEvent;
    private Thread? _thread;
    private byte[] _scratch = [];
    private int _blockAlign;
    private volatile PlaybackState _state = PlaybackState.Stopped;
    private bool _disposed;

    public SessionWasapiOut(MMDevice device, Guid session, string displayName, int latencyMs)
    {
        _device = device;
        _session = session;
        _displayName = displayName;
        _latencyMs = Math.Clamp(latencyMs, 10, 200);
    }

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    /// <summary>Quem abriu a saída já tem certeza de que ela serve: ao descartar, devolve também o dispositivo ao Windows.</summary>
    public bool OwnsDevice { get; set; }

    public PlaybackState PlaybackState => _state;
    public WaveFormat OutputWaveFormat => _source?.WaveFormat ?? new WaveFormat();
    public float Volume
    {
        get => 1f;
        set { /* o volume é o da sessão, no misturador do Windows */ }
    }

    public void Init(IWaveProvider waveProvider)
    {
        lock (_gate)
        {
            if (_client is not null) throw new InvalidOperationException("Esta saída já foi iniciada.");
            _source = waveProvider;
            _blockAlign = waveProvider.WaveFormat.BlockAlign;
            var before = SessionsNow();
            var client = _device.AudioClient;
            var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
            client.Initialize(AudioClientShareMode.Shared, flags, _latencyMs * 10_000L, 0, waveProvider.WaveFormat, _session);
            _frameEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            client.SetEventHandle(_frameEvent.SafeWaitHandle.DangerousGetHandle());
            _render = client.AudioRenderClient;
            _scratch = new byte[client.BufferSize * _blockAlign];
            _client = client;
            NameSession(before);
        }
    }

    /// <summary>
    /// O nome, o ícone e o grupo que o Windows mostra para esta sessão. Cada função ganha o próprio grupo
    /// (<c>SetGroupingParam</c>): sem isso o misturador junta tudo o que é do mesmo processo numa barra só. A sessão é achada
    /// pelo identificador que passamos ao abrir o fluxo ou, se o Windows não o repete no texto, por ser nova neste processo.
    /// Só enfeite: se não achar a sessão, o som toca do mesmo jeito.
    /// </summary>
    private void NameSession(HashSet<string>? before = null)
    {
        try
        {
            var manager = _device.AudioSessionManager;
            manager.RefreshSessions();
            var pid = (uint)Environment.ProcessId;
            var wanted = _session.ToString("B");
            var sessions = manager.Sessions;
            AudioSessionControl? fresh = null;
            for (var i = 0; i < sessions.Count; i++)
            {
                var control = sessions[i];
                if (control.GetProcessID != pid) continue;
                var instance = control.GetSessionInstanceIdentifier ?? string.Empty;
                var identifier = control.GetSessionIdentifier ?? string.Empty;
                if (instance.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0 || identifier.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Apply(control);
                    return;
                }
                if (before is not null && !before.Contains(instance)) fresh = control;
            }
            if (fresh is not null) Apply(fresh);
        }
        catch (Exception exception) { Log.Debug($"Nome da sessão de áudio não aplicado: {exception.Message}"); }
    }

    private void Apply(AudioSessionControl control)
    {
        control.DisplayName = _displayName;
        try { control.IconPath = Environment.ProcessPath ?? string.Empty; } catch (Exception exception) { Log.Debug($"Ícone da sessão de áudio não aplicado: {exception.Message}"); }
        try { control.SetGroupingParam(_session, Guid.Empty); } catch (Exception exception) { Log.Debug($"Grupo da sessão de áudio não aplicado: {exception.Message}"); }
    }

    /// <summary>Os identificadores das sessões deste processo agora (para achar a que o fluxo novo criou).</summary>
    private HashSet<string> SessionsNow()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var manager = _device.AudioSessionManager;
            manager.RefreshSessions();
            var pid = (uint)Environment.ProcessId;
            var sessions = manager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
                if (sessions[i].GetProcessID == pid) found.Add(sessions[i].GetSessionInstanceIdentifier ?? string.Empty);
        }
        catch (Exception exception) { Log.Debug($"Sessões de áudio não listadas: {exception.Message}"); }
        return found;
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_client is null || _disposed) throw new InvalidOperationException("Inicie a saída antes de tocar.");
            if (_state == PlaybackState.Playing) return;
            if (_state == PlaybackState.Paused)
            {
                _state = PlaybackState.Playing;
                _client.Start();
                return;
            }
            _state = PlaybackState.Playing;
            _thread = new Thread(RenderLoop) { IsBackground = true, Name = "Saída de som (" + _displayName + ")", Priority = ThreadPriority.Highest };
            _thread.Start();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_state != PlaybackState.Playing) return;
            _state = PlaybackState.Paused;
            try { _client?.Stop(); } catch { }
        }
    }

    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_state == PlaybackState.Stopped) return;
            _state = PlaybackState.Stopped;
            thread = _thread;
            _thread = null;
            try { _frameEvent?.Set(); } catch { }
        }
        if (thread is not null && thread != Thread.CurrentThread) thread.Join(TimeSpan.FromSeconds(2));
        try { _client?.Stop(); _client?.Reset(); } catch { }
    }

    private void RenderLoop()
    {
        Exception? failure = null;
        try
        {
            var client = _client!;
            Fill(client.BufferSize);
            client.Start();
            // Com o fluxo rodando o Windows já lista a sessão: confirma nome, ícone e grupo. Fora desta thread, que não pode atrasar o som.
            _ = Task.Run(async () =>
            {
                await Task.Delay(400).ConfigureAwait(false);
                if (_state != PlaybackState.Stopped && !_disposed) NameSession();
            });
            var wait = TimeSpan.FromMilliseconds(Math.Max(200, _latencyMs * 4));
            while (_state != PlaybackState.Stopped)
            {
                if (!_frameEvent!.WaitOne(wait)) continue; // sem evento por um tempo (dispositivo parado): tenta de novo
                if (_state != PlaybackState.Playing) continue;
                var free = client.BufferSize - client.CurrentPadding;
                if (free > 0) Fill(free);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            Log.Warn($"A saída de som \"{_displayName}\" parou: {exception.Message}");
        }
        finally
        {
            _state = PlaybackState.Stopped;
            try { _client?.Stop(); } catch { }
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(failure));
        }
    }

    private void Fill(int frames)
    {
        var bytes = frames * _blockAlign;
        if (bytes > _scratch.Length) frames = _scratch.Length / _blockAlign;
        bytes = frames * _blockAlign;
        var read = _source!.Read(_scratch, 0, bytes);
        if (read < bytes) Array.Clear(_scratch, read, bytes - read);
        var buffer = _render!.GetBuffer(frames);
        Marshal.Copy(_scratch, 0, buffer, bytes);
        _render.ReleaseBuffer(frames, read == 0 ? AudioClientBufferFlags.Silent : AudioClientBufferFlags.None);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
        try { _render?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        try { _frameEvent?.Dispose(); } catch { }
        if (OwnsDevice) try { _device.Dispose(); } catch { }
        _render = null;
        _client = null;
        _frameEvent = null;
    }
}
