using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ScreenFlow.Core;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Protocol;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Server;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ScreenFlow.Infrastructure.Media;
using ScreenFlow.Infrastructure.Room;
using ScreenFlow.Infrastructure.Session;

namespace ScreenFlow.App.Services;

/// <summary>
/// ScreenFlow.exe --autoteste: abre uma festa de música de verdade no 127.0.0.1 (com um tom de teste no lugar do som do
/// PC), conecta um viewer nela e confere se o áudio chega e é decodificado. Depois abre duas salas da rede no mesmo PC
/// e confere presença, chat e voz entre elas. Depois (1.4.1) faz o mesmo pelo servidor ScreenFlow: um servidor dentro do
/// app, a festa publicada nele e um viewer assistindo por ele, e duas salas conversando pelo servidor. Depois (1.5.0)
/// confere os servidores por rede do Radmin (isolamento entre redes na mesma porta), as mensagens de voz e as figurinhas.
/// Por fim, se o PC tiver saída de som, confere a separação do som do PC por app. Usa portas próprias (47900 a 47905 e
/// 47910 a 47929).
/// </summary>
public static partial class SelfTest
{
    private const int MediaPort = 47900, ControlPort = 47901, DiscoveryPort = 47902;
    private const int RoomPortA = 47910, RoomPortB = 47911, RoomPortC = 47912;
    private const int ServerHostMediaPort = 47903, ServerHostControlPort = 47904, ServerHostDiscoveryPort = 47905;
    private const int ServerRoomA = 47913, ServerRoomB = 47914;
    private const int SpaceHubA = 47915, SpaceHubB = 47916;
    private const int VoiceNoteRoomA = 47917, VoiceNoteRoomB = 47918;
    private const int StickerRoomA = 47923, StickerRoomB = 47924;
    private const int ServerControlPort = 47920, ServerMediaPort = 47921, ServerRoomPort = 47922;

    /// <summary>(Segurança) A chave dos hosts do autoteste: o Challenge vai assinado, como no app ("host-auth-v1").</summary>
    private static readonly Core.Room.SpaceSigner HostIdentity = Core.Room.SpaceSigner.Create();

    public static async Task<(bool Ok, string Report)> RunAsync()
    {
        var report = new StringBuilder();
        var clock = Stopwatch.StartNew();
        void Line(string text) => report.AppendLine($"[{clock.Elapsed.TotalSeconds,5:0.0}s] {text}");
        Line($"{AppInfo.Name} {AppInfo.DisplayVersion}: autoteste da festa de música no 127.0.0.1");

        var hostOptions = PartyOptions(256);

        var ok = false;
        HostSession? host = null;
        ViewerSession? viewer = null;
        try
        {
            host = new HostSession(hostOptions) { Identity = HostIdentity };
            host.StatusChanged += message => Line($"host: {message}");
            await Task.Run(host.Start);
            Line("Host no ar.");

            viewer = new ViewerSession(new ViewerOptions("127.0.0.1", ControlPort, "Autoteste viewer", null, 0.8f, [], 1280, 720, 60, AudioOutput: false));
            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ViewerStatistics? last = null;
            viewer.StateChanged += (state, message) =>
            {
                Line($"viewer: {state} · {message}");
                if (state == ConnectionState.Connected) connected.TrySetResult(true);
                if (state is ConnectionState.Error or ConnectionState.Closed) connected.TrySetResult(false);
            };
            viewer.StatisticsUpdated += stats => last = stats;
            viewer.Start();

            if (!await connected.Task.WaitAsync(TimeSpan.FromSeconds(15)).ContinueWith(t => t.IsCompletedSuccessfully && t.Result))
            {
                Line("FALHOU: o viewer não conectou em 15 segundos.");
                return (false, report.ToString());
            }

            // Espera o áudio chegar e ser decodificado (o medidor do viewer só anda com áudio decodificado).
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
                if (viewer.AudioMeter is { Updates: > 20, Level: > 0.01f } && last is { AudioKbps: > 0 }) break;
            }
            var meter = viewer.AudioMeter;
            Line($"Viewer: modo {viewer.Config?.Mode}, {last?.AudioKbps ?? 0:0} kbps recebidos, buffer {last?.AudioBufferMs ?? 0:0} ms, " +
                 $"medidor {meter?.Updates ?? 0} blocos, nível {meter?.Level ?? 0:0.00}, perda {last?.LossRate ?? 0:P1}.");
            var viewers = host.Viewers.Count(v => v.State == ViewerState.Streaming);
            Line($"Host: {viewers} pessoa(s) ouvindo, {host.AudioDescription}.");

            ok = viewer.Config?.Mode == StreamMode.AudioOnly && meter is { Updates: > 20, Level: > 0.01f } && last is { AudioKbps: > 0 } && viewers == 1;
            Line(ok ? "PASSOU: o som saiu do host, atravessou a rede local e foi decodificado no viewer." : "FALHOU: o áudio não chegou ao viewer.");
            // (Segurança) O host provou quem é antes do PIN, com a chave dele ("host-auth-v1").
            var identityOk = viewer.HostFingerprint == Core.Room.SpaceSigner.Fingerprint(HostIdentity.PublicKey);
            Line(identityOk ? $"PASSOU: o host provou quem é (chave {viewer.HostFingerprint})." : "FALHOU: o viewer não conferiu a chave do host.");
            ok &= identityOk;
            ok &= await RemoteControlTestAsync(host, viewer, Line);
            ok &= await PcControlTestAsync(host, viewer, Line);
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste falhou", exception);
            Line($"FALHOU com erro: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (viewer is not null) await viewer.DisposeAsync();
            if (host is not null) await host.DisposeAsync();
            Line("Festa encerrada.");
        }

        var followOk = await FollowHostTestAsync(Line);
        var selfViewOk = await SelfViewTestAsync(Line);
        var roomOk = await RoomTestAsync(Line);
        var serverOk = await ServerTestAsync(Line);
        var spacesOk = await SpacesTestAsync(Line);
        var voiceNoteOk = await VoiceNoteTestAsync(Line);
        var stickerOk = await StickerTestAsync(Line);
        var governanceOk = await GovernanceTestAsync(Line);
        var chatOk = await ChatTestAsync(Line);
        var soundOk = await PcSoundTestAsync(Line);
        var privateNetworkOk = await PrivateNetworkTestAsync(Line);
        var networkServiceOk = await PrivateNetworkServiceTestAsync(Line);
        var cropOk = CaptureCropTest(Line);
        var mouseOk = SendInputMouseTest(Line);
        // Janela e atalho (COM) precisam da thread da interface.
        var taskbarOk = System.Windows.Application.Current?.Dispatcher is { } ui ? ui.Invoke(() => TaskbarIconTest(Line)) : TaskbarIconTest(Line);
        var all = ok && followOk && selfViewOk && roomOk && serverOk && spacesOk && voiceNoteOk && stickerOk && governanceOk && chatOk && soundOk && privateNetworkOk && networkServiceOk && cropOk && mouseOk && taskbarOk;
        Line(all ? "PASSOU: tudo certo." : "FALHOU: veja as linhas acima.");
        return (all, report.ToString());
    }

