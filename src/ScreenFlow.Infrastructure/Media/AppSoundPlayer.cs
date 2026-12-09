using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;

namespace ScreenFlow.Infrastructure.Media;

/// <summary>Os avisos sonoros do app fora da voz (1.5.0).</summary>
public enum AppSound
{
    /// <summary>Mensagem nova num canal de texto.</summary>
    Message,
    /// <summary>Mensagem nova numa conversa privada.</summary>
    DirectMessage,
    /// <summary>Alguém pedindo para assistir ou para entrar.</summary>
    Alert,
    /// <summary>Um envio de arquivo terminou.</summary>
    Done,
    /// <summary>(1.8.0) Uma chamada tocando (uma frase curta; quem usa repete até atenderem).</summary>
    Ringing,
    /// <summary>(1.8.0) A chamada acabou, foi recusada ou ninguém atendeu.</summary>
    CallEnded,
}

/// <summary>
/// (1.5.0) Os sons do app que não são a voz: avisos (mensagem nova, alguém pedindo para assistir) e trechos de áudio
/// (mensagens de voz, figurinhas com som). Tudo passa pelo volume "Sons do aplicativo" do mixer e sai pela saída
/// escolhida para a voz (o fone), ou pela padrão do Windows. A saída só abre quando um som toca e fecha sozinha depois
/// de alguns segundos em silêncio, então nada fica aberto à toa.
/// </summary>
public sealed class AppSoundPlayer : IDisposable
{
    private static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(AudioProfile.SampleRate, AudioProfile.Channels);
    private static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(8);

    // Depois dos campos acima, de propósito: os campos estáticos são preenchidos na ordem do arquivo, e o construtor
    // usa o Format (antes dele, o Format ainda era null e o ScreenFlow nem abria).
    public static AppSoundPlayer Shared { get; } = new();

    private readonly object _gate = new();
    private readonly MixingSampleProvider _mixer = new(Format) { ReadFully = true };
    private readonly System.Threading.Timer _idle;
    private WasapiOut? _output;
    private string? _openedOn;
    private long _lastSoundTick;
    private bool _disposed;

    public AppSoundPlayer() => _idle = new System.Threading.Timer(_ => CloseIfIdle(), null, Timeout.Infinite, Timeout.Infinite);

    /// <summary>A saída escolhida para a voz (null: a padrão do Windows). Vale no próximo som.</summary>
    public string? SpeakerId { get; set; }

    /// <summary>Toca um aviso curto.</summary>
    public void Play(AppSound sound) => Add(new ToneClip(sound));

    /// <summary>
    /// Toca um trecho de áudio (48 kHz; <paramref name="channels"/> 2 = estéreo intercalado, 1 = mono, que sai igual
    /// nos dois lados). Devolve o controle da reprodução (pausar, pular, parar, velocidade), que termina sozinho no fim,
    /// ou null se a saída de som não abriu.
    /// </summary>
    public ClipPlayback? PlayClip(float[] samples, int channels = AudioProfile.Channels, double speed = 1, TimeSpan? start = null)
    {
        var playback = new ClipPlayback(samples, channels, speed, start ?? TimeSpan.Zero);
        return Add(playback) ? playback : null;
    }

