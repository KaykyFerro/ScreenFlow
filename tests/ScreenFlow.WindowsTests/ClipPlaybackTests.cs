using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Media;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>
/// (1.5.0) O controle de reprodução das mensagens de voz e das figurinhas com som: pausar, pular, velocidade (1, 1,5 e
/// 2x) e parar. Tudo sem placa de som: o <see cref="ClipPlayback"/> é só um leitor de amostras, e é ele que decide
/// onde o som está e quando acabou.
/// </summary>
public class ClipPlaybackTests
{
    private const int Rate = AudioProfile.SampleRate;

    /// <summary>Um tom de 440 Hz mono de <paramref name="seconds"/> segundos, nem muito baixo nem estourando.</summary>
    private static float[] Tone(double seconds, int channels = 1)
    {
        var frames = (int)(seconds * Rate);
        var samples = new float[frames * channels];
        for (var i = 0; i < frames; i++)
            for (var c = 0; c < channels; c++) samples[i * channels + c] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / Rate));
        return samples;
    }

    /// <summary>Lê tudo de uma vez, em blocos de 20 ms como a saída de som faz, e diz quantos quadros saíram.</summary>
    private static (float[] Output, int Frames) Drain(ClipPlayback clip, int maxFrames = Rate * 30)
    {
        var all = new List<float>();
        var block = new float[Rate / 50 * AudioProfile.Channels];
        while (all.Count / AudioProfile.Channels < maxFrames)
        {
            var read = clip.Read(block, 0, block.Length);
            if (read <= 0) break;
            all.AddRange(block.AsSpan(0, read).ToArray());
        }
        return (all.ToArray(), all.Count / AudioProfile.Channels);
    }

    [Fact]
    public void AMonoClipComesOutOnBothSidesAndEndsOnce()
    {
        var clip = new ClipPlayback(Tone(1), 1, 1, TimeSpan.Zero);
        var ended = 0;
        clip.Ended += _ => ended++;
        Assert.Equal(TimeSpan.FromSeconds(1), clip.Duration);

        var (output, frames) = Drain(clip);
        Assert.Equal(Rate, frames);
        for (var f = 0; f < frames; f += 97) Assert.Equal(output[f * 2], output[f * 2 + 1]);
        Assert.Contains(output, v => Math.Abs(v) > 0.4f);
        Assert.True(clip.IsFinished);
        Assert.Equal(0, clip.Read(new float[960], 0, 960));
        Assert.Equal(0, clip.Read(new float[960], 0, 960));
        Assert.Equal(1, ended);
    }

    [Fact]
    public void AStereoClipKeepsItsSamples()
    {
        var source = Tone(0.5, 2);
        var (output, frames) = Drain(new ClipPlayback(source, 2, 1, TimeSpan.Zero));
        Assert.Equal(source.Length / 2, frames);
        Assert.Equal(source, output);
    }

    [Fact]
    public void OnlyMonoAndStereoClipsAreAccepted()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipPlayback(new float[600], 3, 1, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipPlayback(new float[600], 0, 1, TimeSpan.Zero));
    }

    [Fact]
    public void PausedClipPlaysSilenceAndKeepsItsPlace()
    {
        var clip = new ClipPlayback(Tone(1), 1, 1, TimeSpan.Zero);
        var block = new float[960];
        Assert.Equal(960, clip.Read(block, 0, 960));
        var place = clip.Position;
        Assert.True(place > TimeSpan.Zero);

        clip.Paused = true;
        Array.Fill(block, 9f);
        // Pausado continua no mix (devolve silêncio) para o som voltar de onde parou sem reabrir nada.
        Assert.Equal(960, clip.Read(block, 0, 960));
        Assert.All(block, v => Assert.Equal(0f, v));
        Assert.Equal(place, clip.Position);
        Assert.False(clip.IsFinished);

        clip.Paused = false;
        clip.Read(block, 0, 960);
        Assert.True(clip.Position > place);
    }

    [Fact]
    public void SeekingJumpsAndComesBackWithoutAClick()
    {
        var clip = new ClipPlayback(Tone(4), 1, 1, TimeSpan.Zero);
        clip.Seek(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(3), clip.Position);

        var block = new float[960];
        clip.Read(block, 0, block.Length);
        // A volta é em rampa: o primeiro quadro depois do pulo é quase silêncio, não um degrau.
        Assert.True(Math.Abs(block[0]) < 0.05f, $"O primeiro quadro depois do pulo foi {block[0]}.");

        var (_, rest) = Drain(clip);
        Assert.InRange(rest, Rate - 960 / 2 - 50, Rate); // sobrou o último segundo, menos o que já foi lido

        clip.Seek(TimeSpan.FromSeconds(-5));
        Assert.Equal(TimeSpan.Zero, clip.Position);
        clip.Seek(TimeSpan.FromHours(1));
        Assert.True(clip.IsFinished);
    }

    [Fact]
    public void StartingInTheMiddleSkipsTheBeginning()
    {
        var clip = new ClipPlayback(Tone(2), 1, 1, TimeSpan.FromSeconds(1.5));
        Assert.Equal(TimeSpan.FromSeconds(1.5), clip.Position);
        var (_, frames) = Drain(clip);
        Assert.Equal(Rate / 2, frames);
        Assert.True(new ClipPlayback(Tone(1), 1, 1, TimeSpan.FromMinutes(5)).IsFinished);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [InlineData(0.5)]
    public void SpeedChangesHowLongItTakesButNotThePitch(double speed)
    {
        var clip = new ClipPlayback(Tone(3), 1, speed, TimeSpan.Zero);
        var (output, frames) = Drain(clip);
        var expected = 3 * Rate / speed;
        Assert.InRange(frames, expected * 0.9, expected * 1.1);

        // O tom continua o de 440 Hz: conta os cruzamentos por zero no meio do trecho (440 Hz = 880 por segundo).
        var start = frames / 4 * 2;
        var length = frames / 2;
        var crossings = 0;
        for (var f = 1; f < length; f++)
            if ((output[start + f * 2 - 2] < 0) != (output[start + f * 2] < 0)) crossings++;
        var hz = crossings / 2.0 / (length / (double)Rate);
        Assert.InRange(hz, 400, 480);
    }

    [Fact]
    public void ChangingTheSpeedWhilePlayingKeepsGoingAndOutOfRangeSpeedsAreCleaned()
    {
        var clip = new ClipPlayback(Tone(4), 1, 1, TimeSpan.Zero);
        var block = new float[1920];
        clip.Read(block, 0, block.Length);
        clip.Speed = 1.5;
        Assert.Equal(1.5, clip.Speed);
        Assert.True(clip.Read(block, 0, block.Length) > 0);

        clip.Speed = 50;
        Assert.InRange(clip.Speed, 0.5, 2.0);
        clip.Speed = 0;
        Assert.InRange(clip.Speed, 0.5, 2.0);
        clip.Speed = double.NaN;
        Assert.InRange(clip.Speed, 0.5, 2.0);
    }

    [Fact]
    public void StoppingEndsTheClipRightAwayAndTellsOnce()
    {
        var clip = new ClipPlayback(Tone(5), 1, 1, TimeSpan.Zero);
        var ended = 0;
        clip.Ended += _ => ended++;
        clip.Read(new float[960], 0, 960);
        clip.Stop();
        Assert.True(clip.IsFinished);
        Assert.Equal(0, clip.Read(new float[960], 0, 960));
        Assert.Equal(0, clip.Read(new float[960], 0, 960));
        Assert.Equal(1, ended);
    }

    [Fact]
    public void AnEmptyClipEndsAtOnce()
    {
        var clip = new ClipPlayback([], 1, 1, TimeSpan.Zero);
        var ended = 0;
        clip.Ended += _ => ended++;
        Assert.True(clip.IsFinished);
        Assert.Equal(0, clip.Read(new float[480], 0, 480));
        Assert.Equal(1, ended);
    }
}
