using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Notifications;
using Windows.UI.Notifications;

namespace ScreenFlow.App.Services;

/// <summary>
/// (1.8.0) Notificação nativa do Windows (a da central de ações) para quando a janela está em segundo plano, minimizada
/// ou na bandeja. Usa o ToastNotificationManager do próprio TFM (sem pacote) com o AppUserModelID do app
/// (<see cref="AppInfo.AppUserModelId"/>), o mesmo do atalho que o instalador cria no Menu Iniciar. O clique chega pelo
/// evento <c>Activated</c> enquanto o app está rodando. Qualquer falha (sem atalho, política do Windows, foco assistido)
/// devolve false e quem chamou cai para o balão da bandeja, sem perder o aviso.
/// </summary>
public static class NativeToast
{
    private const int KeepAlive = 24;
    private static readonly List<ToastNotification> Live = [];
    private static bool _disabled;

    /// <summary>O clique numa notificação nativa (id do aviso). Vem de uma thread do sistema.</summary>
    public static event Action<string>? Clicked;

    /// <summary>Liga o processo ao AppUserModelID. Chamar uma vez, no começo do app, antes de abrir janela.</summary>
    public static void RegisterProcess()
    {
        try
        {
            var result = SetCurrentProcessExplicitAppUserModelID(AppInfo.AppUserModelId);
            if (result != 0) Log.Warn($"AppUserModelID não definido (0x{result:X8}).");
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or COMException)
        {
            Log.Warn($"AppUserModelID não definido: {exception.Message}");
        }
    }

    /// <summary>
    /// Mostra a notificação. <paramref name="onFailed"/> roda se o Windows recusar depois de aceitar (o aviso nunca se perde).
    /// Devolve false quando nem deu para tentar.
    /// </summary>
    public static bool TryShow(NotificationRecord record, Action? onFailed = null)
    {
        if (_disabled) return false;
        try
        {
            var notifier = ToastNotificationManager.CreateToastNotifier(AppInfo.AppUserModelId);
            if (notifier.Setting != NotificationSetting.Enabled)
            {
                Log.Info($"Notificações do Windows desligadas para o ScreenFlow ({notifier.Setting}): usando o balão da bandeja.");
                return false;
            }
            var xml = new global::Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml(BuildXml(record));
            var toast = new ToastNotification(xml)
            {
                Tag = Hash(record.Id),
                Group = "screenflow",
                ExpirationTime = DateTimeOffset.Now.AddHours(record.Critical ? 1 : 12),
            };
            var id = record.Id;
            toast.Activated += (_, _) => Clicked?.Invoke(id);
            toast.Failed += (_, args) =>
            {
                Log.Warn($"A notificação do Windows falhou (0x{args.ErrorCode?.HResult:X8}): usando o balão da bandeja.");
                onFailed?.Invoke();
            };
            toast.Dismissed += (sender, _) => { lock (Live) Live.Remove(sender); };
            lock (Live)
            {
                Live.Add(toast); // sem uma referência o coletor pode soltar os eventos antes do clique
                if (Live.Count > KeepAlive) Live.RemoveAt(0);
            }
            notifier.Show(toast);
            return true;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or UnauthorizedAccessException or TypeLoadException or PlatformNotSupportedException)
        {
            Log.Warn($"Notificação do Windows indisponível: {exception.Message}");
            if (exception is TypeLoadException or PlatformNotSupportedException) _disabled = true;
            return false;
        }
    }

    /// <summary>Tira da central de ações do Windows a notificação desse aviso (ele foi lido no app).</summary>
    public static void Withdraw(string id)
    {
        if (_disabled) return;
        try { ToastNotificationManager.History.Remove(Hash(id), "screenflow", AppInfo.AppUserModelId); }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or UnauthorizedAccessException) { Log.Debug($"Notificação não retirada: {exception.Message}"); }
    }

    /// <summary>O XML do toast. O som é sempre o do app (<c>AppSoundPlayer</c>), então o do Windows vai mudo.</summary>
    internal static string BuildXml(NotificationRecord record)
    {
        var text = new StringBuilder();
        text.Append("<toast launch=\"").Append(SecurityElement.Escape(record.Id)).Append('"');
        if (record.Critical) text.Append(" duration=\"long\"");
        text.Append("><visual><binding template=\"ToastGeneric\">");
        text.Append("<text>").Append(SecurityElement.Escape(record.Title)).Append("</text>");
        // (Revisão 1.8.0) O Windows guarda as notificações num banco próprio, em claro, fora da pasta cifrada do ScreenFlow:
        // o texto de uma conversa privada não vai para lá (a prévia continua no pop-up dentro do app e na central cifrada).
        var body = record.Kind == NotificationKind.DirectMessage ? "Mensagem direta nova. Abra o ScreenFlow para ler." : record.Body;
        if (body.Length > 0) text.Append("<text>").Append(SecurityElement.Escape(body)).Append("</text>");
        if (record.Count > 1) text.Append("<text placement=\"attribution\">").Append(record.Count).Append(" notificações</text>");
        text.Append("</binding></visual><audio silent=\"true\"/></toast>");
        return text.ToString();
    }

    private static string Hash(string id) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(id)))[..32];

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);
}
