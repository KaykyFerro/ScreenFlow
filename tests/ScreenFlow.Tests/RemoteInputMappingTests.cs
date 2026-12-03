using ScreenFlow.Core.Control;
using ScreenFlow.Core.Protocol;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.6.3) As contas do controle remoto no lado de quem assiste e a tecla no lado de quem transmite.</summary>
public sealed class RemoteInputMappingTests
{
    [Fact]
    public void VideoPointCoversTheWholeVideoWhenItFillsThePlayer()
    {
        var view = new ScreenRect(100, 50, 1920, 1080);
        Assert.Equal(((ushort)0, (ushort)0), RemoteInputMapping.VideoPoint(100, 50, view, 1920, 1080));
        Assert.Equal(((ushort)65535, (ushort)65535), RemoteInputMapping.VideoPoint(100 + 1919, 50 + 1079, view, 1920, 1080));
        Assert.Null(RemoteInputMapping.VideoPoint(99, 50, view, 1920, 1080));
        Assert.Null(RemoteInputMapping.VideoPoint(100 + 1920, 50, view, 1920, 1080));
    }

    [Fact]
    public void VideoPointSkipsTheBlackBarsOfAWiderPlayer()
    {
        // Vídeo 4:3 num player 16:9: faixas pretas de 240 px dos lados.
        var view = new ScreenRect(0, 0, 1920, 1080);
        Assert.Null(RemoteInputMapping.VideoPoint(100, 500, view, 1440, 1080));
        Assert.Null(RemoteInputMapping.VideoPoint(1700, 500, view, 1440, 1080));
        Assert.Equal((ushort)0, RemoteInputMapping.VideoPoint(240, 500, view, 1440, 1080)!.Value.X);
        var center = RemoteInputMapping.VideoPoint(960, 540, view, 1440, 1080)!.Value;
        Assert.InRange(center.X, 32700, 32830);
        Assert.InRange(center.Y, 32700, 32830);
    }

    [Fact]
    public void VideoPointSkipsTheBlackBarsOfATallerPlayer()
    {
        // Vídeo 21:9 (2560x1080) num player 1280x1000: faixas em cima e embaixo.
        var view = new ScreenRect(-1280, 0, 1280, 1000);
        Assert.Null(RemoteInputMapping.VideoPoint(-640, 10, view, 2560, 1080));
        Assert.NotNull(RemoteInputMapping.VideoPoint(-640, 500, view, 2560, 1080));
    }

    [Fact]
    public void VideoPointWithoutVideoSizeUsesThePlayerAndRejectsEmptyPlayers()
    {
        Assert.Equal(((ushort)0, (ushort)0), RemoteInputMapping.VideoPoint(10, 10, new ScreenRect(10, 10, 200, 100), 0, 0));
        Assert.Null(RemoteInputMapping.VideoPoint(10, 10, new ScreenRect(10, 10, 0, 100), 1920, 1080));
    }

    [Fact]
    public void ViewerPointLandsOnTheSamePlaceOfTheHostArea()
    {
        // Quem assiste clica a 25% x 75% do vídeo; no host a área transmitida é o segundo monitor (à esquerda do principal).
        var view = new ScreenRect(0, 0, 1280, 720);
        var point = RemoteInputMapping.VideoPoint(320, 540, view, 2560, 1440)!.Value;
        var host = new RemoteInputArea(new ScreenRect(-2560, 0, 2560, 1440), new ScreenRect(-2560, 0, 4480, 1440));
        var at = host.Map(point.X, point.Y)!.Value;
        var pixel = host.ToPixels(at.X, at.Y);
        Assert.InRange(pixel.X, -2560 + 640 - 2, -2560 + 640 + 2);
        Assert.InRange(pixel.Y, 1080 - 2, 1080 + 2);
    }

    [Theory]
    [InlineData(0x41, 0x1Eu, false, true, 0x1E, false)]      // A: código de varredura
    [InlineData(0x25, 0xE04Bu, false, true, 0x4B, true)]     // seta para a esquerda: estendida
    [InlineData(0xA3, 0xE01Du, false, true, 0x1D, true)]     // Ctrl da direita
    [InlineData(0x0D, 0x1Cu, true, true, 0x1C, true)]        // Enter do teclado numérico (estendida pelo teclado de quem assiste)
    [InlineData(0x90, 0x45u, true, true, 0x45, true)]        // Num Lock
    [InlineData(0x13, 0xE11Du, false, false, 0x13, false)]   // Pause: pelo código virtual (o 0x1D sozinho seria o Ctrl)
    [InlineData(0xAD, 0u, true, false, 0xAD, true)]          // sem código de varredura: pelo código virtual
    public void KeyPlanUsesTheScanCodeWithTheRightExtendedFlag(ushort vk, uint scanEx, bool extended, bool useScan, ushort code, bool expectedExtended)
    {
        var plan = RemoteInputMapping.KeyPlan(vk, scanEx, extended);
        Assert.Equal((useScan, code, expectedExtended), plan);
    }

    [Fact]
    public void GamepadSamplerSendsOnlyChangesAndReleasesWhenThePadIsGone()
    {
        var sampler = new GamepadSampler();
        var pressed = new GamepadState(0x1000, 0, 0, 0, 0, 0, 0);
        Assert.Null(sampler.Next(null));
        Assert.Null(sampler.Next(GamepadState.Neutral));
        Assert.Equal(pressed, sampler.Next(pressed));
        Assert.Null(sampler.Next(pressed));
        // O controle desligou com o A apertado: vai o controle parado, uma vez só.
        Assert.Equal(GamepadState.Neutral, sampler.Next(null));
        Assert.Null(sampler.Next(null));
        Assert.Equal(pressed, sampler.Next(pressed));
        sampler.Reset();
        Assert.Equal(pressed, sampler.Next(pressed));
    }

    [Fact]
    public void RefusalNoteRoundTrips()
    {
        var frame = ControlFraming.Serialize(new ControlGrantMessage(0, ControlGrantMessage.NoteNotAllowed));
        var back = Assert.IsType<ControlGrantMessage>(ControlFraming.Deserialize(frame.AsSpan(4)));
        Assert.Equal(0, back.Scope);
        Assert.Equal("not-allowed", back.Note);
        Assert.Equal("no-gamepad-driver", ControlGrantMessage.NoteNoGamepadDriver);
    }
}
