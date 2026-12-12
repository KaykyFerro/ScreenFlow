using Concentus;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Protocol;
using AudioProfile = ScreenFlow.Core.Media.AudioProfile;
#if ANDROID
using Android.Media;
#endif

namespace ScreenFlow.Infrastructure.Media;

/// <summary>Som da transmissão no celular: Opus (Concentus, C# puro) para AudioTrack em float estéreo de 48 kHz.</summary>
public sealed class AudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(AudioProfile.SampleRate, AudioProfile.Channels);
    private readonly float[] _pcm = new float[AudioProfile.SampleRate / 10 * AudioProfile.Channels]; // até 100 ms
    private readonly bool _outputEnabled;
    private uint? _lastSequence;
    private float _volume;
#if ANDROID
    private readonly AudioTrack? _track;
#endif

    public AudioPlayer(float volume, AudioProfile profile, bool outputEnabled = true, string? speakerId = null)
    {
        Profile = profile;
        _outputEnabled = outputEnabled;
        _volume = volume;
#if ANDROID
        if (outputEnabled)
        {
            var format = new AudioFormat.Builder().SetEncoding(Encoding.PcmFloat)!.SetSampleRate(AudioProfile.SampleRate)!.SetChannelMask(ChannelOut.Stereo)!.Build()!;
            var attributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Movie)!.Build()!;
            var minimum = AudioTrack.GetMinBufferSize(AudioProfile.SampleRate, ChannelOut.Stereo, Encoding.PcmFloat);
            _track = new AudioTrack.Builder()
                .SetAudioAttributes(attributes)
                .SetAudioFormat(format)
                .SetBufferSizeInBytes(Math.Max(minimum, AudioProfile.SampleRate * 2 * 4 / 10))
                .SetTransferMode(AudioTrackMode.Stream)
                .SetPerformanceMode(AudioTrackPerformanceMode.LowLatency)
                .Build();
            _track.SetVolume(volume);
            _track.Play();
        }
#endif
    }

    public event Action<string>? Notice;
    public AudioProfile Profile { get; }
    public AudioMeter Meter { get; } = new();
    public long PacketsDecoded { get; private set; }
    public long PacketsRecovered { get; private set; }
    public long Underruns => 0;
    public TimeSpan Buffered => TimeSpan.Zero;

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = value;
#if ANDROID
            _track?.SetVolume(value);
#endif
        }
    }

    public void SetSpeaker(string? speakerId) { }

    public void Play(ReadOnlySpan<byte> data, double lagMs)
    {
        if (lagMs > 80) return;
        lock (_gate) Decode(data);
    }

    public void NewStream()
    {
        lock (_gate)
        {
            _lastSequence = null;
            _decoder.ResetState();
        }
    }

    public void PlayPair(uint sequence, ReadOnlySpan<byte> payload)
    {
        if (!AudioPair.TryUnpack(payload, out var current, out var previous)) return;
        lock (_gate)
        {
            switch (AudioSequence.Classify(_lastSequence, sequence, !previous.IsEmpty))
            {
                case AudioFrameAction.Drop:
                    return;
                case AudioFrameAction.RecoverPrevious:
                    Decode(previous);
                    PacketsRecovered++;
                    break;
                case AudioFrameAction.Restart:
                    _decoder.ResetState();
                    break;
            }
            _lastSequence = sequence;
            Decode(current);
        }
    }

    private void Decode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        int samples;
        try { samples = _decoder.Decode(data, _pcm, _pcm.Length / AudioProfile.Channels); }
        catch (Exception exception) { Notice?.Invoke($"Áudio: {exception.Message}"); return; }
        if (samples <= 0) return;
        var span = _pcm.AsSpan(0, samples * AudioProfile.Channels);
        Meter.AddInterleaved(span);
        PacketsDecoded++;
#if ANDROID
        if (_outputEnabled) _track?.Write(_pcm, 0, span.Length, WriteMode.NonBlocking);
#endif
    }

    public void Dispose()
    {
#if ANDROID
        try { _track?.Stop(); } catch { }
        _track?.Release();
#endif
    }
}