    /// <summary>
    /// (1.7.3) O ícone da barra de tarefas na cor do tema: a janela recebe o ícone (WM_SETICON), o .ico do tema abre no
    /// Windows com os 8 tamanhos, e um atalho que abre o ScreenFlow passa a usar esse .ico.
    /// </summary>
    private static bool TaskbarIconTest(Action<string> line)
    {
        var folder = Path.Combine(Path.GetTempPath(), "screenflow-autoteste-icone-" + Guid.NewGuid().ToString("N")[..8]);
        System.Windows.Window? window = null;
        try
        {
            window = new System.Windows.Window { Width = 120, Height = 80, ShowInTaskbar = false, WindowStyle = System.Windows.WindowStyle.None, Left = -4000, Top = -4000, ShowActivated = false };
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            TaskbarIcon.ApplyToWindow(window);
            var windowIcon = TaskbarIcon.WindowIcon(hwnd);

            var ico = TaskbarIcon.WriteThemeIco(folder);
            int frames;
            using (var stream = File.OpenRead(ico))
                frames = new System.Windows.Media.Imaging.IconBitmapDecoder(stream, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.Count;

            var shortcut = Path.Combine(folder, "ScreenFlow.lnk");
            var exe = Environment.ProcessPath!;
            TaskbarIcon.CreateShortcut(shortcut, exe);
            var points = TaskbarIcon.PointsTo(shortcut, exe);
            TaskbarIcon.SetIcon(shortcut, ico);
            var iconOf = TaskbarIcon.IconOf(shortcut);
            var ok = windowIcon != 0 && frames == 8 && points && string.Equals(iconOf, ico, StringComparison.OrdinalIgnoreCase);
            line(ok
                ? $"Ícone da barra de tarefas: OK (janela com ícone, .ico com {frames} tamanhos, atalho usando {Path.GetFileName(ico)})."
                : $"Ícone da barra de tarefas: FALHOU (ícone da janela {(windowIcon != 0 ? "sim" : "não")}, {frames} tamanhos, atalho aponta para o app: {points}, ícone do atalho: {iconOf ?? "nenhum"}).");
            return ok;
        }
        catch (Exception exception)
        {
            line($"Ícone da barra de tarefas: FALHOU ({exception.GetType().Name}: {exception.Message}).");
            return false;
        }
        finally
        {
            window?.Close();
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    /// <summary>Uma festa de música no 127.0.0.1 com um tom de teste no lugar do som do PC.</summary>
    private static HostOptions PartyOptions(int musicKbps) => new(
        "Autoteste", IPAddress.Loopback, IPAddress.Loopback, MediaPort, ControlPort, DiscoveryPort,
        null, false, 4,
        new CaptureTarget(CaptureKind.Monitor, string.Empty, "Festa de música", 0, 0, 0), null, Resolution.P720, 30, 0,
        null, null, [],
        true, 160, false, 10, 0,
        StreamMode.AudioOnly, musicKbps, profile => new ToneAudioSource(profile));

    /// <summary>
    /// (1.5.0) Quem assiste segue o host na troca de modo: a festa se despede avisando a troca, outra começa nas mesmas
    /// portas e o mesmo player (a mesma sessão, sem sair e entrar) entra sozinho nela.
    /// </summary>
    private static async Task<bool> FollowHostTestAsync(Action<string> line)
    {
        HostSession? host = null;
        ViewerSession? viewer = null;
        try
        {
            host = new HostSession(PartyOptions(128)) { Identity = HostIdentity };
            await Task.Run(host.Start);
            viewer = new ViewerSession(new ViewerOptions("127.0.0.1", ControlPort, "Autoteste viewer", null, 0.8f, [], 1280, 720, 60, AudioOutput: false));
            var connections = 0;
            var waited = false;
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = viewer;
            session.StateChanged += (state, message) =>
            {
                if (state == ConnectionState.Connected)
                {
                    if (Interlocked.Increment(ref connections) == 1) first.TrySetResult();
                    else back.TrySetResult();
                }
                if (state == ConnectionState.Reconnecting && session.WaitingForHost)
                {
                    if (!waited) line($"viewer esperando: {message}");
                    waited = true;
                }
                if (state is ConnectionState.Error or ConnectionState.Closed)
                {
                    line($"viewer: {state} · {message}");
                    first.TrySetResult();
                    back.TrySetResult();
                }
            };
            viewer.Start();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (connections != 1)
            {
                line("FALHOU: o viewer não entrou na primeira festa.");
                return false;
            }
            host.Farewell = new ByeMessage("Autoteste trocando de modo.", ByeMessage.Switching, ByeMessage.SwitchResumeSeconds, StreamMode.AudioOnly);
            await host.DisposeAsync();
            host = null;
            await Task.Delay(800);
            host = new HostSession(PartyOptions(256)) { Identity = HostIdentity };
            await Task.Run(host.Start);
            await back.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var ok = connections >= 2 && waited && viewer.State == ConnectionState.Connected;
            line(ok
                ? "PASSOU: na troca de modo o player esperou e entrou sozinho na transmissão nova (sem sair e entrar)."
                : $"FALHOU: o player não seguiu a troca (conexões {connections}, esperou {waited}, estado {viewer.State}).");
            return ok;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste da troca de modo falhou", exception);
            line($"FALHOU (troca de modo) com erro: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            if (viewer is not null) await viewer.DisposeAsync();
            if (host is not null) await host.DisposeAsync();
        }
    }

    /// <summary>
    /// (1.7.2) Ver a própria transmissão: com PIN e aprovação ligados, quem tem a chave do host (do mesmo PC) entra direto e
    /// não conta como alguém assistindo; com uma chave errada, o PIN continua sendo pedido.
    /// </summary>
    private static async Task<bool> SelfViewTestAsync(Action<string> line)
    {
        HostSession? host = null;
        ViewerSession? self = null;
        ViewerSession? stranger = null;
        try
        {
            host = new HostSession(PartyOptions(128) with { Pin = "4821", ApproveEachViewer = true })
            {
                ApprovalHandler = (_, _) => Task.FromResult(false),
                Identity = HostIdentity,
            };
            await Task.Run(host.Start);
            async Task<(ConnectionState State, string Message)> ConnectAsync(ViewerSession viewer)
            {
                var done = new TaskCompletionSource<(ConnectionState, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
                viewer.StateChanged += (state, message) =>
                {
                    if (state is ConnectionState.Connected or ConnectionState.Error or ConnectionState.Closed) done.TrySetResult((state, message));
                };
                viewer.Start();
                return await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }

            self = new ViewerSession(new ViewerOptions("127.0.0.1", ControlPort, "Autoteste (eu)", null, 0.8f, [], 1280, 720, 60, AudioOutput: false,
                SelfViewToken: host.SelfViewToken));
            var (state, message) = await ConnectAsync(self);
            await Task.Delay(300);
            var selfOk = state == ConnectionState.Connected && host.WatchingCount == 0 && host.Viewers.Count == 0;
            line(selfOk
                ? "PASSOU: quem transmite vê a própria tela sem PIN nem aprovação, e não conta como alguém assistindo."
                : $"FALHOU: ver a própria tela ({state} · {message}; assistindo {host.WatchingCount}, lista {host.Viewers.Count}).");

            // (1.7.6) Ver a própria tela não oferece controle remoto: o clique cairia no próprio vídeo, que mostra a própria tela.
            var selfNoControl = !self.ControlAvailable && self.IsSelfView && !await self.RequestControlAsync(wantsGamepad: false);
            line(selfNoControl
                ? "PASSOU: ver a própria tela não oferece controle remoto."
                : "FALHOU: ver a própria tela ainda oferece controle remoto (o ponteiro ficaria preso no próprio vídeo).");

            stranger = new ViewerSession(new ViewerOptions("127.0.0.1", ControlPort, "Autoteste (outro)", null, 0.8f, [], 1280, 720, 60, AudioOutput: false,
                SelfViewToken: "00112233445566778899AABBCCDDEEFF"));
            var (otherState, otherMessage) = await ConnectAsync(stranger);
            var strangerOk = otherState != ConnectionState.Connected;
            line(strangerOk
                ? $"PASSOU: com a chave errada o PIN continua valendo ({otherMessage})."
                : "FALHOU: uma chave errada entrou sem PIN.");
            return selfOk && strangerOk && selfNoControl;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste de ver a própria tela falhou", exception);
            line($"FALHOU (ver a própria tela) com erro: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            if (stranger is not null) await stranger.DisposeAsync();
            if (self is not null) await self.DisposeAsync();
            if (host is not null) await host.DisposeAsync();
        }
    }

    /// <summary>
    /// Região e áreas tapadas (1.4.0), na GPU de verdade: uma imagem branca passa pelo corte com uma máscara e a saída é
    /// lida de volta. O pedaço tapado tem que sair preto e o resto branco, no tamanho da região. Sem placa de vídeo, usa o Direct3D de software (WARP).
    /// </summary>
    private static bool CaptureCropTest(Action<string> line)
    {
        ScreenFlow.Infrastructure.Capture.GpuDevice gpu;
        try { gpu = ScreenFlow.Infrastructure.Capture.GpuDevice.Create(); }
        catch (Exception hardware)
        {
            // Sem placa de vídeo (o CI, por exemplo): o mesmo teste no Direct3D de software do Windows.
            try { gpu = ScreenFlow.Infrastructure.Capture.GpuDevice.CreateSoftware(); }
            catch (Exception software)
            {
                line($"Corte da captura: pulado, sem Direct3D 11 ({hardware.Message}; {software.Message}).");
                return true;
            }
        }
        using (gpu)
        {
            try
            {
                const int W = 640, H = 360;
                // Região: a metade da direita; máscara: o quarto de cima à direita da tela (vira a metade de cima da região).
                var area = new CaptureArea(Region: new RelativeRect(0.5, 0, 0.5, 1), Masks: [new RelativeRect(0.75, 0, 0.25, 0.5)]);
                using var crop = new ScreenFlow.Infrastructure.Capture.CaptureCrop(gpu, area, W, H);
                const Vortice.DXGI.Format Bgra = Vortice.DXGI.Format.B8G8R8A8_UNorm;
                var bind = Vortice.Direct3D11.BindFlags.RenderTarget | Vortice.Direct3D11.BindFlags.ShaderResource;
                using var source = gpu.CreateTexture(W, H, Bgra, bind);
                using (var view = gpu.Device.CreateRenderTargetView(source))
                    gpu.Context.ClearRenderTargetView(view, new Vortice.Mathematics.Color4(1, 1, 1, 1));
                using var target = gpu.CreateTexture(crop.Width, crop.Height, Bgra, bind);
                crop.Copy(source, target);
                using var staging = gpu.CreateTexture(crop.Width, crop.Height, Bgra, Vortice.Direct3D11.BindFlags.None,
                    Vortice.Direct3D11.ResourceUsage.Staging, Vortice.Direct3D11.CpuAccessFlags.Read);
                gpu.Context.CopyResource(staging, target);
                var map = gpu.Context.Map(staging, 0, Vortice.Direct3D11.MapMode.Read);
                byte Pixel(int x, int y)
                {
                    unsafe { return ((byte*)map.DataPointer)[y * map.RowPitch + x * 4 + 1]; } // canal verde
                }
                var masked = Pixel(crop.Width * 3 / 4, crop.Height / 4);
                var visible = Pixel(crop.Width / 4, crop.Height * 3 / 4);
                var visibleTop = Pixel(crop.Width / 8, crop.Height / 4);
                gpu.Context.Unmap(staging, 0);
                var ok = crop.Width == W / 2 && crop.Height == H && masked < 10 && visible > 245 && visibleTop > 245;
                line(ok
                    ? $"PASSOU: corte da captura na GPU ({gpu.AdapterName}): saída {crop.Width}x{crop.Height}, a área tapada saiu preta e o resto intacto."
                    : $"FALHOU: corte da captura: saída {crop.Width}x{crop.Height}, tapado {masked}, visível {visible}/{visibleTop}.");
                return ok;
            }
            catch (Exception exception)
            {
                Log.Error("Autoteste do corte da captura", exception);
                line($"FALHOU: corte da captura com erro: {exception.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Controles de quem assiste (1.2.0): o host publica o que deixa fazer, a música e os apps do som; o viewer recebe,
    /// pede para pular e para tirar um app, e o host recebe só os pedidos que valem (um ponto fora da música é recusado).
    /// </summary>
    private static async Task<bool> RemoteControlTestAsync(HostSession host, ViewerSession viewer, Action<string> line)
    {
        var received = new System.Collections.Concurrent.ConcurrentQueue<ControlMessage>();
        host.RemoteRequested += request => received.Enqueue(request.Message);
        host.PublishRemoteState(new RemoteStateMessage(false, true, true, [], [], [], string.Empty, 0, true));
        host.PublishMedia(new MediaStateMessage("Autoteste", "Tom de teste", "ScreenFlow", true, 10, 120, true, true, true, true));
        host.PublishAudioApps(new AudioAppsMessage([new RemoteAudioApp("spotify.exe", "Spotify", false, true)]));

        var arrived = await WaitAsync(() => viewer.RemoteAvailable && viewer.RemoteState.CanControlMedia && viewer.Media.Title == "Tom de teste"
                                            && viewer.AudioApps.Apps.Length == 1, 5);
        line($"Viewer: controles {(viewer.RemoteAvailable ? "disponíveis" : "indisponíveis")}, tocando \"{viewer.Media.Title}\" em {viewer.MediaPosition:0} s, " +
             $"{viewer.AudioApps.Apps.Length} app(s) na lista do som.");
        if (!arrived)
        {
            line("FALHOU: o estado dos controles não chegou ao viewer.");
            return false;
        }

        var sent = await viewer.SendMediaCommandAsync(MediaCommandMessage.Next)
                   & await viewer.SendMediaCommandAsync(MediaCommandMessage.Seek, 999)
                   & await viewer.RequestAudioAppsAsync(["spotify.exe"]);
        // A qualidade não é oferecida na festa de música: o viewer nem manda.
        var qualityBlocked = !await viewer.RequestQualityAsync("1080p", 60, true);
        var got = await WaitAsync(() => received.Count >= 2, 5);
        await Task.Delay(300);
        var messages = received.ToArray();
        var next = messages.OfType<MediaCommandMessage>().Count(m => m.Command == MediaCommandMessage.Next);
        var seeks = messages.OfType<MediaCommandMessage>().Count(m => m.Command == MediaCommandMessage.Seek);
        var apps = messages.OfType<AudioAppsRequestMessage>().FirstOrDefault();
        line($"Host: {messages.Length} pedido(s) aceito(s): pular {next}, ponto fora da música {seeks}, apps {(apps is null ? "nenhum" : string.Join(", ", apps.Excluded))}.");
        var ok = sent && qualityBlocked && got && next == 1 && seeks == 0 && apps?.Excluded.SequenceEqual(["spotify.exe"]) == true && messages.Length == 2;
        line(ok ? "PASSOU: os controles de quem assiste foram e voltaram, e o pedido inválido foi recusado." : "FALHOU: os pedidos de quem assiste não chegaram como deviam.");
        return ok;
    }

    /// <summary>
    /// Dois PCs de mentira (duas salas em portas diferentes) se acham, trocam uma mensagem, passam a foto do perfil e uma
    /// imagem do chat de um para o outro e conversam por voz.
    /// </summary>
    private static async Task<bool> RoomTestAsync(Action<string> line)
    {
        line("Sala da rede: dois PCs de mentira no 127.0.0.1.");
        // Arquivos de A: a foto do perfil (40 KB) e uma imagem do chat (1 MB, umas 870 partes).
        var avatar = RandomNumberGenerator.GetBytes(40 * 1024);
        var picture = RandomNumberGenerator.GetBytes(1024 * 1024);
        var filesA = new Dictionary<string, byte[]> { [RoomBlob.IdOf(avatar)] = avatar, [RoomBlob.IdOf(picture)] = picture };
        var filesB = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        var a = new NetworkRoom(Guid.NewGuid(), RoomPortA, new RoomLocalState("Autoteste A", Avatar: new RoomBlobRef(RoomBlob.IdOf(avatar), avatar.Length)))
        {
            BroadcastTargets = () => [],
            OutputEnabled = false,
            BlobSource = id => filesA.GetValueOrDefault(id),
            HasBlob = filesA.ContainsKey,
        };
        var b = new NetworkRoom(Guid.NewGuid(), RoomPortB, new RoomLocalState("Autoteste B"))
        {
            BroadcastTargets = () => [],
            OutputEnabled = false,
            BlobSource = id => filesB.GetValueOrDefault(id),
            HasBlob = filesB.ContainsKey,
        };
        b.BlobReceived += (id, data) => filesB[id] = data;
        try
        {
            a.Start();
            b.Start();
            if (!a.IsRunning || !b.IsRunning)
            {
                line($"FALHOU: a sala não abriu ({a.Error ?? b.Error}).");
                return false;
            }
            a.AddManualPeer(IPAddress.Loopback, RoomPortB);
            b.AddManualPeer(IPAddress.Loopback, RoomPortA);
            if (!await WaitAsync(() => a.Peers.Count == 1 && b.Peers.Count == 1, 8))
            {
                line("FALHOU: as duas salas não se encontraram em 8 segundos.");
                return false;
            }
            line($"Presença: A vê \"{a.Peers[0].Presence.Name}\" e B vê \"{b.Peers[0].Presence.Name}\".");

            // (1.7.0) O status e a atividade de A chegam em B pela presença (e o status Invisível esconde a atividade).
            a.UpdateLocal(a.Local with { Status = UserStatus.DoNotDisturb, Activity = "Jogo do autoteste" });
            var statusOk = await WaitAsync(() => b.Peers.FirstOrDefault(p => p.Id == a.SelfId)?.Presence is { Status: UserStatus.DoNotDisturb, Activity: "Jogo do autoteste" }, 8);
            line(statusOk ? "Status: B viu A em \"Não perturbar\" usando \"Jogo do autoteste\"." : "FALHOU: o status de A não chegou em B.");
            if (!statusOk) return false;
            a.UpdateLocal(a.Local with { Status = UserStatus.Invisible });
            var hiddenOk = await WaitAsync(() => b.Peers.FirstOrDefault(p => p.Id == a.SelfId)?.Presence is { Status: UserStatus.Invisible, Activity: null }, 8);
            line(hiddenOk ? "Status: invisível, B vê A sem atividade." : "FALHOU: o status Invisível de A não chegou em B (ou vazou a atividade).");
            if (!hiddenOk) return false;
            a.UpdateLocal(a.Local with { Status = UserStatus.Available, Activity = null });

            var received = new TaskCompletionSource<RoomChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.MessageReceived += message =>
            {
                if (message.AuthorId == a.SelfId) received.TrySetResult(message);
            };
            const string text = "Olá do autoteste! Acentos e emoji: ação, pão, 🎮";
            a.SendChat(text);
            var chatOk = await Task.WhenAny(received.Task, Task.Delay(5000)) == received.Task && received.Task.Result.Text == text;
            line(chatOk ? $"Chat: B recebeu \"{received.Task.Result.Text}\" de {received.Task.Result.AuthorName}." : "FALHOU: a mensagem do chat não chegou.");

            // A foto do perfil vem sozinha (está na presença de A); a imagem, quando a mensagem com ela chega.
            var started = Stopwatch.StartNew();
            var avatarOk = await WaitAsync(() => filesB.TryGetValue(RoomBlob.IdOf(avatar), out var got) && got.AsSpan().SequenceEqual(avatar), 10);
            line(avatarOk ? $"Foto do perfil: B baixou a de A ({avatar.Length / 1024} KB) em {started.ElapsedMilliseconds} ms." : "FALHOU: a foto do perfil de A não chegou em B.");
            started.Restart();
            a.SendChat("Imagem do autoteste", new ChatImage(RoomBlob.IdOf(picture), picture.Length, 1600, 900));
            var pictureOk = await WaitAsync(() => filesB.TryGetValue(RoomBlob.IdOf(picture), out var got) && got.AsSpan().SequenceEqual(picture), 20);
            line(pictureOk ? $"Imagem do chat: B baixou {picture.Length / 1024} KB em {started.ElapsedMilliseconds} ms, com o hash conferido." : "FALHOU: a imagem do chat não chegou em B.");

            // (1.5.0) A fala com um microfone bem baixo (−37 dBFS, como muitos microfones no Windows): o ganho automático
            // de A precisa levar a voz para perto de −20 dBFS em B, que é o que corrige a "voz baixa" das versões antigas.
            a.JoinVoice(new ToneVoiceInput(amplitude: 0.02));
            b.JoinVoice(new ToneVoiceInput());
            var voiceOk = await WaitAsync(() => a.Voice?.FramesDecoded > 50 && b.Voice?.FramesDecoded > 50, 10);
            line($"Voz: A mandou {a.Voice?.FramesSent ?? 0} quadros e tocou {a.Voice?.FramesDecoded ?? 0}; " +
                 $"B mandou {b.Voice?.FramesSent ?? 0} e tocou {b.Voice?.FramesDecoded ?? 0} (recuperados pela cópia: {(a.Voice?.FramesRecovered ?? 0) + (b.Voice?.FramesRecovered ?? 0)}).");
            var levelOk = await WaitAsync(() => b.Voice?.HeardLevelDb is >= -26 and <= -14, 10);
            line(levelOk
                ? $"Volume da voz: A falou baixo (−37 dBFS) e chegou em B a {b.Voice?.HeardLevelDb:0.0} dBFS (alvo −20; o ganho automático de A subiu {a.Voice?.AutoGainDb:+0.0;-0.0} dB)."
                : $"FALHOU: a voz baixa de A chegou em B a {b.Voice?.HeardLevelDb?.ToString("0.0") ?? "?"} dBFS (o alvo é perto de −20).");
            voiceOk &= levelOk;
            var peerInVoice = a.Peers.FirstOrDefault()?.Presence.InVoice == true && b.Peers.FirstOrDefault()?.Presence.InVoice == true;
            if (!peerInVoice) line("FALHOU: um não viu o outro entrar na voz.");
            if (!voiceOk) line("FALHOU: a voz não chegou dos dois lados.");

            var channelsOk = await ChannelsTestAsync(a, b, line);
            var privateOk = await PrivateRoomTestAsync(a, b, line);

            await a.LeaveVoiceAsync();
            var leftOk = await WaitAsync(() => b.Peers.FirstOrDefault()?.Presence.InAnyVoice == false, 4);
            if (!leftOk) line("FALHOU: B não viu A sair da voz.");

            var ok = chatOk && avatarOk && pictureOk && voiceOk && peerInVoice && channelsOk && privateOk && leftOk;
            line(ok ? "PASSOU: presença, chat, fotos, imagens, voz, canais e sala privada funcionam entre dois PCs." : "FALHOU: a sala da rede não funcionou como deveria.");
            return ok;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste da sala falhou", exception);
            line($"FALHOU com erro na sala: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
            line("Salas fechadas.");
        }
    }

    /// <summary>
    /// Canais (1.3.0), com A e B na voz Geral: A cria um canal de texto e um de voz, manda uma mensagem no de texto e muda
    /// de canal de voz; B vê os canais, recebe a mensagem no canal certo, vê A mudar e, indo atrás, volta a ouvir A.
    /// </summary>
    private static async Task<bool> ChannelsTestAsync(NetworkRoom a, NetworkRoom b, Action<string> line)
    {
        a.CreatedChannels = [new RoomChannel(RoomChannelKind.Text, "autoteste"), new RoomChannel(RoomChannelKind.Voice, "Autoteste")];
        var listedOk = await WaitAsync(() => b.Peers.FirstOrDefault()?.Presence.CreatedChannels.Count == 2, 6);
        if (!listedOk) line("FALHOU: B não viu os canais que A criou.");

        var inChannel = new TaskCompletionSource<RoomChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.MessageReceived += message =>
        {
            if (message.AuthorId == a.SelfId && !message.InDefaultChannel) inChannel.TrySetResult(message);
        };
        a.SendChat("Mensagem no canal do autoteste", channel: "autoteste");
        var textOk = await Task.WhenAny(inChannel.Task, Task.Delay(5000)) == inChannel.Task && inChannel.Task.Result.ChannelName == "autoteste";
        if (!textOk) line("FALHOU: a mensagem do #autoteste não chegou no canal certo.");

        a.MoveVoice("Autoteste");
        var movedOk = await WaitAsync(() => b.Peers.FirstOrDefault()?.Presence.CurrentVoiceChannel == "Autoteste", 6);
        if (!movedOk) line("FALHOU: B não viu A mudar para o canal de voz Autoteste.");
        b.MoveVoice("Autoteste");
        var heard = b.Voice?.FramesDecoded ?? 0;
        var voiceOk = await WaitAsync(() => (b.Voice?.FramesDecoded ?? 0) > heard + 50 && b.Peers.FirstOrDefault()?.Presence.InVoiceChannel("Autoteste") == true, 10);
        if (!voiceOk) line("FALHOU: a voz não chegou no canal de voz novo.");

        var ok = listedOk && textOk && movedOk && voiceOk;
        if (ok) line($"Canais: B viu os 2 canais de A, a mensagem chegou no #autoteste e B ouviu A no canal Autoteste ({(b.Voice?.FramesDecoded ?? 0) - heard} quadros).");
        return ok;
    }

    /// <summary>
    /// Sala privada (1.4.0), com A e B na voz: A cria a sala e os dois entram com o convite. Um terceiro PC (C), sem o
    /// convite, não vê ninguém; o chat e a voz continuam entre A e B, cifrados. A troca a chave e B passa para a nova
    /// sozinho; depois A remove B, que fica de fora.
    /// </summary>
    private static async Task<bool> PrivateRoomTestAsync(NetworkRoom a, NetworkRoom b, Action<string> line)
    {
        var invite = RoomInvite.Create(a.SelfId);
        if (!RoomInvite.TryParse(invite.ToCode(), out var parsed))
        {
            line("FALHOU: o código do convite não abriu.");
            return false;
        }
        a.UsePrivateRoom(invite);
        b.UsePrivateRoom(parsed);
        var c = new NetworkRoom(Guid.NewGuid(), RoomPortC, new RoomLocalState("Autoteste C (sem convite)")) { BroadcastTargets = () => [], OutputEnabled = false };
        try
        {
            c.Start();
            c.AddManualPeer(IPAddress.Loopback, RoomPortA);
            a.AddManualPeer(IPAddress.Loopback, RoomPortC);
            var stillTogether = await WaitAsync(() => a.Peers.Any(p => p.Id == b.SelfId) && b.Peers.Any(p => p.Id == a.SelfId) && b.Peers[0].Presence.ExchangeKey is not null, 8);
            await Task.Delay(3000);
            var outsiderBlind = c.Peers.Count == 0 && a.Peers.All(p => p.Id != c.SelfId);
            if (!stillTogether) line("FALHOU: A e B não se viram na sala privada.");
            if (!outsiderBlind) line($"FALHOU: quem não tem o convite viu a sala (C vê {c.Peers.Count}).");

            var received = new TaskCompletionSource<RoomChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.MessageReceived += message =>
            {
                if (message.AuthorId == a.SelfId && message.Text == "Mensagem cifrada") received.TrySetResult(message);
            };
            a.SendChat("Mensagem cifrada");
            var chatOk = await Task.WhenAny(received.Task, Task.Delay(5000)) == received.Task;
            if (!chatOk) line("FALHOU: o chat não chegou na sala privada.");
            var heard = b.Voice?.FramesDecoded ?? 0;
            var voiceOk = await WaitAsync(() => (b.Voice?.FramesDecoded ?? 0) > heard + 30, 8);
            if (!voiceOk) line("FALHOU: a voz não chegou na sala privada.");

            var rotated = a.RotateKey([]);
            var rekeyOk = rotated is not null && await WaitAsync(() => b.Keys.Epoch == rotated.Epoch, 10);
            if (!rekeyOk) line("FALHOU: B não recebeu a chave nova do dono.");
            var afterRekey = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.MessageReceived += message =>
            {
                if (message.AuthorId == a.SelfId && message.Text == "Depois da troca") afterRekey.TrySetResult(true);
            };
            a.SendChat("Depois da troca");
            var afterOk = await Task.WhenAny(afterRekey.Task, Task.Delay(5000)) == afterRekey.Task;
            if (!afterOk) line("FALHOU: o chat não chegou depois da troca de chave.");

            var removed = a.RotateKey([b.SelfId]);
            await Task.Delay(3000);
            var removedOk = removed is not null && b.Keys.Epoch != removed.Epoch && a.Peers.All(p => p.Id != b.SelfId);
            if (!removedOk) line("FALHOU: B continuou na sala depois de removido.");

            var ok = stillTogether && outsiderBlind && chatOk && voiceOk && rekeyOk && afterOk && removedOk;
            if (ok) line($"Sala privada: C (sem convite) não viu ninguém, chat e voz cifrados chegaram, B passou para a chave {rotated!.Epoch} sozinho e, removido, ficou de fora.");
            return ok;
        }
        finally
        {
            await c.DisposeAsync();
            a.SetBlocked(b.SelfId, false);
            a.UsePrivateRoom(null);
            b.UsePrivateRoom(null);
            await WaitAsync(() => a.Peers.Any(p => p.Id == b.SelfId) && b.Peers.Any(p => p.Id == a.SelfId), 6);
        }
    }

    // Tons do teste do som do PC: o do ScreenFlow e os dois que o CI deixa tocando fora dele (veja windows-build.yml).
    private const double OwnHz = 1000, MutedHz = 440, KeptHz = 700;
    private const string MutedExe = "powershell.exe";
    private const string KeptExe = "pwsh.exe";

    /// <summary>
    /// Som do PC separado por app, no áudio de verdade do Windows (no CI, numa placa de som virtual). O ScreenFlow toca
    /// 1000 Hz; o CI deixa tocando 440 Hz no powershell.exe e 700 Hz no pwsh.exe. Confere que a captura normal ouve tudo,
    /// que a "sem o ScreenFlow" não ouve os 1000 Hz e que a mistura sem o powershell.exe não ouve nem 1000 nem 440 Hz, mas
    /// ouve os 700 Hz. Sem saída de som, o teste é pulado.
    /// </summary>
    private static async Task<bool> PcSoundTestAsync(Action<string> line)
    {
        line("Som do PC separado por app.");
        if (!ProcessLoopbackCapture.Supported)
        {
            line("Pulado: este Windows não separa o som por app (precisa do 10 versão 2004 ou mais novo).");
            return true;
        }
        if (!HasSpeakers())
        {
            line("Pulado: este PC não tem saída de som.");
            return true;
        }

        WasapiOut? tone = null;
        AppAudioMixer? mixer = null;
        AppAudioMixer? only = null;
        var recorders = new List<Recorder>();
        try
        {
            await Task.Run(() =>
            {
                tone = new WasapiOut(AudioClientShareMode.Shared, true, 40);
                tone.Init(new SignalGenerator(48_000, 2) { Frequency = OwnHz, Gain = 0.2, Type = SignalGeneratorType.Sin });
                tone.Play();
            });
            await Task.Delay(400);
            await Task.Run(() =>
            {
                recorders.Add(new Recorder("todo o som", new WasapiLoopbackCapture()));
                recorders.Add(new Recorder("sem o ScreenFlow", ProcessLoopbackCapture.ExcludingProcess(Environment.ProcessId)));
                mixer = AppAudioMixer.Open([MutedExe]);
                recorders.Add(new Recorder($"sem o {MutedExe}", mixer));
                only = AppAudioMixer.OpenOnly([KeptExe]);
                recorders.Add(new Recorder($"só o {KeptExe}", only));
                foreach (var recorder in recorders) recorder.Start();
            });
            await Task.Delay(1500); // o misturador acha os apps e enche as filas
            foreach (var recorder in recorders) recorder.Measure();
            await Task.Delay(1200);
            foreach (var recorder in recorders) recorder.Stop();

            foreach (var recorder in recorders)
                line($"{recorder.Name}: {recorder.Seconds:0.0} s, {OwnHz:0} Hz {recorder.Level(OwnHz):0.000}, {MutedHz:0} Hz {recorder.Level(MutedHz):0.000}, " +
                     $"{KeptHz:0} Hz {recorder.Level(KeptHz):0.000}");
            line($"Mistura capturando: {(mixer!.CapturedApps.Count == 0 ? "nenhum app" : string.Join(", ", mixer.CapturedApps))}.");
            line($"Só um app capturando: {(only!.CapturedApps.Count == 0 ? "nenhum app" : string.Join(", ", only.CapturedApps))}.");

            var (all, withoutUs, withoutApp, onlyApp) = (recorders[0], recorders[1], recorders[2], recorders[3]);
            var reference = all.Level(OwnHz);
            if (reference < 0.05)
            {
                line($"Pulado: a captura normal não ouviu o tom do ScreenFlow ({reference:0.000}); a saída de som não devolve o que toca.");
                return true;
            }

            var ok = true;
            void Check(bool condition, string failure)
            {
                if (condition) return;
                ok = false;
                line($"FALHOU: {failure}");
            }
            bool Silent(Recorder recorder, double hz) => recorder.Level(hz) < Math.Max(0.005, all.Level(hz) * 0.05);
            bool Heard(Recorder recorder, double hz) => recorder.Seconds > 0.8 && recorder.Level(hz) > all.Level(hz) * 0.3;

            Check(withoutUs.Seconds > 0.8, "a captura sem o ScreenFlow não entregou áudio.");
            Check(withoutApp.Seconds > 0.8, "a mistura sem o app não entregou áudio.");
            Check(onlyApp.Seconds > 0.8, "a captura de um app só não entregou áudio.");
            Check(Silent(onlyApp, OwnHz), "o som do próprio ScreenFlow apareceu na captura de um app só.");
            Check(Silent(withoutUs, OwnHz), "o som do próprio ScreenFlow apareceu na captura sem o ScreenFlow.");
            Check(Silent(withoutApp, OwnHz), "o som do próprio ScreenFlow apareceu na mistura.");
            var external = 0;
            if (all.Level(MutedHz) > 0.05)
            {
                external++;
                Check(Heard(withoutUs, MutedHz), $"a captura sem o ScreenFlow perdeu o som do {MutedExe}.");
                Check(Silent(withoutApp, MutedHz), $"o som do {MutedExe} apareceu na mistura que deveria tirá-lo.");
                Check(Silent(onlyApp, MutedHz), $"o som do {MutedExe} apareceu na captura que deveria ter só o {KeptExe}.");
            }
            if (all.Level(KeptHz) > 0.05)
            {
                external++;
                Check(Heard(withoutUs, KeptHz), "a captura sem o ScreenFlow perdeu o som de outro app.");
                Check(Heard(withoutApp, KeptHz), "a mistura perdeu o som de um app que não foi tirado.");
                Check(Heard(onlyApp, KeptHz), $"a captura de um app só perdeu o som do {KeptExe}.");
            }
            if (external < 2) line("Aviso: os tons de fora (440 e 700 Hz) não estavam tocando todos, então só parte da separação foi conferida.");
            line(ok ? $"PASSOU: o som do ScreenFlow e o do app tirado ficam fora; o resto do som do PC vai; e só o {KeptExe} vai quando é o único escolhido."
                : "FALHOU: a separação do som por app não funcionou.");
            return ok;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste do som do PC falhou", exception);
            line($"FALHOU com erro no som do PC: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            foreach (var recorder in recorders) recorder.Dispose();
            mixer?.Dispose();
            only?.Dispose();
            tone?.Dispose();
        }
    }

    /// <summary>
    /// (1.5.0) Mensagem de voz, do começo ao fim: grava ~1,5 s de um tom pelo mesmo caminho do microfone (o tratamento da
    /// voz e o Opus de 24 kbps), manda de uma sala para a outra no 127.0.0.1 (o campo novo da mensagem e o arquivo, que B
    /// baixa e confere pelo SHA-256), abre a cópia de B como se fosse de outro PC, decodifica e confere duração, tamanho,
    /// onda e som. Confere também a versão cifrada da conversa privada e, com saída de som, toca em 2× nos sons do app.
    /// </summary>
    private static async Task<bool> VoiceNoteTestAsync(Action<string> line)
    {
        line("Mensagem de voz: gravando ~1,5 s de um tom de teste.");
        RecordedVoiceNote? note;
        try
        {
            var recorder = new VoiceNoteRecorder(new ToneVoiceInput(), manualGainDb: 0, autoGain: true);
            recorder.Start();
            var recorded = await WaitAsync(() => recorder.DurationMs >= 1500, 10);
            note = recorder.Finish();
            if (!recorded || note is null)
            {
                line($"FALHOU: a gravação não andou (ficou em {recorder.DurationMs} ms).");
                return false;
            }
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste da mensagem de voz falhou", exception);
            line($"FALHOU com erro ao gravar a mensagem de voz: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        var kbps = note.Data.Length * 8 / Math.Max(1.0, note.DurationMs);
        line($"Gravada: {VoiceNote.Clock(note.DurationMs)} ({note.DurationMs} ms) em {note.Data.Length / 1024.0:0.0} KB ({kbps:0.0} kbps), onda de {note.Waveform.Length} barras.");
        var formatOk = note.DurationMs is >= 1500 and <= 3000 && kbps is > 4 and < 40 && note.Waveform.Length == VoiceNote.WaveformBars && note.Waveform.Max() > 100;
        if (!formatOk) line("FALHOU: o arquivo da mensagem de voz não ficou como deveria (duração, tamanho ou onda).");

        // De uma sala para a outra: o campo da mensagem e o arquivo.
        var voice = new ChatVoice(RoomBlob.IdOf(note.Data), note.Data.Length, note.DurationMs, note.Waveform);
        var filesA = new Dictionary<string, byte[]> { [voice.Id] = note.Data };
        var filesB = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        var a = new NetworkRoom(Guid.NewGuid(), VoiceNoteRoomA, new RoomLocalState("Autoteste voz A"))
        {
            BroadcastTargets = () => [],
            OutputEnabled = false,
            BlobSource = id => filesA.GetValueOrDefault(id),
            HasBlob = filesA.ContainsKey,
        };
        var b = new NetworkRoom(Guid.NewGuid(), VoiceNoteRoomB, new RoomLocalState("Autoteste voz B"))
        {
            BroadcastTargets = () => [],
            OutputEnabled = false,
            BlobSource = id => filesB.GetValueOrDefault(id),
            HasBlob = filesB.ContainsKey,
        };
        b.BlobReceived += (id, data) => filesB[id] = data;
        var networkOk = false;
        byte[]? copy = null;
        try
        {
            a.Start();
            b.Start();
            a.AddManualPeer(IPAddress.Loopback, VoiceNoteRoomB);
            b.AddManualPeer(IPAddress.Loopback, VoiceNoteRoomA);
            if (!await WaitAsync(() => a.Peers.Count == 1 && b.Peers.Count == 1, 8))
            {
                line("FALHOU: as salas da mensagem de voz não se encontraram em 8 segundos.");
            }
            else
            {
                var received = new TaskCompletionSource<RoomChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                b.MessageReceived += message =>
                {
                    if (message.AuthorId == a.SelfId && message.Voice is not null) received.TrySetResult(message);
                };
                var started = Stopwatch.StartNew();
                a.SendChat(string.Empty, voice: voice);
                var arrived = await Task.WhenAny(received.Task, Task.Delay(5000)) == received.Task;
                var field = arrived ? received.Task.Result.Voice : null;
                var fieldOk = field is not null && field.Id == voice.Id && field.Size == voice.Size && field.DurationMs == voice.DurationMs
                              && field.Waveform.AsSpan().SequenceEqual(voice.Waveform) && received.Task.Result.Caption.Length == 0;
                var fileOk = fieldOk && await WaitAsync(() => filesB.ContainsKey(voice.Id), 15);
                copy = filesB.GetValueOrDefault(voice.Id);
                networkOk = fileOk && copy is not null && RoomBlob.IdOf(copy) == voice.Id;
                line(networkOk
                    ? $"Pela sala: B recebeu a mensagem ({received.Task.Result.Text}) e baixou o arquivo de A em {started.ElapsedMilliseconds} ms, com o hash conferido."
                    : fieldOk ? "FALHOU: a mensagem de voz chegou em B, mas o arquivo não." : "FALHOU: a mensagem de voz não chegou em B com o campo certo.");
            }
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste da mensagem de voz pela sala falhou", exception);
            line($"FALHOU com erro na sala da mensagem de voz: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }

        // A cópia de B abre como a de um PC qualquer: o contêiner, a duração e o som.
        var decodeOk = false;
        float[]? pcm = null;
        if (VoiceNote.TryDecode(copy ?? note.Data) is { } opened)
        {
            pcm = VoiceNoteAudio.Decode(opened);
            var tone = pcm.AsSpan(0, Math.Min(pcm.Length, VoiceFormat.SampleRate)); // o primeiro segundo é o tom
            double sum = 0;
            foreach (var sample in tone) sum += sample * sample;
            var rms = Math.Sqrt(sum / Math.Max(1, tone.Length));
            decodeOk = opened.DurationMs == note.DurationMs && Math.Abs(pcm.Length - note.DurationMs * VoiceFormat.SampleRate / 1000) <= VoiceFormat.FrameSamples && rms > 0.02;
            line(decodeOk
                ? $"Decodificada: {pcm.Length} amostras ({pcm.Length / (double)VoiceFormat.SampleRate:0.00} s), volume {20 * Math.Log10(rms):0.0} dBFS no tom."
                : $"FALHOU: a mensagem de voz decodificada não bate ({pcm.Length} amostras, volume {rms:0.000}).");
        }
        else line("FALHOU: o arquivo da mensagem de voz não abriu.");

        // Na conversa privada o arquivo vai cifrado: só a chave que vai dentro da mensagem abre.
        var (sealedBlob, key) = DirectCrypto.SealBlob(note.Data);
        var sealedOk = DirectCrypto.OpenBlob(sealedBlob, key) is { } plain && plain.AsSpan().SequenceEqual(note.Data)
                       && DirectCrypto.OpenBlob(sealedBlob, RandomNumberGenerator.GetBytes(32)) is null && VoiceNote.TryDecode(sealedBlob) is null;
        line(sealedOk ? "Privada: o arquivo cifrado só abre com a chave da mensagem." : "FALHOU: a mensagem de voz cifrada não se comportou como deveria.");

        // Tocando em 2× nos sons do app (com o tom preservado): termina em mais ou menos metade do tempo.
        var playOk = true;
        if (pcm is not null && HasSpeakers())
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            var playback = AppSoundPlayer.Shared.PlayClip(pcm, channels: 1, speed: 2);
            if (playback is null)
            {
                playOk = false;
                line("FALHOU: a saída de som não abriu para a mensagem de voz.");
            }
            else
            {
                playback.Ended += _ => ended.TrySetResult();
                var finished = await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(10))) == ended.Task;
                var seconds = clock.Elapsed.TotalSeconds;
                playOk = finished && seconds < note.DurationMs / 1000.0 * 0.85;
                line(playOk
                    ? $"Tocou em 2× nos sons do app: {note.DurationMs / 1000.0:0.0} s de mensagem em {seconds:0.00} s."
                    : $"FALHOU: tocando em 2× levou {seconds:0.00} s (a mensagem tem {note.DurationMs / 1000.0:0.0} s){(finished ? string.Empty : " e não terminou")}.");
                playback.Stop();
            }
        }
        else if (pcm is not null) line("Sem saída de som neste PC: a reprodução não foi conferida.");

        var ok = formatOk && networkOk && decodeOk && sealedOk && playOk;
        line(ok ? "PASSOU: a mensagem de voz grava, vai pela sala, chega conferida, abre e toca." : "FALHOU: a mensagem de voz não funcionou como deveria.");
        return ok;
    }

    /// <summary>Um WebP animado de 32×32 (3 quadros, 120, 160 e 200 ms): uma bolinha vermelha, uma verde e uma azul andando.</summary>
    private const string AnimatedWebP = "UklGRg4BAABXRUJQVlA4WAoAAAASAAAAHwAAHwAAQU5JTQYAAAAAAAAAAABBTk1GRgAAAAIAAAMAAA4AAA4AAHgAAANWUDhMLgAAAC8OgAMQDzBQ8z9Q8x/wUAgAaNMBCCGU0FINY//PIaL/wxCcpOmwYdN/N2qaJBhBTk1GRgAAAAQAAAMAAA4AAA4AAKAAAAFWUDhMLgAAAC8OgAMQDzDIAzV48x/wUAgAaNMBCCGU0FINY//PIaL/wxCcpOmwYdN/N2qaJBhBTk1GRgAAAAYAAAMAAA4AAA4AAMgAAABWUDhMLgAAAC8OgAMQDzB4ozX/8x/wUAgAaNMBCCGU0FINY//PIaL/wxCcpOmwYdN/N2qaJBg=";

    /// <summary>
    /// (1.5.0) Figurinhas: monta uma estática e uma animada com som (o mesmo montador do criador, com o som lido de um WAV
    /// pelo Media Foundation e comprimido em Opus), abre um GIF e um WebP animado pelo criador (e confere as cores de cada
    /// quadro), manda a animada de uma sala para a outra (o campo e o arquivo, conferido), abre a cópia que chegou (quadros
    /// e som), confere o arquivo cifrado do privado e toca o som. Vídeo como origem não entra (o CI não tem um vídeo).
    /// </summary>
    private static async Task<bool> StickerTestAsync(Action<string> line)
    {
        line("Figurinhas: montando, abrindo GIF e WebP, mandando pela sala e tocando o som.");
        var folder = Path.Combine(Path.GetTempPath(), "ScreenFlow-autoteste-figurinhas-" + Environment.ProcessId);
        Directory.CreateDirectory(folder);
        byte[] still, animated;
        float[] tone;
        try
        {
            // Estática: um círculo laranja com a borda transparente.
            var circle = new BgraFrame(256, 256);
            for (var y = 0; y < 256; y++)
                for (var x = 0; x < 256; x++)
                    if ((x - 128) * (x - 128) + (y - 128) * (y - 128) < 110 * 110)
                    {
                        var i = (y * 256 + x) * 4;
                        circle.Pixels[i] = 0x16;
                        circle.Pixels[i + 1] = 0x73;
                        circle.Pixels[i + 2] = 0xF9;
                        circle.Pixels[i + 3] = 255;
                    }
            still = await Task.Run(() => StickerBuilder.Build([circle], StickerLimits.DefaultMaxKb * 1024).Data);

            // O som: 1,5 s de um tom num WAV, lido como qualquer arquivo de som que a pessoa escolhe.
            var wav = Path.Combine(folder, "tom.wav");
            using (var writer = new WaveFileWriter(wav, new WaveFormat(VoiceNote.SampleRate, 16, 1)))
                for (var n = 0; n < VoiceNote.SampleRate * 3 / 2; n++) writer.WriteSample((float)(0.3 * Math.Sin(2 * Math.PI * 440 * n / VoiceNote.SampleRate)));
            tone = StickerSound.Read(wav, 0, 1500);
            var audio = StickerSound.Encode(tone) ?? throw new InvalidDataException("o som ficou curto demais");

            // Animada: um quadrado andando em 10 quadros de 80 ms, com o som 100 ms depois.
            var frames = new List<BgraFrame>();
            for (var f = 0; f < 10; f++)
            {
                var frame = new BgraFrame(200, 200, delayMs: 80);
                for (var y = 70; y < 130; y++)
                    for (var x = 10 + f * 13; x < 70 + f * 13; x++)
                    {
                        var i = (y * 200 + x) * 4;
                        frame.Pixels[i] = 0xF6;
                        frame.Pixels[i + 1] = 0x5C;
                        frame.Pixels[i + 2] = 0x8B;
                        frame.Pixels[i + 3] = 255;
                    }
                frames.Add(frame);
            }
            animated = await Task.Run(() => StickerBuilder.Build(frames, StickerLimits.DefaultMaxKb * 1024, loops: 0, audio, audioDelayMs: 100).Data);
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste das figurinhas falhou ao montar", exception);
            line($"FALHOU com erro ao montar as figurinhas: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        var stillSticker = Sticker.TryRead(still);
        var animatedSticker = Sticker.TryRead(animated);
        var buildOk = stillSticker is { IsAnimated: false, Width: 256, Height: 256, HasAudio: false }
                      && animatedSticker is { IsAnimated: true, HasAudio: true, AudioDelayMs: 100 } && animatedSticker.Frames.Count >= 2
                      && Math.Abs(animatedSticker.AudioMs - 1500) <= 40;
        line(buildOk
            ? $"Montadas: estática de {still.Length / 1024.0:0.0} KB e animada de {animatedSticker!.Frames.Count} quadros com {animatedSticker.AudioMs} ms de som ({animated.Length / 1024.0:0.0} KB)."
            : "FALHOU: as figurinhas montadas não abriram como deveriam (tamanho, quadros ou som).");

        // O criador abre um GIF e um WebP animado (as figurinhas do WhatsApp são WebP animados).
        var gifOk = false;
        var webpOk = false;
        try
        {
            var gifPath = Path.Combine(folder, "cores.gif");
            var encoder = new System.Windows.Media.Imaging.GifBitmapEncoder();
            foreach (var color in new[] { System.Windows.Media.Colors.Red, System.Windows.Media.Colors.Lime, System.Windows.Media.Colors.Blue })
            {
                var pixels = new byte[64 * 64 * 4];
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = color.B;
                    pixels[i + 1] = color.G;
                    pixels[i + 2] = color.R;
                    pixels[i + 3] = 255;
                }
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(64, 64, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null, pixels, 64 * 4)));
            }
            using (var file = File.Create(gifPath)) encoder.Save(file);
            var gif = await StickerEditor.OpenAsync(gifPath);
            var gifResult = await gif.BuildAsync(new StickerEditOptions(), StickerLimits.DefaultMaxKb * 1024);
            var gifColors = Colors(gifResult.Data, (48, 48));
            gifOk = gif.Source is { Kind: StickerSourceKind.Gif, Animated: true } && gifResult.Frames >= 3
                    && gifColors.Any(c => IsRed(c[0])) && gifColors.Any(c => IsGreen(c[0])) && gifColors.Any(c => IsBlue(c[0]));
            line(gifOk
                ? $"GIF pelo criador: {gif.Source.Width}×{gif.Source.Height}, {gifResult.Frames} quadros, com as três cores ({gifResult.Summary})."
                : $"FALHOU: o GIF não virou a figurinha certa ({gifResult.Frames} quadros, cores {Describe(gifColors)}).");

            var webpPath = Path.Combine(folder, "bolinhas.webp");
            await File.WriteAllBytesAsync(webpPath, Convert.FromBase64String(AnimatedWebP));
            var webp = await StickerEditor.OpenAsync(webpPath);
            var webpResult = await webp.BuildAsync(new StickerEditOptions(), StickerLimits.DefaultMaxKb * 1024);
            // A tela de 32×32 vira 96×96: as bolinhas ficam em x = 33, 45 e 57, na altura 39.
            var webpColors = Colors(webpResult.Data, (33, 39), (45, 39), (57, 39));
            webpOk = webp.Source is { Kind: StickerSourceKind.WebP, Animated: true, Width: 32, Height: 32 } && webpResult.Frames >= 3
                     && webpColors.Any(c => IsRed(c[0])) && webpColors.Any(c => IsGreen(c[1])) && webpColors.Any(c => IsBlue(c[2]));
            line(webpOk
                ? $"WebP animado pelo criador: {webp.Source.DurationMs} ms, {webpResult.Frames} quadros, as três bolinhas no lugar ({webpResult.Summary})."
                : $"FALHOU: o WebP animado não virou a figurinha certa ({webpResult.Frames} quadros, cores {Describe(webpColors)}).");
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste das figurinhas falhou no criador", exception);
            line($"FALHOU com erro no criador de figurinhas: {exception.GetType().Name}: {exception.Message}");
        }

        // De uma sala para a outra: o campo da mensagem e o arquivo (baixado sozinho por quem recebe).
        var parsed = animatedSticker ?? Sticker.TryRead(animated)!;
        var field = ChatStickers.Describe(RoomBlob.IdOf(animated), animated.Length, parsed, "quadrado andando");
        var filesA = new Dictionary<string, byte[]> { [field.Id] = animated };
        var filesB = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        var a = new NetworkRoom(Guid.NewGuid(), StickerRoomA, new RoomLocalState("Autoteste figurinha A"))
        {
            BroadcastTargets = () => [],
            OutputEnabled = false,
            BlobSource = id => filesA.GetValueOrDefault(id),
            HasBlob = filesA.ContainsKey,
        };
        var b = new NetworkRoom(Guid.NewGuid(), StickerRoomB, new RoomLocalState("Autoteste figurinha B"))
        {
            BroadcastTargets = () => [],
            OutputEnabled = false,
            BlobSource = id => filesB.GetValueOrDefault(id),
            HasBlob = filesB.ContainsKey,
        };
        b.BlobReceived += (id, data) => filesB[id] = data;
        var networkOk = false;
        byte[]? copy = null;
        try
        {
            a.Start();
            b.Start();
            a.AddManualPeer(IPAddress.Loopback, StickerRoomB);
            b.AddManualPeer(IPAddress.Loopback, StickerRoomA);
            if (!await WaitAsync(() => a.Peers.Count == 1 && b.Peers.Count == 1, 8)) line("FALHOU: as salas das figurinhas não se encontraram em 8 segundos.");
            else
            {
                var received = new TaskCompletionSource<RoomChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                b.MessageReceived += message =>
                {
                    if (message.AuthorId == a.SelfId && message.Sticker is not null) received.TrySetResult(message);
                };
                var started = Stopwatch.StartNew();
                a.SendChat(string.Empty, sticker: field);
                var arrived = await Task.WhenAny(received.Task, Task.Delay(5000)) == received.Task;
                var got = arrived ? received.Task.Result.Sticker : null;
                var fieldOk = got is not null && got == field && received.Task.Result.Caption.Length == 0;
                var fileOk = fieldOk && await WaitAsync(() => filesB.ContainsKey(field.Id), 15);
                copy = filesB.GetValueOrDefault(field.Id);
                networkOk = fileOk && copy is not null && RoomBlob.IdOf(copy) == field.Id;
                line(networkOk
                    ? $"Pela sala: B recebeu a figurinha (\"{got!.Name}\", {got.Description}) e baixou o arquivo de A em {started.ElapsedMilliseconds} ms, com o hash conferido."
                    : fieldOk ? "FALHOU: a figurinha chegou em B, mas o arquivo não." : "FALHOU: a figurinha não chegou em B com o campo certo.");
            }
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste das figurinhas pela sala falhou", exception);
            line($"FALHOU com erro na sala das figurinhas: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }

        // A cópia de B abre como num PC qualquer: os quadros e o som.
        var openOk = false;
        float[]? pcm = null;
        if (copy is not null && Sticker.TryRead(copy) is { Audio: { } audioNote } opened)
        {
            var images = StickerImaging.Render(opened, 128);
            pcm = VoiceNoteAudio.Decode(audioNote);
            double sum = 0;
            foreach (var sample in pcm) sum += sample * sample;
            var rms = Math.Sqrt(sum / Math.Max(1, pcm.Length));
            openOk = images.Count == opened.Frames.Count && Math.Abs(pcm.Length - opened.AudioMs * VoiceNote.SampleRate / 1000) <= VoiceNote.FrameSamples && rms > 0.05;
            line(openOk
                ? $"Aberta em B: {images.Count} quadros de {images[0].PixelWidth}×{images[0].PixelHeight} e o som com {pcm.Length / (double)VoiceNote.SampleRate:0.00} s, volume {20 * Math.Log10(rms):0.0} dBFS."
                : $"FALHOU: a figurinha que chegou não abriu inteira ({images.Count} quadros, {pcm.Length} amostras, volume {rms:0.000}).");
        }
        else if (copy is not null) line("FALHOU: a figurinha que chegou em B não abriu.");

        // No privado o arquivo vai cifrado: só a chave que vai dentro da mensagem abre, e cifrado ele não é uma figurinha.
        var (sealedBlob, key) = DirectCrypto.SealBlob(animated);
        var sealedField = ChatStickers.Describe(RoomBlob.IdOf(sealedBlob), sealedBlob.Length, parsed, "quadrado andando", key);
        var sealedOk = sealedField.IsValid && Sticker.TryRead(sealedBlob) is null && DirectCrypto.OpenBlob(sealedBlob, key) is { } plain
                       && plain.AsSpan().SequenceEqual(animated) && DirectCrypto.OpenBlob(sealedBlob, RandomNumberGenerator.GetBytes(32)) is null;
        line(sealedOk ? "Privada: a figurinha cifrada só abre com a chave da mensagem." : "FALHOU: a figurinha cifrada não se comportou como deveria.");

        // O som nos sons do app (como no chat, junto com a animação).
        var playOk = true;
        if (pcm is not null && HasSpeakers())
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            var playback = AppSoundPlayer.Shared.PlayClip(pcm, channels: 1);
            if (playback is null)
            {
                playOk = false;
                line("FALHOU: a saída de som não abriu para o som da figurinha.");
            }
            else
            {
                playback.Ended += _ => ended.TrySetResult();
                var finished = await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(8))) == ended.Task;
                var seconds = clock.Elapsed.TotalSeconds;
                playOk = finished && seconds is > 1.0 and < 4.0;
                line(playOk ? $"Tocou nos sons do app em {seconds:0.00} s." : $"FALHOU: o som da figurinha levou {seconds:0.00} s{(finished ? string.Empty : " e não terminou")}.");
                playback.Stop();
            }
        }
        else if (pcm is not null) line("Sem saída de som neste PC: a reprodução do som da figurinha não foi conferida.");

        try { Directory.Delete(folder, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Log.Debug($"Pasta do autoteste ficou: {exception.Message}"); }

        var ok = buildOk && gifOk && webpOk && networkOk && openOk && sealedOk && playOk;
        line(ok ? "PASSOU: as figurinhas montam, abrem GIF e WebP, vão pela sala, chegam conferidas, abrem e tocam." : "FALHOU: as figurinhas não funcionaram como deveriam.");
        return ok;
    }

    /// <summary>As cores (R, G, B, A) de cada quadro da figurinha nos pontos pedidos.</summary>
    private static List<(byte R, byte G, byte B, byte A)[]> Colors(byte[] data, params (int X, int Y)[] points)
    {
        var result = new List<(byte, byte, byte, byte)[]>();
        if (Sticker.TryRead(data) is not { } sticker) return result;
        foreach (var image in StickerImaging.Render(sticker, Math.Max(sticker.Width, sticker.Height)))
        {
            var frame = StickerImaging.ToFrame(image);
            result.Add(points.Select(p =>
            {
                var i = (Math.Clamp(p.Y, 0, frame.Height - 1) * frame.Width + Math.Clamp(p.X, 0, frame.Width - 1)) * 4;
                return (frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i], frame.Pixels[i + 3]);
            }).ToArray());
        }
        return result;
    }

    private static bool IsRed((byte R, byte G, byte B, byte A) c) => c.A > 200 && c.R > 170 && c.G < 140 && c.B < 140;
    private static bool IsGreen((byte R, byte G, byte B, byte A) c) => c.A > 200 && c.G > 140 && c.R < 150 && c.B < 170;
    private static bool IsBlue((byte R, byte G, byte B, byte A) c) => c.A > 200 && c.B > 170 && c.R < 150 && c.G < 170;

    private static string Describe(List<(byte R, byte G, byte B, byte A)[]> colors)
        => string.Join(" | ", colors.Select(frame => string.Join(" ", frame.Select(c => $"#{c.R:X2}{c.G:X2}{c.B:X2}/{c.A}"))));

    private static bool HasSpeakers()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch (Exception exception)
        {
            Log.Warn($"Não deu para procurar a saída de som: {exception.Message}");
            return false;
        }
    }

    /// <summary>Grava uma captura em mono (a partir de <see cref="Measure"/>) para medir o volume de cada tom.</summary>
    private sealed class Recorder : IDisposable
    {
        private readonly IWaveIn _capture;
        private readonly object _gate = new();
        private readonly List<float> _samples = [];
        private bool _measuring;

        public Recorder(string name, IWaveIn capture)
        {
            Name = name;
            _capture = capture;
            _capture.DataAvailable += OnData;
        }

        public string Name { get; }
        private int SampleRate => _capture.WaveFormat.SampleRate;

        public double Seconds
        {
            get
            {
                lock (_gate) return _samples.Count / (double)SampleRate;
            }
        }

        public void Start() => _capture.StartRecording();

        public void Measure()
        {
            lock (_gate)
            {
                _samples.Clear();
                _measuring = true;
            }
        }

        public void Stop()
        {
            lock (_gate) _measuring = false;
            _capture.StopRecording();
        }

        private void OnData(object? sender, WaveInEventArgs e)
        {
            var format = _capture.WaveFormat;
            var channels = Math.Max(1, format.Channels);
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat || (format is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            var bytesPerSample = format.BitsPerSample / 8;
            var frames = e.BytesRecorded / (bytesPerSample * channels);
            lock (_gate)
            {
                if (!_measuring) return;
                for (var frame = 0; frame < frames; frame++)
                {
                    var sum = 0.0;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var offset = (frame * channels + channel) * bytesPerSample;
                        sum += isFloat && bytesPerSample == 4 ? BitConverter.ToSingle(e.Buffer, offset)
                            : bytesPerSample == 2 ? BitConverter.ToInt16(e.Buffer, offset) / 32768.0
                            : bytesPerSample == 4 ? BitConverter.ToInt32(e.Buffer, offset) / 2147483648.0
                            : 0;
                    }
                    _samples.Add((float)(sum / channels));
                }
            }
        }

        /// <summary>Amplitude do tom em <paramref name="hz"/> (Goertzel): 0,2 para um seno tocado com ganho 0,2.</summary>
        public double Level(double hz)
        {
            float[] samples;
            lock (_gate) samples = [.. _samples];
            if (samples.Length == 0) return 0;
            var coefficient = 2 * Math.Cos(2 * Math.PI * hz / SampleRate);
            double previous = 0, beforePrevious = 0;
            foreach (var sample in samples)
            {
                var current = sample + coefficient * previous - beforePrevious;
                beforePrevious = previous;
                previous = current;
            }
            var power = previous * previous + beforePrevious * beforePrevious - coefficient * previous * beforePrevious;
            return 2 * Math.Sqrt(Math.Max(0, power)) / samples.Length;
        }

        public void Dispose()
        {
            _capture.DataAvailable -= OnData;
            try { _capture.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Servidor ScreenFlow (1.4.1), tudo no 127.0.0.1 e com senha: um servidor como o de "Este PC é o servidor", a festa de
    /// música publicada nele pela transmissão de verdade (com o tom de teste) e um viewer assistindo pelo servidor, com a
    /// senha dele. Depois, duas salas pelo servidor: presença, chat e um canal criado, renomeado e apagado.
    /// </summary>
    private static async Task<bool> ServerTestAsync(Action<string> line)
    {
        line("Servidor ScreenFlow: servidor, festa e viewer no 127.0.0.1, com senha.");
        const string password = "senha do autoteste";
        var folder = Path.Combine(Path.GetTempPath(), $"screenflow-autoteste-servidor-{Guid.NewGuid():N}");
        var server = new ScreenFlowServer(new ServerOptions
        {
            Name = "Autoteste",
            BindAddress = IPAddress.Loopback,
            ControlPort = ServerControlPort,
            MediaPort = ServerMediaPort,
            RoomPort = ServerRoomPort,
            Password = password,
            DataDirectory = folder,
        });
        HostSession? host = null;
        ViewerSession? viewer = null;
        try
        {
            server.Start();
            var stream = Guid.NewGuid();
            host = new HostSession(new HostOptions(
                "Autoteste servidor", IPAddress.Loopback, IPAddress.Loopback, ServerHostMediaPort, ServerHostControlPort, ServerHostDiscoveryPort,
                null, false, 4,
                new CaptureTarget(CaptureKind.Monitor, string.Empty, "Festa de música", 0, 0, 0), null, Resolution.P720, 30, 0,
                null, null, [],
                true, 160, false, 10, 0,
                StreamMode.AudioOnly, 256, profile => new ToneAudioSource(profile),
                Server: new ServerPublish(IPAddress.Loopback.ToString(), ServerControlPort, password, stream)));
            host.ServerChanged += () => line($"host: {host.ServerStatus}");
            await Task.Run(host.Start);
            if (!await WaitAsync(() => host.ServerState == ServerLinkState.Live, 10))
            {
                line($"FALHOU: a festa não chegou no servidor em 10 segundos ({host.ServerState}: {host.ServerStatus}).");
                return false;
            }

            viewer = new ViewerSession(new ViewerOptions("127.0.0.1", ServerControlPort, "Autoteste pelo servidor", password, 0.8f, [], 1280, 720, 60,
                AudioOutput: false, StreamId: stream.ToString("N"), ViaServer: true));
            ViewerStatistics? last = null;
            viewer.StateChanged += (state, message) => line($"viewer pelo servidor: {state} · {message}");
            viewer.StatisticsUpdated += stats => last = stats;
            viewer.Start();
            var heard = await WaitAsync(() => viewer.State == ConnectionState.Connected && viewer.AudioMeter is { Updates: > 20, Level: > 0.01f } && last is { AudioKbps: > 0 }, 15);
            var audience = await WaitAsync(() => host.WatchingCount == 1, 5);
            var relayed = server.Streams.Streams.FirstOrDefault(s => s.Id == stream);
            line($"Pelo servidor: modo {viewer.Config?.Mode}, {last?.AudioKbps ?? 0:0} kbps, medidor {viewer.AudioMeter?.Updates ?? 0} blocos; " +
                 $"quem transmite vê {host.WatchingCount} pessoa(s); o servidor tem {relayed?.Viewers ?? 0} assistindo.");
            var streamOk = heard && audience && relayed is { Online: true, Viewers: 1 } && viewer.Config?.Mode == StreamMode.AudioOnly;
            line(streamOk ? "PASSOU: a festa foi para o servidor e chegou em quem assiste por ele, com a senha do servidor."
                : "FALHOU: o som não chegou pelo servidor.");

            var roomOk = await ServerRoomTestAsync(password, line);
            line(server.Describe());
            return streamOk && roomOk;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste do servidor falhou", exception);
            line($"FALHOU com erro no servidor: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            if (viewer is not null) await viewer.DisposeAsync();
            if (host is not null) await host.DisposeAsync();
            await server.DisposeAsync();
            try { Directory.Delete(folder, recursive: true); } catch { }
            line("Servidor desligado.");
        }
    }

    /// <summary>Duas salas pelo servidor do autoteste: presença, chat e um canal criado, renomeado e apagado por A.</summary>
    private static async Task<bool> ServerRoomTestAsync(string password, Action<string> line)
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, ServerRoomPort);
        var a = new NetworkRoom(Guid.NewGuid(), ServerRoomA, new RoomLocalState("Autoteste A")) { BroadcastTargets = () => [], OutputEnabled = false };
        var b = new NetworkRoom(Guid.NewGuid(), ServerRoomB, new RoomLocalState("Autoteste B")) { BroadcastTargets = () => [], OutputEnabled = false };
        try
        {
            a.Start();
            b.Start();
            if (!a.IsRunning || !b.IsRunning)
            {
                line($"FALHOU: a sala não abriu ({a.Error ?? b.Error}).");
                return false;
            }
            a.UseServer(endpoint, password);
            b.UseServer(endpoint, password);
            if (!await WaitAsync(() => a.ServerStatus?.State == RoomServerState.Connected && b.ServerStatus?.State == RoomServerState.Connected
                                       && a.Peers.Count == 1 && b.Peers.Count == 1, 10))
            {
                line($"FALHOU: as salas não se encontraram pelo servidor em 10 segundos ({a.ServerStatus?.Text} / {b.ServerStatus?.Text}).");
                return false;
            }
            line($"Sala pelo servidor: A vê \"{a.Peers[0].Presence.Name}\" e B vê \"{b.Peers[0].Presence.Name}\".");

            var received = new TaskCompletionSource<RoomChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.MessageReceived += message =>
            {
                if (message.AuthorId == a.SelfId && !message.History) received.TrySetResult(message);
            };
            const string text = "Olá pelo servidor! ação, pão, 🎮";
            a.SendChat(text);
            var chatOk = await Task.WhenAny(received.Task, Task.Delay(5000)) == received.Task && received.Task.Result.Text == text;
            line(chatOk ? "Chat pelo servidor: B recebeu a mensagem de A." : "FALHOU: a mensagem não chegou pelo servidor.");

            bool Has(NetworkRoom room, string name) => room.ServerChannels.Any(c => c.Kind == RoomChannelKind.Text && c.Name == name);
            a.ChangeServerChannel(RoomChannelOperation.Create, RoomChannelKind.Text, "autoteste");
            var created = await WaitAsync(() => Has(b, "autoteste"), 5);
            a.ChangeServerChannel(RoomChannelOperation.Rename, RoomChannelKind.Text, "autoteste", "autoteste-novo");
            var renamed = await WaitAsync(() => Has(b, "autoteste-novo") && !Has(b, "autoteste"), 5);
            a.ChangeServerChannel(RoomChannelOperation.Delete, RoomChannelKind.Text, "autoteste-novo");
            var deleted = await WaitAsync(() => !Has(b, "autoteste-novo"), 5);
            var channelsOk = created && renamed && deleted;
            line(channelsOk ? "Canais do servidor: B viu A criar, renomear e apagar um canal." : $"FALHOU: canais do servidor (criou {created}, renomeou {renamed}, apagou {deleted}).");
            return chatOk && channelsOk;
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    /// <summary>
    /// (1.5.0) Servidores por rede do Radmin, com dois PCs de mentira que dividem a porta da sala como o app: cada um com a
    /// sala da rede e o servidor da mesma rede ("rede-autoteste", mesma senha); A tem ainda o servidor de outra rede e B o
    /// da mesma rede com outra senha. Confere que A e B se veem no servidor e na sala da rede, que os servidores de outra
    /// chave não veem ninguém, que o chat do servidor só chega no servidor (e o da sala só na sala), que um canal criado
    /// em A aparece em B com a conversa dele e que a voz do servidor chega. (A fofoca de quem está no servidor só vale
    /// para IPs das redes do PC, não para o 127.0.0.1: ela fica para o teste em PCs de verdade.)
    /// </summary>
    private static async Task<bool> SpacesTestAsync(Action<string> line)
    {
        line("Servidores por rede: dois PCs de mentira no 127.0.0.1, cada um dividindo a sua porta da sala.");
        var selfA = Guid.NewGuid();
        var selfB = Guid.NewGuid();
        using var hubA = new RoomHub(SpaceHubA);
        using var hubB = new RoomHub(SpaceHubB);
        using var identityA = DirectIdentity.Create();
        using var identityB = DirectIdentity.Create();
        var rooms = new List<NetworkRoom>();
        NetworkRoom Room(Guid self, string name, RoomHub hub, byte[]? key)
        {
            var room = new NetworkRoom(self, hub.Port, new RoomLocalState(name), hub)
            {
                BroadcastTargets = () => [],
                OutputEnabled = false,
                SpaceChannels = key is null ? null : new SpaceChannelTable(),
                IdentityKey = (self == selfA ? identityA : identityB).PublicKey,
            };
            if (key is not null) room.UseSpaceKey(key);
            rooms.Add(room);
            return room;
        }
        try
        {
            hubA.Start();
            hubB.Start();
            if (!hubA.IsRunning || !hubB.IsRunning)
            {
                line($"FALHOU: a porta da sala não abriu ({hubA.Error ?? hubB.Error}).");
                return false;
            }
            var same = SpaceKeys.FromNetwork("rede-autoteste", "senha do autoteste");
            var openA = Room(selfA, "Autoteste A", hubA, null);
            var openB = Room(selfB, "Autoteste B", hubB, null);
            var spaceA = Room(selfA, "Autoteste A", hubA, same);
            var spaceB = Room(selfB, "Autoteste B", hubB, same);
            var otherA = Room(selfA, "Autoteste A", hubA, SpaceKeys.FromNetwork("outra-rede", "senha do autoteste"));
            var otherB = Room(selfB, "Autoteste B", hubB, SpaceKeys.FromNetwork("rede-autoteste", "outra senha"));
            foreach (var room in rooms)
            {
                room.Start();
                if (!room.IsRunning)
                {
                    line($"FALHOU: uma sala não abriu na porta dividida ({room.Error}).");
                    return false;
                }
                room.AddManualPeer(IPAddress.Loopback, room.Port == SpaceHubA ? SpaceHubB : SpaceHubA);
            }

            var metOk = await WaitAsync(() => spaceA.Peers.Any(p => p.Id == selfB) && spaceB.Peers.Any(p => p.Id == selfA)
                && openA.Peers.Any(p => p.Id == selfB) && openB.Peers.Any(p => p.Id == selfA), 10);
            if (!metOk)
                line($"FALHOU: A e B não se acharam (servidor: A vê {spaceA.Peers.Count}, B vê {spaceB.Peers.Count}; sala da rede: A vê {openA.Peers.Count}, B vê {openB.Peers.Count}).");
            await Task.Delay(2500);
            var isolatedOk = otherA.Peers.Count == 0 && otherB.Peers.Count == 0 && spaceA.Peers.Count == 1 && spaceB.Peers.Count == 1
                && openA.Peers.Count == 1 && openB.Peers.Count == 1;
            if (!isolatedOk)
                line($"FALHOU: as redes se misturaram (outra rede em A vê {otherA.Peers.Count}, outra senha em B vê {otherB.Peers.Count}, servidor em A vê {spaceA.Peers.Count}, sala em A vê {openA.Peers.Count}).");

            // O chat do servidor só chega no servidor; o da sala da rede só na sala da rede.
            const string inSpaceText = "Só no servidor da rede-autoteste";
            const string inOpenText = "Só na sala da rede";
            var spaceGot = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var openGot = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaks = 0;
            spaceB.MessageReceived += message =>
            {
                if (message.AuthorId != selfA) return;
                if (message.Text == inSpaceText) spaceGot.TrySetResult(true);
                if (message.Text == inOpenText) Interlocked.Increment(ref leaks);
            };
            openB.MessageReceived += message =>
            {
                if (message.AuthorId != selfA) return;
                if (message.Text == inOpenText) openGot.TrySetResult(true);
                if (message.Text == inSpaceText) Interlocked.Increment(ref leaks);
            };
            otherB.MessageReceived += message =>
            {
                if (message.AuthorId == selfA) Interlocked.Increment(ref leaks);
            };
            spaceA.SendChat(inSpaceText);
            openA.SendChat(inOpenText);
            await Task.WhenAny(Task.WhenAll(spaceGot.Task, openGot.Task), Task.Delay(5000));
            var chatOk = spaceGot.Task.IsCompletedSuccessfully && openGot.Task.IsCompletedSuccessfully;
            await Task.Delay(1000);
            var leakOk = Volatile.Read(ref leaks) == 0;
            if (!chatOk) line($"FALHOU: o chat não chegou (no servidor: {spaceGot.Task.IsCompletedSuccessfully}, na sala da rede: {openGot.Task.IsCompletedSuccessfully}).");
            if (!leakOk) line($"FALHOU: {leaks} mensagem(ns) chegaram onde não deviam.");

            // Um canal criado em A aparece em B (com o id, o nome e a conversa).
            var created = spaceA.SpaceChannels!.Create(RoomChannelKind.Text, "estratégia", selfA, DateTimeOffset.UtcNow, out var problem);
            if (created is not null) spaceA.PublishChannels([created]);
            var tableOk = created is not null && await WaitAsync(() => spaceB.SpaceChannels!.Find(RoomChannelKind.Text, created.Id) is { Deleted: false, Name: "estratégia" }, 6);
            if (!tableOk) line($"FALHOU: o canal criado em A não apareceu em B ({problem ?? "não chegou"}).");
            var inChannel = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            spaceB.MessageReceived += message =>
            {
                if (message.AuthorId == selfA && message.Text == "No canal novo") inChannel.TrySetResult(message.ChannelName);
            };
            if (created is not null) spaceA.SendChat("No canal novo", channel: created.Id);
            var channelOk = created is not null && await Task.WhenAny(inChannel.Task, Task.Delay(5000)) == inChannel.Task && inChannel.Task.Result == created.Id;
            if (!channelOk) line("FALHOU: a mensagem do canal novo não chegou no canal certo.");

            // A voz do servidor, lacrada com a chave dele.
            spaceA.JoinVoice(new ToneVoiceInput());
            spaceB.JoinVoice(new ToneVoiceInput());
            var voiceOk = await WaitAsync(() => spaceA.Voice?.FramesDecoded > 50 && spaceB.Voice?.FramesDecoded > 50, 10);
            if (!voiceOk) line($"FALHOU: a voz do servidor não chegou (A tocou {spaceA.Voice?.FramesDecoded ?? 0} quadros, B tocou {spaceB.Voice?.FramesDecoded ?? 0}).");
            var quietOk = openB.Voice is null && otherB.Voice is null;
            if (!quietOk) line("FALHOU: a voz abriu numa sala que não entrou nela.");
            await spaceA.LeaveVoiceAsync();
            await spaceB.LeaveVoiceAsync();

            // (1.5.0) Mensagem direta de A para B pelo servidor: cifrada só para B, entregue e confirmada, e nada na sala da rede.
            var directOk = await DirectTestAsync(selfA, selfB, identityA, identityB, spaceA, spaceB, openB, line);

            var ok = metOk && isolatedOk && chatOk && leakOk && tableOk && channelOk && voiceOk && quietOk && directOk;
            line(ok
                ? $"PASSOU: na mesma porta, A e B se viram no servidor e na sala da rede, as outras chaves ficaram sozinhas, o chat de cada um ficou no seu lugar, o canal #estratégia de A chegou em B e a voz do servidor tocou ({spaceB.Voice?.FramesDecoded ?? 0} quadros em B)."
                : "FALHOU: os servidores por rede não funcionaram como deveriam.");
            return ok;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste dos servidores falhou", exception);
            line($"FALHOU com erro nos servidores: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            foreach (var room in rooms) await room.DisposeAsync();
            line("Servidores fechados.");
        }
    }

    /// <summary>O chat privado de verdade (cifra, envio, confirmação e histórico) entre duas salas do autoteste.</summary>
    private static async Task<bool> DirectTestAsync(Guid selfA, Guid selfB, DirectIdentity identityA, DirectIdentity identityB,
        NetworkRoom from, NetworkRoom to, NetworkRoom elsewhere, Action<string> line)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ScreenFlow-autoteste-dm-" + Guid.NewGuid().ToString("N"));
        var gate = new object();
        try
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var chatA = new DirectChat(selfA, identityA, new DirectStore(Path.Combine(folder, "a"), key), new RoomTransport(from));
            var chatB = new DirectChat(selfB, identityB, new DirectStore(Path.Combine(folder, "b"), key), new RoomTransport(to));
            var received = new TaskCompletionSource<DirectRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaked = 0;
            chatB.MessageChanged += (_, record) =>
            {
                if (record.State == DirectState.Received) received.TrySetResult(record);
            };
            void Wire(NetworkRoom room, DirectChat chat) => room.DirectReceived += packet =>
            {
                lock (gate) chat.Receive(packet.Type, packet.Sender, packet.SenderName, packet.IdentityKey, packet.Body, DateTimeOffset.UtcNow,
                    reply => room.SendDirect(packet.Sender, reply));
            };
            Wire(from, chatA);
            Wire(to, chatB);
            elsewhere.DirectReceived += _ => Interlocked.Increment(ref leaked);
            const string text = "Mensagem direta do autoteste 🔒";
            var announced = from.IdentityKeyOf(selfB);
            if (announced is null)
            {
                line("FALHOU: B não anunciou a chave do chat privado na presença.");
                return false;
            }
            lock (gate)
            {
                chatA.Open(selfB, "Autoteste B", announced);
                chatA.Send(selfB, new DirectPayload(text), DateTimeOffset.UtcNow);
            }
            var arrivedOk = await Task.WhenAny(received.Task, Task.Delay(6000)) == received.Task
                && received.Task.Result is { Author: var author, Text: text } && author == selfA;
            var deliveredOk = await WaitAsync(() =>
            {
                lock (gate)
                {
                    chatA.Tick(DateTimeOffset.UtcNow);
                    return chatA.PendingCount == 0 && chatA.Store.Load(selfB).SingleOrDefault()?.State == DirectState.Delivered;
                }
            }, 8);
            bool storedOk;
            lock (gate) storedOk = chatB.Store.Find(selfA) is { Unread: 1, IdentityKey: { } pinned } && pinned == identityA.PublicKey
                && chatB.Store.Load(selfA).Count == 1;
            await Task.Delay(500);
            var leakOk = Volatile.Read(ref leaked) == 0;
            if (!arrivedOk) line("FALHOU: a mensagem direta não chegou em B (ou chegou diferente).");
            if (!deliveredOk) line("FALHOU: A não recebeu a confirmação de entrega da mensagem direta.");
            if (!storedOk) line("FALHOU: B não guardou a conversa com a chave de A.");
            if (!leakOk) line($"FALHOU: a mensagem direta apareceu em outra sala ({leaked} pacote(s)).");
            var ok = arrivedOk && deliveredOk && storedOk && leakOk;
            if (ok) line("PASSOU: a mensagem direta foi de A para B pelo servidor, cifrada só para B, voltou a confirmação de entrega e ficou guardada (cifrada) nos dois lados.");
            return ok;
        }
        catch (Exception exception)
        {
            Log.Error("Autoteste das mensagens diretas falhou", exception);
            line($"FALHOU com erro nas mensagens diretas: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception) { }
        }
    }

    /// <summary>O chat privado do autoteste vai só pela sala indicada.</summary>
    private sealed class RoomTransport(NetworkRoom room) : IDirectTransport
    {
        public bool CanReach(Guid peer, string identityKey) => room.IdentityKeyOf(peer) == identityKey;

        public bool Send(Guid peer, string identityKey, byte[] packet) => CanReach(peer, identityKey) && room.SendDirect(peer, packet);
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }
        return condition();
    }
}
