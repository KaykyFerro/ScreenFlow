using ScreenFlow.Core.Media;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// Regressões da investigação da 1.5.0: o fim de um trecho tocado (mensagem de voz, figurinha) e a contagem dos quadros
/// de áudio que recomeça (voz de quem volta, festa de música que o host recomeça).
/// </summary>
public class PlaybackEndAndSequenceTests
{
    private const int Rate = 48_000;

    /// <summary>Lê como o mixer do NAudio: pede <paramref name="request"/> amostras e para quando vem menos.</summary>
    private static (int Reads, int Ended, int Total) DrainLikeMixer(ClipReader reader, int request, int maxReads = 100_000)
    {
        var buffer = new float[request];
        int reads = 0, ended = 0, total = 0;
        while (reads < maxReads)
        {
            reads++;
            var produced = reader.Read(buffer, out var end);
            total += produced;
            if (end) ended++;
            if (produced < request) break; // o mixer tira do mix e não lê mais
        }
        return (reads, ended, total);
    }

    [Theory]
    [InlineData(1, 1.0)]
    [InlineData(1, 1.5)]
    [InlineData(1, 2.0)]
    [InlineData(2, 1.0)]
    [InlineData(2, 0.5)]
    public void EndIsSignaledOnTheReadWhereTheClipRunsOut(int channels, double speed)
    {
        // 1,013 s: não fecha com o tamanho das leituras (o caso de quase toda mensagem de voz).
        var frames = Rate + 623;
        var samples = new float[frames * channels];
        for (var i = 0; i < samples.Length; i++) samples[i] = 0.1f * MathF.Sin(i * 0.05f);
        var reader = new ClipReader(samples, channels, Rate, speed, TimeSpan.Zero);

        var (_, ended, _) = DrainLikeMixer(reader, 960);

        Assert.Equal(1, ended);
        Assert.True(reader.IsFinished);
    }

    [Fact]
    public void ClipThatFillsTheLastReadExactlyEndsOnTheNextRead()
    {
        var samples = new float[960 * 4]; // mono: 4 leituras de 480 quadros estéreo (960 amostras)
        var reader = new ClipReader(samples, 1, Rate, 1, TimeSpan.Zero);

        var (reads, ended, total) = DrainLikeMixer(reader, 960);

        Assert.Equal(1, ended);
        Assert.Equal(9, reads);
        Assert.Equal(960 * 8, total);
    }

    [Fact]
    public void WholeClipIsPlayedAtNormalSpeed()
    {
        var frames = 12_345;
        var reader = new ClipReader(new float[frames], 1, Rate, 1, TimeSpan.Zero);

        var (_, _, total) = DrainLikeMixer(reader, 960);

        Assert.Equal(frames * ClipReader.Channels, total);
    }

    [Fact]
    public void AClipThatStartsAtTheEndIsFinishedAtOnceAndStillReportsTheEndOnce()
    {
        var reader = new ClipReader(new float[2000], 1, Rate, 1, TimeSpan.FromMinutes(5));
        Assert.True(reader.IsFinished);
        Assert.Equal(0, reader.Read(new float[480], out var ended));
        Assert.True(ended);
        Assert.Equal(0, reader.Read(new float[480], out ended));
        Assert.False(ended);
        Assert.True(new ClipReader([], 1, Rate, 1, TimeSpan.Zero).IsFinished);
    }

    [Fact]
    public void PausedClipKeepsTheMixFedAndDoesNotEnd()
    {
        var reader = new ClipReader(new float[2000], 1, Rate, 1, TimeSpan.Zero) { Paused = true };
        var buffer = new float[960];

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(960, reader.Read(buffer, out var ended));
            Assert.False(ended);
        }
        Assert.False(reader.IsFinished);
    }

    [Fact]
    public void StopEndsOnceEvenWhilePaused()
    {
        var reader = new ClipReader(new float[48_000], 1, Rate, 1, TimeSpan.Zero) { Paused = true };
        var buffer = new float[960];
        reader.Stop();

        Assert.Equal(0, reader.Read(buffer, out var first));
        Assert.True(first);
        Assert.Equal(0, reader.Read(buffer, out var second));
        Assert.False(second);
    }

    [Fact]
    public void OddRequestMidClipIsNotMistakenForTheEnd()
    {
        var reader = new ClipReader(new float[48_000], 1, Rate, 1, TimeSpan.Zero);
        var buffer = new float[961];

        Assert.Equal(961, reader.Read(buffer, out var ended));
        Assert.False(ended);
    }

    [Fact]
    public void FirstFrameAndNextFramePlay()
    {
        Assert.Equal(AudioFrameAction.Play, AudioSequence.Classify(null, 1234, hasPrevious: true));
        Assert.Equal(AudioFrameAction.Play, AudioSequence.Classify(10, 11, hasPrevious: true));
        Assert.Equal(AudioFrameAction.Play, AudioSequence.Classify(10, 40, hasPrevious: true)); // perda grande
    }

    [Fact]
    public void SingleLossIsRecoveredFromTheCopy()
    {
        Assert.Equal(AudioFrameAction.RecoverPrevious, AudioSequence.Classify(10, 12, hasPrevious: true));
        Assert.Equal(AudioFrameAction.Play, AudioSequence.Classify(10, 12, hasPrevious: false));
    }

    [Fact]
    public void DuplicatesAndSlightlyLateFramesAreDropped()
    {
        Assert.Equal(AudioFrameAction.Drop, AudioSequence.Classify(10, 10, hasPrevious: true));
        Assert.Equal(AudioFrameAction.Drop, AudioSequence.Classify(10, 9, hasPrevious: true));
        Assert.Equal(AudioFrameAction.Drop, AudioSequence.Classify(100, 100 - AudioSequence.ReorderWindow, hasPrevious: true));
    }

    [Fact]
    public void CountingFromZeroAgainRestartsInsteadOfGoingMute()
    {
        // Falou 5 minutos (15 000 quadros), saiu e voltou sem este PC ver a saída: a contagem nova começa do zero.
        Assert.Equal(AudioFrameAction.Restart, AudioSequence.Classify(15_000, 0, hasPrevious: false));
        Assert.Equal(AudioFrameAction.Restart, AudioSequence.Classify(15_000, 3, hasPrevious: true));
    }

    [Fact]
    public void WrapAroundIsStillForward()
    {
        Assert.Equal(AudioFrameAction.Play, AudioSequence.Classify(uint.MaxValue, 0, hasPrevious: true));
        Assert.Equal(AudioFrameAction.RecoverPrevious, AudioSequence.Classify(uint.MaxValue, 1, hasPrevious: true));
    }
}