    private bool Add(ISampleProvider provider)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                EnsureOpen();
                _mixer.AddMixerInput(provider);
                _lastSoundTick = Environment.TickCount64;
                _idle.Change(IdleClose, IdleClose);
                return true;
            }
            catch (Exception exception)
            {
                Log.Warn($"Não deu para tocar o som do app: {exception.Message}");
                Close();
                return false;
            }
        }
    }

    private void EnsureOpen()
    {
        if (_output is not null && _openedOn == SpeakerId) return;
        Close();
        var output = OpenDevice(SpeakerId);
        output.Init(new GainSampleProvider(_mixer, AudioMixer.AppSounds));
        output.Play();
        _output = output;
        _openedOn = SpeakerId;
    }

    private static WasapiOut OpenDevice(string? speakerId)
    {
        if (speakerId is { } id)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(id);
                if (device.State == DeviceState.Active) return new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
            }
            catch (Exception exception) { Log.Debug($"Saída escolhida indisponível para os sons do app: {exception.Message}"); }
        }
        return new WasapiOut(AudioClientShareMode.Shared, true, 60);
    }

    private void CloseIfIdle()
    {
        lock (_gate)
        {
            if (_output is null) return;
            if (_mixer.MixerInputs.Any() || Environment.TickCount64 - _lastSoundTick < IdleClose.TotalMilliseconds) return;
            Close();
            _idle.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void Close()
    {
        var output = _output;
        _output = null;
        _openedOn = null;
        if (output is null) return;
        try { output.Stop(); } catch { }
        try { output.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _idle.Dispose();
            _mixer.RemoveAllMixerInputs();
            Close();
        }
    }

    /// <summary>Um aviso de poucas notas suaves (seno com um harmônico, ataque e saída em rampa).</summary>
    private sealed class ToneClip : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public ToneClip(AppSound sound)
        {
            (double Hz, int Ms)[] notes = sound switch
            {
                AppSound.Message => [(783.99, 55), (1174.66, 110)],
                AppSound.DirectMessage => [(659.25, 70), (987.77, 70), (1318.51, 130)],
                AppSound.Alert => [(523.25, 110), (659.25, 110), (783.99, 180)],
                AppSound.Ringing => [(880.00, 180), (0, 90), (880.00, 180), (0, 90), (659.25, 260)],
                AppSound.CallEnded => [(783.99, 110), (587.33, 110), (392.00, 220)],
                _ => [(1046.50, 70), (1567.98, 140)],
            };
            const double amplitude = 0.14;
            var total = notes.Sum(n => n.Ms) * AudioProfile.SampleRate / 1000;
            _samples = new float[total * 2];
            var offset = 0;
            foreach (var (hz, ms) in notes)
            {
                var count = ms * AudioProfile.SampleRate / 1000;
                for (var i = 0; i < count; i++)
                {
                    var t = i / (double)AudioProfile.SampleRate;
                    var attack = Math.Min(1, i / (AudioProfile.SampleRate * 0.005));
                    var release = Math.Min(1, (count - i) / (AudioProfile.SampleRate * 0.04));
                    var tone = Math.Sin(2 * Math.PI * hz * t) + 0.2 * Math.Sin(4 * Math.PI * hz * t);
                    var value = (float)(tone * amplitude * attack * release);
                    _samples[(offset + i) * 2] = value;
                    _samples[(offset + i) * 2 + 1] = value;
                }
                offset += count;
            }
        }

        public WaveFormat WaveFormat => Format;

        public int Read(float[] buffer, int offset, int count)
        {
            var n = Math.Min(count, _samples.Length - _position);
            if (n <= 0) return 0;
            Array.Copy(_samples, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }
}

/// <summary>
/// (1.5.0) Um trecho de áudio tocando nos sons do app (mensagem de voz, figurinha com som): pausar, continuar, pular
/// para um ponto, mudar a velocidade (mantendo o tom da voz) e parar. A leitura em si é do <see cref="ClipReader"/>.
/// Seguro para chamar de qualquer thread; <see cref="Ended"/> é chamado na thread do áudio, na mesma leitura em que o
/// trecho acaba (o mixer tira o trecho do mix nessa leitura e não lê mais).
/// </summary>
public sealed class ClipPlayback : ISampleProvider
{
    private readonly ClipReader _reader;

    internal ClipPlayback(float[] samples, int channels, double speed, TimeSpan start)
        => _reader = new ClipReader(samples, channels, AudioProfile.SampleRate, speed, start);

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(AudioProfile.SampleRate, ClipReader.Channels);

    public TimeSpan Duration => _reader.Duration;
    public TimeSpan Position => _reader.Position;

    public bool Paused
    {
        get => _reader.Paused;
        set => _reader.Paused = value;
    }

    public bool IsFinished => _reader.IsFinished;

    /// <summary>Velocidade (0,5 a 2), sem mudar o tom.</summary>
    public double Speed
    {
        get => _reader.Speed;
        set => _reader.Speed = value;
    }

    /// <summary>Terminou (chegou ao fim ou foi parado). Chamado uma vez.</summary>
    public event Action<ClipPlayback>? Ended;

    public void Seek(TimeSpan position) => _reader.Seek(position);

    public void Stop() => _reader.Stop();

    public int Read(float[] buffer, int offset, int count)
    {
        var produced = _reader.Read(buffer.AsSpan(offset, count), out var ended);
        if (ended) Ended?.Invoke(this);
        return produced;
    }
}
