using Microsoft.Win32;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Settings;

namespace ScreenFlow.App.Services;

/// <summary>(1.7.3) Liga e desliga o "abrir junto com o Windows" (o registro é quem manda: vale o que está lá).</summary>
public static class StartWithWindows
{
    private static string? ExePath => Environment.ProcessPath;

    /// <summary>Está ligado para esta cópia do ScreenFlow.</summary>
    public static bool IsEnabled()
    {
        if (AppServices.DemoMode || ExePath is not { } exe) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsStartup.RunKey);
            return WindowsStartup.PointsTo(key?.GetValue(WindowsStartup.ValueName) as string, exe);
        }
        catch (Exception exception)
        {
            Log.Warn($"Não deu para ler se o ScreenFlow abre com o Windows: {exception.Message}");
            return false;
        }
    }

    /// <summary>Liga ou desliga. Devolve o erro em uma frase, ou null se deu certo.</summary>
    public static string? Set(bool enabled)
    {
        if (AppServices.DemoMode) return null;
        if (ExePath is not { } exe) return "Não deu para achar o ScreenFlow.exe.";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(WindowsStartup.RunKey, writable: true);
            if (enabled) key.SetValue(WindowsStartup.ValueName, WindowsStartup.Command(exe), RegistryValueKind.String);
            else if (key.GetValue(WindowsStartup.ValueName) is not null) key.DeleteValue(WindowsStartup.ValueName, throwOnMissingValue: false);
            Log.Info(enabled ? "Abrir com o Windows: ligado." : "Abrir com o Windows: desligado.");
            return null;
        }
        catch (Exception exception)
        {
            Log.Warn($"Abrir com o Windows: {exception.Message}");
            return "O Windows não deixou mudar o início automático (" + exception.Message + ").";
        }
    }
}
