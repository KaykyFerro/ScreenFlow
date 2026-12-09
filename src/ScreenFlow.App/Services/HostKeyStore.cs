using System.Windows;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Security;

namespace ScreenFlow.App.Services;

/// <summary>
/// (Segurança) As chaves de host fixadas (TOFU), guardadas nas configurações (<c>TrustedHostKeys</c>). O viewer chama de
/// fora da thread da interface: tudo passa pela thread da interface (a mesma que grava as configurações), e só grava
/// quando a chave muda ou uma vez por dia (não a cada conexão).
/// </summary>
public sealed class HostKeyStore : IHostKeyStore
{
    public byte[]? Find(string key) => OnUi(() => HostKeyPins.Find(AppServices.Settings.Current.TrustedHostKeys, key));

    public void Pin(string key, byte[] publicKey) => OnUi(() =>
    {
        var settings = AppServices.Settings.Current;
        settings.TrustedHostKeys ??= [];
        var known = HostKeyPins.Find(settings.TrustedHostKeys, key);
        var lastSeen = settings.TrustedHostKeys.TryGetValue(key, out var entry) ? entry?.LastSeen : null;
        // Mesma chave vista há pouco: nada a gravar.
        if (known is not null && known.AsSpan().SequenceEqual(publicKey) && lastSeen is { } seen && DateTimeOffset.UtcNow - seen < TimeSpan.FromDays(1)) return true;
        HostKeyPins.Pin(settings.TrustedHostKeys, key, publicKey, DateTimeOffset.UtcNow);
        try { AppServices.Settings.Save(); }
        catch (Exception exception) { Log.Warn($"Configurações não salvas (chave do host): {exception.Message}"); }
        return true;
    });

    private static T OnUi<T>(Func<T> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        return dispatcher is null || dispatcher.CheckAccess() ? action() : dispatcher.Invoke(action);
    }
}
