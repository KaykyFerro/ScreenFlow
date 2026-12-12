using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Security;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.Android;

/// <summary>
/// Tela única: endereço do PC, porta, PIN e nome; "Assistir" abre a transmissão em tela cheia (deitado). O vídeo vai do
/// MediaCodec direto para a SurfaceView. Voltar fecha a transmissão.
/// </summary>
[Activity(Name = "com.morfy3d.screenflow.MainActivity", Label = "ScreenFlow", MainLauncher = true, Exported = true, Icon = "@mipmap/ic_launcher", Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity, ISurfaceHolderCallback
{
    private const string Prefs = "screenflow";
    private LinearLayout _form = null!;
    private FrameLayout _player = null!;
    private EditText _host = null!, _port = null!, _pin = null!, _name = null!;
    private TextView _status = null!, _overlay = null!;
    private ViewerSession? _session;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var prefs = GetSharedPreferences(Prefs, global::Android.Content.FileCreationMode.Private)!;
        var root = new FrameLayout(this);

        _form = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _form.SetPadding(48, 96, 48, 48);
        _form.AddView(new TextView(this) { Text = "ScreenFlow", TextSize = 28 });
        _form.AddView(new TextView(this) { Text = "Assistir à transmissão de um PC (mesma rede, Radmin, Tailscale ou rede privada)." });
        _host = Field("IP do PC (ex.: 26.12.34.56)", prefs.GetString("host", ""), global::Android.Text.InputTypes.ClassText);
        _port = Field("Porta", prefs.GetString("port", "47801"), global::Android.Text.InputTypes.ClassNumber);
        _pin = Field("PIN (se o PC pedir)", "", global::Android.Text.InputTypes.ClassNumber);
        _name = Field("Seu nome", prefs.GetString("name", Build.Model ?? "Celular"), global::Android.Text.InputTypes.ClassText);
        var watch = new Button(this) { Text = "Assistir" };
        watch.Click += (_, _) => Connect();
        _form.AddView(watch);
        _status = new TextView(this);
        _form.AddView(_status);

        _player = new FrameLayout(this) { Visibility = ViewStates.Gone };
        _player.SetBackgroundColor(global::Android.Graphics.Color.Black);
        var surface = new SurfaceView(this);
        surface.Holder!.AddCallback(this);
        _player.AddView(surface, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, GravityFlags.Center));
        _overlay = new TextView(this) { TextSize = 12 };
        _overlay.SetTextColor(global::Android.Graphics.Color.White);
        _overlay.SetShadowLayer(4, 0, 0, global::Android.Graphics.Color.Black);
        _player.AddView(_overlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top | GravityFlags.Left));

        root.AddView(_form);
        root.AddView(_player);
        SetContentView(root);
    }

    private EditText Field(string hint, string? value, global::Android.Text.InputTypes type)
    {
        var field = new EditText(this) { Hint = hint, Text = value, InputType = type };
        field.SetSingleLine(true);
        _form.AddView(field);
        return field;
    }

    private void Connect()
    {
        var host = _host.Text?.Trim() ?? "";
        if (host.Length == 0) { _status.Text = "Digite o IP do PC."; return; }
        var port = int.TryParse(_port.Text, out var p) && p is > 0 and < 65536 ? p : 47801;
        GetSharedPreferences(Prefs, global::Android.Content.FileCreationMode.Private)!.Edit()!
            .PutString("host", host)!.PutString("port", port.ToString())!.PutString("name", _name.Text)!.Apply();

        var size = Resources!.DisplayMetrics!;
        var options = new ViewerOptions(host, port, string.IsNullOrWhiteSpace(_name.Text) ? "Celular" : _name.Text!.Trim(),
            string.IsNullOrWhiteSpace(_pin.Text) ? null : _pin.Text!.Trim(), 1f, VideoDecoder.Supported(),
            Math.Max(size.WidthPixels, size.HeightPixels), Math.Min(size.WidthPixels, size.HeightPixels), 60);
        var session = new ViewerSession(options)
        {
            PinProvider = _ => Ask("PIN do PC", "O PC pediu um PIN.", numeric: true),
            HostIdentityProvider = check => Confirm(check),
            HostKeys = new PrefsHostKeys(GetSharedPreferences("hostkeys", global::Android.Content.FileCreationMode.Private)!),
        };
        session.StateChanged += (state, message) => RunOnUiThread(() =>
        {
            _overlay.Text = $"{state}: {message}";
            _status.Text = message;
            if (state is ConnectionState.Error or ConnectionState.Closed) ShowForm();
        });
        session.StatisticsUpdated += stats => RunOnUiThread(() => _overlay.Text = $"{stats.Fps:0} fps · {stats.LatencyMs:0} ms");
        _session = session;
        RequestedOrientation = ScreenOrientation.SensorLandscape;
        Window!.AddFlags(WindowManagerFlags.KeepScreenOn | WindowManagerFlags.Fullscreen);
        _form.Visibility = ViewStates.Gone;
        _player.Visibility = ViewStates.Visible;
        session.Start();
    }

    private void ShowForm()
    {
        var session = _session;
        _session = null;
        if (session is not null) _ = session.DisposeAsync().AsTask();
        RequestedOrientation = ScreenOrientation.Unspecified;
        Window!.ClearFlags(WindowManagerFlags.KeepScreenOn | WindowManagerFlags.Fullscreen);
        _player.Visibility = ViewStates.Gone;
        _form.Visibility = ViewStates.Visible;
    }

    public override void OnBackPressed()
    {
        if (_session is not null) ShowForm();
        else base.OnBackPressed();
    }

    protected override void OnDestroy()
    {
        if (_session is not null) _ = _session.DisposeAsync().AsTask();
        base.OnDestroy();
    }

    /// <summary>Mesma regra do PC: host conhecido entra; chave diferente ou host antigo só com a confirmação da pessoa.</summary>
    private Task<bool> Confirm(HostIdentityCheck check)
    {
        if (check.Decision is HostTrustDecision.Match or HostTrustDecision.New) return Task.FromResult(true);
        var result = new TaskCompletionSource<bool>();
        RunOnUiThread(() => new AlertDialog.Builder(this)
            .SetTitle("Identidade do PC")!
            .SetMessage($"{check.HostName} ({check.Address})\nImpressão digital: {check.Fingerprint ?? "não informada"}\nAnterior: {check.PreviousFingerprint ?? "—"}\n\nConectar mesmo assim?")!
            .SetPositiveButton("Conectar", (_, _) => result.TrySetResult(true))!
            .SetNegativeButton("Cancelar", (_, _) => result.TrySetResult(false))!
            .SetOnCancelListener(new CancelListener(() => result.TrySetResult(false)))!
            .Show());
        return result.Task;
    }

    private Task<string?> Ask(string title, string message, bool numeric)
    {
        var result = new TaskCompletionSource<string?>();
        RunOnUiThread(() =>
        {
            var input = new EditText(this) { InputType = numeric ? global::Android.Text.InputTypes.ClassNumber : global::Android.Text.InputTypes.ClassText };
            new AlertDialog.Builder(this).SetTitle(title)!.SetMessage(message)!.SetView(input)!
                .SetPositiveButton("OK", (_, _) => result.TrySetResult(input.Text))!
                .SetNegativeButton("Cancelar", (_, _) => result.TrySetResult(null))!
                .SetOnCancelListener(new CancelListener(() => result.TrySetResult(null)))!
                .Show();
        });
        return result.Task;
    }

    public void SurfaceCreated(ISurfaceHolder holder) => VideoOutput.Surface = holder.Surface;
    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height) { }
    public void SurfaceDestroyed(ISurfaceHolder holder) => VideoOutput.Surface = null;

    /// <summary>Chaves dos PCs já vistos (como no PC): uma chave que muda depois exige confirmação.</summary>
    private sealed class PrefsHostKeys(global::Android.Content.ISharedPreferences prefs) : IHostKeyStore
    {
        public byte[]? Find(string key) => prefs.GetString(key, null) is { Length: > 0 } text ? Convert.FromBase64String(text) : null;
        public void Pin(string key, byte[] publicKey) => prefs.Edit()!.PutString(key, Convert.ToBase64String(publicKey))!.Apply();
    }

    private sealed class CancelListener(Action action) : Java.Lang.Object, global::Android.Content.IDialogInterfaceOnCancelListener
    {
        public void OnCancel(global::Android.Content.IDialogInterface? dialog) => action();
    }
}
