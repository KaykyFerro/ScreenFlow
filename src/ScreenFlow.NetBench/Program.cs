using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.PrivateNetwork.Ice;
using ScreenFlow.Core.Room;

namespace ScreenFlow.NetBench;

/// <summary>
/// screenflow-netbench: mede o caminho P2P real entre dois PCs com o mesmo ICE/STUN/TURN da rede privada.
///   eco    --rendezvous wss://servidor/v1 [--porta 47821] [--horas 2]   (num PC: imprime um convite de medição)
///   medir  &lt;convite&gt; [--sondas 200] [--intervalo-ms 20] [--rajada-kib 2048] [--json]   (no outro PC)
/// Usa identidade descartável e convite próprio de medição: não toca na rede privada nem no serviço. Não cria adaptador.
/// </summary>
public static class NetBenchCli
{
    public static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try { return await RunAsync(args, Console.Out, cancel.Token); }
        catch (OperationCanceledException) { return 130; }
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellation)
    {
        var options = Options.Parse(args);
        if (options is null)
        {
            output.WriteLine(Usage);
            return 64;
        }
        return options.Command == "eco" ? await EchoAsync(options, output, cancellation) : await MeasureAsync(options, output, cancellation);
    }

    internal const string Usage =
        "uso:\n" +
        "  screenflow-netbench eco --rendezvous wss://servidor/v1 [--porta 47821] [--horas 2]\n" +
        "  screenflow-netbench medir <convite> [--sondas 200] [--intervalo-ms 20] [--rajada-kib 2048] [--json] [--porta 0]";

    internal sealed record Options(string Command, string? Rendezvous, string? Invite, int Port, double Hours, int Probes, int IntervalMs, int BulkKib, bool Json)
    {
        public static Options? Parse(string[] args)
        {
            if (args.Length == 0 || args[0] is not ("eco" or "medir")) return null;
            string? rendezvous = null, invite = null;
            int port = args[0] == "eco" ? 47821 : 0, probes = 200, interval = 20, bulk = 2048;
            double hours = 2;
            var json = false;
            for (var i = 1; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new FormatException(args[i]);
                try
                {
                    switch (args[i])
                    {
                        case "--rendezvous": rendezvous = Next(); break;
                        case "--porta": port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--horas": hours = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--sondas": probes = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--intervalo-ms": interval = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--rajada-kib": bulk = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--json": json = true; break;
                        default:
                            if (args[0] == "medir" && invite is null && !args[i].StartsWith("--", StringComparison.Ordinal)) invite = args[i];
                            else return null;
                            break;
                    }
                }
                catch (FormatException) { return null; }
            }
            if (port is < 0 or > 65535 || probes is < 1 or > 10_000 || interval is < 1 or > 1000 || bulk is < 0 or > 65536 || hours is <= 0 or > 24) return null;
            if (args[0] == "eco" && !ScreenFlow.Core.PrivateNetwork.Invite.IsValidRendezvous(rendezvous)) return null;
            if (args[0] == "medir" && invite is null) return null;
            return new Options(args[0], rendezvous, invite, port, hours, probes, interval, bulk, json);
        }
    }

    private static IceSettings Settings() => new()
    {
        FallbackStun = Stun.DefaultServers.Select(s => s.Split(':')).Select(p => (p[0], int.Parse(p[1], CultureInfo.InvariantCulture))).ToList(),
    };

    private static async Task<int> EchoAsync(Options o, TextWriter output, CancellationToken cancellation)
    {
        using var signer = SpaceSigner.Create();
        var invites = new InviteBook();
        var now = DateTimeOffset.UtcNow;
        var created = invites.Create(now, TimeSpan.FromHours(o.Hours), 100, requiresApproval: false)
                      ?? throw new InvalidOperationException("Não foi possível criar o convite de medição.");
        var invite = new Invite(RandomNumberGenerator.GetBytes(16), created.Credential.Id, created.Credential.Secret, now.AddHours(o.Hours),
            signer.PublicKey, "Medição ScreenFlow", [], RequiresApproval: false, o.Rendezvous);
        using var mux = new IceTransport(new UdpDatagramTransport(o.Port));
        await using var host = new P2PHost(mux, signer,
            d => d.Signal.InviteId is { } id && d.Mac is { } mac && invites.VerifyOfferMac(id, d.MacCoveredBody, mac, DateTimeOffset.UtcNow),
            Settings(), new Uri(o.Rendezvous!));
        host.Changed += () => output.WriteLine($"[eco] sinalização: {(host.SignalingOnline ? "conectada" : "sem conexão")}; {host.ConnectedSessions}/{host.Sessions} negociação(ões) com caminho. {host.Status}");
        host.Start();
        output.WriteLine($"Eco escutando na porta UDP {mux.LocalEndPoint.Port}. Convite de medição (vale {o.Hours:0.#} h, não dá acesso a nenhuma rede):");
        output.WriteLine(Invite.LinkPrefix + invite.Encode(signer));
        output.WriteLine("Rode no outro PC: screenflow-netbench medir <convite>. Ctrl+C encerra.");
        await PathBench.EchoAsync(mux, cancellation);
        return 0;
    }

    private static async Task<int> MeasureAsync(Options o, TextWriter output, CancellationToken cancellation)
    {
        var token = InviteLink.ExtractToken(o.Invite);
        if (token is null || Invite.TryDecode(token, DateTimeOffset.UtcNow, out var invite) != InviteError.None || invite is null)
        {
            output.WriteLine("Convite inválido, vencido ou com assinatura errada.");
            return 65;
        }
        if (invite.Rendezvous is null)
        {
            output.WriteLine("O convite não tem servidor de sinalização: a medição precisa do P2P.");
            return 65;
        }
        using var signer = SpaceSigner.Create();
        using var mux = new IceTransport(new UdpDatagramTransport(o.Port));
        await using var guest = new P2PGuest(mux, signer, Settings());
        if (!o.Json) output.WriteLine($"Negociando P2P com {invite.HostFingerprint} via {new Uri(invite.Rendezvous).Host}…");
        var endpoints = await guest.FindAsync(invite, cancellation);
        var report = guest.Report;
        if (endpoints.Count == 0)
        {
            if (o.Json) output.WriteLine(JsonSerializer.Serialize(new { ok = false, stage = report.Stage.ToString(), text = report.Text, problems = report.Problems }));
            else
            {
                output.WriteLine($"Falhou na etapa: {NetworkTexts.Stage(report.Stage)}. {report.Text}");
                foreach (var problem in report.Problems ?? []) output.WriteLine("  - " + problem);
            }
            return 2;
        }
        var result = await PathBench.RunAsync(mux, endpoints[0], o.Probes, TimeSpan.FromMilliseconds(o.IntervalMs), o.BulkKib * 1024, cancellation);
        if (o.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                ok = true, path = result.Path.ToString(), relay = NetworkTexts.IsRelay(result.Path), nat4 = report.Ipv4Nat.ToString(), nat6 = report.Ipv6Nat.ToString(),
                sent = result.Sent, received = result.Received, lossPercent = result.LossPercent, rttMinMs = result.RttMinMs, rttP50Ms = result.RttP50Ms,
                rttP95Ms = result.RttP95Ms, rttMaxMs = result.RttMaxMs, jitterMs = result.JitterMs, throughputMbps = result.ThroughputMbps,
            }));
        }
        else
        {
            output.WriteLine($"NAT medido: IPv4 {NetworkTexts.Nat(report.Ipv4Nat)}; IPv6 {NetworkTexts.Nat(report.Ipv6Nat)}");
            output.Write(result.Describe());
        }
        return result.Received > 0 ? 0 : 3;
    }
}
