namespace ScreenFlow.Core.Control;

/// <summary>Executa no Windows os eventos que o <see cref="RemoteInputGate"/> deixou passar.</summary>
public interface IInputInjector
{
    void Inject(RemoteInputEvent e);
}

/// <summary>Um controle virtual de Xbox 360 no PC do host: os jogos o veem como um controle de verdade.</summary>
public interface IVirtualPad : IDisposable
{
    void Submit(GamepadState state);
}

/// <summary>Cria controles virtuais. Precisa do driver de gamepad virtual instalado no Windows.</summary>
public interface IVirtualPadFactory : IDisposable
{
    /// <summary>O driver (ViGEmBus) está instalado e responde.</summary>
    bool DriverAvailable { get; }

    /// <summary>Cria um controle novo (o jogo o vê chegar). Null se o driver não responde ou o limite foi atingido.</summary>
    IVirtualPad? Create();
}
