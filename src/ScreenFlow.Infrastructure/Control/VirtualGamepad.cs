using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;
using ScreenFlow.Core.Control;
using ScreenFlow.Core.Diagnostics;

namespace ScreenFlow.Infrastructure.Control;

/// <summary>
/// Controle virtual pelo ViGEmBus. O ViGEmBus é o driver mais usado (Steam Input, DS4Windows, Sunshine) mas foi aposentado
/// pelo autor em 2023: continua funcionando, sem atualizações. A escolha fica atrás de <see cref="IVirtualPadFactory"/>
/// para trocar de driver sem mexer no resto.
/// </summary>
public sealed class ViGEmGamepadFactory : IVirtualPadFactory
{
    /// <summary>Limite de controles virtuais ao mesmo tempo (o Xbox 360 tem 4 posições).</summary>
    public const int MaxPads = 4;

    private readonly object _gate = new();
    private ViGEmClient? _client;
    private int _count;

    public bool DriverAvailable
    {
        get
        {
            lock (_gate) return Client() is not null;
        }
    }

    private ViGEmClient? Client()
    {
        if (_client is not null) return _client;
        try { _client = new ViGEmClient(); }
        catch (Exception exception)
        {
            Log.Info($"Driver de controle virtual (ViGEmBus) indisponível: {exception.Message}");
        }
        return _client;
    }

    public IVirtualPad? Create()
    {
        lock (_gate)
        {
            if (_count >= MaxPads || Client() is not { } client) return null;
            try
            {
                var pad = client.CreateXbox360Controller();
                pad.AutoSubmitReport = false;
                pad.Connect();
                _count++;
                return new Pad(this, pad);
            }
            catch (Exception exception)
            {
                Log.Warn($"Não foi possível criar o controle virtual: {exception.Message}");
                return null;
            }
        }
    }

    private void Released() { lock (_gate) _count = Math.Max(0, _count - 1); }

    public void Dispose()
    {
        lock (_gate) { _client?.Dispose(); _client = null; }
    }

    private sealed class Pad(ViGEmGamepadFactory owner, IXbox360Controller pad) : IVirtualPad
    {
        private bool _disposed;
        private readonly object _gate = new();

        public void Submit(GamepadState s)
        {
            lock (_gate)
            {
                if (_disposed) return;
                pad.SetButtonsFull(s.Buttons);
                pad.SetSliderValue(Xbox360Slider.LeftTrigger, s.LeftTrigger);
                pad.SetSliderValue(Xbox360Slider.RightTrigger, s.RightTrigger);
                pad.SetAxisValue(Xbox360Axis.LeftThumbX, s.LeftX);
                pad.SetAxisValue(Xbox360Axis.LeftThumbY, s.LeftY);
                pad.SetAxisValue(Xbox360Axis.RightThumbX, s.RightX);
                pad.SetAxisValue(Xbox360Axis.RightThumbY, s.RightY);
                pad.SubmitReport();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                try { pad.Disconnect(); } catch { }
                (pad as IDisposable)?.Dispose();
            }
            owner.Released();
        }
    }
}
