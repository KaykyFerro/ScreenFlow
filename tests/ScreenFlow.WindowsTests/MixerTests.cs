using NAudio.Wave;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Settings;
using ScreenFlow.Infrastructure.Media;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>
/// (1.5.0) O mixer de três volumes do ScreenFlow: voz (VOIP), transmissões e sons do app. A regra do pedido é que cada
/// volume mexa só no seu tipo de som e que o volume do Windows nunca seja tocado. Os barramentos são estáticos (valem
/// para o app todo), então estes testes rodam um de cada vez e devolvem tudo ao padrão no fim.
/// </summary>
[Collection("Mixer")]
public sealed class MixerTests : IDisposable
{
    public MixerTests() => AudioMixer.Apply(new AudioMixerSettings());

    public void Dispose() => AudioMixer.Apply(new AudioMixerSettings());

    /// <summary>Uma fonte que dá sempre o mesmo valor, para ver só o que o ganho faz.</summary>
    private sealed class Constant(float value, int channels = 2) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, value, offset, count);
            return count;
        }
    }

    private static float[] Read(ISampleProvider provider, int count)
    {
        var buffer = new float[count];
        var read = provider.Read(buffer, 0, count);
        Assert.Equal(count, read);
        return buffer;
    }

    // ───────────────────────── Os três volumes ─────────────────────────

    [Fact]
    public void TheDefaultsComeFromTheSettings()
    {
        var defaults = new AudioMixerSettings();
        Assert.Equal((100, false), (AudioMixer.Voip.Percent, AudioMixer.Voip.Muted));
        Assert.Equal((100, false), (AudioMixer.Streams.Percent, AudioMixer.Streams.Muted));
        Assert.Equal((defaults.AppSoundsPercent, false), (AudioMixer.AppSounds.Percent, AudioMixer.AppSounds.Muted));
        Assert.Equal(MixerCurve.Gain(defaults.AppSoundsPercent), AudioMixer.AppSounds.Gain);
        Assert.Equal(1f, AudioMixer.Voip.Gain);
        Assert.Same(AudioMixer.Voip, AudioMixer.Bus(AudioBusKind.Voip));
        Assert.Same(AudioMixer.Streams, AudioMixer.Bus(AudioBusKind.Streams));
        Assert.Same(AudioMixer.AppSounds, AudioMixer.Bus(AudioBusKind.AppSounds));
        Assert.Equal([AudioBusKind.Voip, AudioBusKind.Streams, AudioBusKind.AppSounds], new[] { AudioMixer.Voip.Kind, AudioMixer.Streams.Kind, AudioMixer.AppSounds.Kind });
    }

    [Fact]
    public void EachVolumeMovesOnlyItsOwnBus()
    {
        var changed = new List<AudioBusKind>();
        void Watch(AudioBus bus) => changed.Add(bus.Kind);
        AudioMixer.Voip.Changed += Watch;
        AudioMixer.Streams.Changed += Watch;
        AudioMixer.AppSounds.Changed += Watch;
        try
        {
            var streamsBefore = AudioMixer.Streams.Gain;
            var appBefore = AudioMixer.AppSounds.Gain;

            AudioMixer.Voip.Set(30, false);
            Assert.Equal([AudioBusKind.Voip], changed);
            Assert.Equal(MixerCurve.Gain(30), AudioMixer.Voip.Gain);
            Assert.Equal(streamsBefore, AudioMixer.Streams.Gain);
            Assert.Equal(appBefore, AudioMixer.AppSounds.Gain);

            AudioMixer.Streams.Set(60, true);
            Assert.Equal([AudioBusKind.Voip, AudioBusKind.Streams], changed);
            Assert.Equal(0f, AudioMixer.Streams.Gain);
            Assert.Equal(MixerCurve.Gain(30), AudioMixer.Voip.Gain);
            Assert.Equal(appBefore, AudioMixer.AppSounds.Gain);

            AudioMixer.AppSounds.Set(10, false);
            Assert.Equal(AudioBusKind.AppSounds, changed[^1]);
            Assert.Equal(MixerCurve.Gain(30), AudioMixer.Voip.Gain);
            Assert.Equal(0f, AudioMixer.Streams.Gain);
        }
        finally
        {
            AudioMixer.Voip.Changed -= Watch;
            AudioMixer.Streams.Changed -= Watch;
            AudioMixer.AppSounds.Changed -= Watch;
        }
    }

    [Fact]
    public void MutingKeepsThePercentAndUnmutingBringsItBack()
    {
        AudioMixer.Streams.Set(40, false);
        var audible = AudioMixer.Streams.Gain;
        Assert.True(audible is > 0f and < 1f);

        AudioMixer.Streams.Set(40, true);
        Assert.Equal(0f, AudioMixer.Streams.Gain);
        Assert.Equal(40, AudioMixer.Streams.Percent);
        Assert.True(AudioMixer.Streams.Muted);

        AudioMixer.Streams.Set(40, false);
        Assert.Equal(audible, AudioMixer.Streams.Gain);
        Assert.False(AudioMixer.Streams.Muted);
    }

    [Theory]
    [InlineData(-30, 0)]
    [InlineData(0, 0)]
    [InlineData(100, 100)]
    [InlineData(400, 100)]
    public void PercentIsKeptBetweenZeroAndOneHundred(int asked, int kept)
    {
        AudioMixer.Voip.Set(asked, false);
        Assert.Equal(kept, AudioMixer.Voip.Percent);
        Assert.Equal(kept == 0 ? 0f : 1f, AudioMixer.Voip.Gain);
    }

    [Fact]
    public void TheGainGrowsWithThePercentAndNeverPassesOne()
    {
        var previous = -1f;
        for (var percent = 0; percent <= 100; percent++)
        {
            AudioMixer.AppSounds.Set(percent, false);
            var gain = AudioMixer.AppSounds.Gain;
            Assert.InRange(gain, 0f, 1f);
            Assert.True(gain >= previous, $"O ganho caiu de {previous} para {gain} em {percent}%.");
            previous = gain;
        }
        Assert.Equal(1f, previous);
    }

    [Fact]
    public void SettingTheSameValueAgainDoesNotRaiseChanged()
    {
        AudioMixer.Voip.Set(55, false);
        var count = 0;
        void Watch(AudioBus _) => count++;
        AudioMixer.Voip.Changed += Watch;
        try
        {
            AudioMixer.Voip.Set(55, false);
            Assert.Equal(0, count);
            AudioMixer.Voip.Set(56, false);
            Assert.Equal(1, count);
        }
        finally { AudioMixer.Voip.Changed -= Watch; }
    }

    [Fact]
    public void ApplyingSettingsSetsAllThreeAndNullGoesBackToTheDefaults()
    {
        AudioMixer.Apply(new AudioMixerSettings { VoipPercent = 20, VoipMuted = true, StreamsPercent = 70, AppSoundsPercent = 35, AppSoundsMuted = true });
        Assert.Equal((20, true, 0f), (AudioMixer.Voip.Percent, AudioMixer.Voip.Muted, AudioMixer.Voip.Gain));
        Assert.Equal((70, false, MixerCurve.Gain(70)), (AudioMixer.Streams.Percent, AudioMixer.Streams.Muted, AudioMixer.Streams.Gain));
        Assert.Equal((35, true, 0f), (AudioMixer.AppSounds.Percent, AudioMixer.AppSounds.Muted, AudioMixer.AppSounds.Gain));

        AudioMixer.Apply(null);
        var defaults = new AudioMixerSettings();
        Assert.Equal((defaults.VoipPercent, defaults.VoipMuted), (AudioMixer.Voip.Percent, AudioMixer.Voip.Muted));
        Assert.Equal((defaults.StreamsPercent, defaults.StreamsMuted), (AudioMixer.Streams.Percent, AudioMixer.Streams.Muted));
        Assert.Equal((defaults.AppSoundsPercent, defaults.AppSoundsMuted), (AudioMixer.AppSounds.Percent, AudioMixer.AppSounds.Muted));
    }

    // ───────────────────────── O som passando pelos volumes ─────────────────────────

    [Fact]
    public void ThreeSoundsInOneOutputAreScaledByTheirOwnBusOnly()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var mix = new NAudio.Wave.SampleProviders.MixingSampleProvider(format) { ReadFully = true };
        mix.AddMixerInput(new GainSampleProvider(new Constant(0.1f), AudioMixer.Voip));
        mix.AddMixerInput(new GainSampleProvider(new Constant(0.2f), AudioMixer.Streams));
        mix.AddMixerInput(new GainSampleProvider(new Constant(0.4f), AudioMixer.AppSounds));

        AudioMixer.Apply(new AudioMixerSettings { AppSoundsPercent = 100 });
        // Uma leitura para o ganho de cada fonte chegar no valor (a rampa da primeira leitura é do valor de antes).
        Read(mix, 4800);
        Assert.All(Read(mix, 480), v => Assert.Equal(0.7f, v, 3));

        AudioMixer.Voip.Set(100, true);
        Read(mix, 4800);
        Assert.All(Read(mix, 480), v => Assert.Equal(0.6f, v, 3));

        AudioMixer.Streams.Set(50, false);
        AudioMixer.AppSounds.Set(100, false);
        Read(mix, 4800);
        Assert.All(Read(mix, 480), v => Assert.Equal(0.2f * MixerCurve.Gain(50) + 0.4f, v, 3));
    }

    [Fact]
    public void ChangingAVolumeIsARampAndNeverAStep()
    {
        AudioMixer.Streams.Set(100, false);
        var provider = new GainSampleProvider(new Constant(0.5f), AudioMixer.Streams);
        Read(provider, 960);
        AudioMixer.Streams.Set(0, false);
        var block = Read(provider, 960);

        // Do 0,5 ao silêncio dentro do mesmo bloco, sem pulo maior que o passo da rampa e sempre descendo.
        Assert.True(block[0] > 0.4f, $"O bloco começou em {block[0]}: o volume caiu de uma vez.");
        Assert.Equal(0f, block[^1], 4);
        for (var i = 2; i < block.Length; i += 2)
        {
            Assert.True(block[i] <= block[i - 2] + 1e-6f, $"O som subiu na rampa, no quadro {i / 2}.");
            Assert.True(block[i - 2] - block[i] < 0.01f, $"Degrau de {block[i - 2] - block[i]} no quadro {i / 2}: dá estalo.");
        }
        // O quadro tem os dois lados iguais (a rampa não desalinha o estéreo).
        for (var i = 0; i < block.Length; i += 2) Assert.Equal(block[i], block[i + 1]);
    }

    [Fact]
    public void TheLimiterKeepsManyLoudVoicesUnderTheCeilingAndLeavesQuietOnesAlone()
    {
        var quiet = new LimiterSampleProvider(new Constant(0.3f));
        Assert.All(Read(quiet, 9600), v => Assert.Equal(0.3f, v, 4));
        Assert.Equal(0, quiet.Engaged);

        // Cinco vozes de 0,6 juntas dão 3,0: muito além do 0 dBFS.
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var mix = new NAudio.Wave.SampleProviders.MixingSampleProvider(format) { ReadFully = true };
        for (var i = 0; i < 5; i++) mix.AddMixerInput(new Constant(0.6f));
        var loud = new LimiterSampleProvider(mix);
        var peak = 0f;
        for (var block = 0; block < 20; block++) peak = Math.Max(peak, Read(loud, 960).Max(Math.Abs));
        Assert.True(peak <= 0.971f, $"O pico chegou a {peak}: passou do teto do limitador.");
        Assert.True(loud.Engaged > 0);
    }

    // ───────────────────────── Sons do app ─────────────────────────

    [Fact]
    public void TheSharedAppSoundPlayerCanBeCreatedAndAClipWithoutASoundCardDoesNotThrow()
    {
        // Regressão da 1.5.0: com o campo estático do formato declarado depois, o ScreenFlow nem abria no Windows.
        Assert.NotNull(AppSoundPlayer.Shared);

        // Sem placa de som (o runner do CI), tocar devolve "não deu" em vez de lançar erro.
        using var player = new AppSoundPlayer();
        var exception = Record.Exception(() =>
        {
            player.Play(AppSound.Message);
            var clip = player.PlayClip(new float[4800], 1);
            clip?.Stop();
        });
        Assert.Null(exception);
        player.Dispose();
        Assert.Null(player.PlayClip(new float[480], 1));
    }
}
