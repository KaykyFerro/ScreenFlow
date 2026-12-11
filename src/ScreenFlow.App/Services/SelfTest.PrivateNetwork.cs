using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using ScreenFlow.Infrastructure.PrivateNetwork;

namespace ScreenFlow.App.Services;

/// <summary>
/// (Rede privada) O adaptador Wintun de verdade: cria o dispositivo de rede, confere pelo efeito (endereço, MTU, nenhum
/// gateway, nenhuma rota padrão nova), manda um datagrama UDP de um socket comum para o endereço do "outro lado" e o vê
/// sair pelo Wintun, devolve uma resposta e a vê chegar no socket, e por fim remove o adaptador. Precisa de
/// administrador e da wintun.dll ao lado do app: sem isso fica como "Pulado" (nunca como passou) — e no CI
/// (<c>SCREENFLOW_REQUIRE_WINTUN=1</c>) a ausência já é falha.
/// </summary>
public static partial class SelfTest
{
    private const string PrivateNetworkAdapterName = "ScreenFlow Autoteste";
    private static readonly Guid PrivateNetworkAdapterGuid = new("5b0b1d5f-4c4e-4f55-9a0b-7a2d0f3d9c11");
    private const string PrivateNetworkOwn = "10.231.77.1";
    private const string PrivateNetworkPeer = "10.231.77.2";
    private const int PrivateNetworkPeerPort = 47990;
    private const int PrivateNetworkBurstPort = 47991;

    private static async Task<bool> PrivateNetworkTestAsync(Action<string> line)
    {
        var strict = Environment.GetEnvironmentVariable("SCREENFLOW_REQUIRE_WINTUN") == "1";
        bool Skip(string why)
        {
            line(strict ? $"FALHOU: Rede privada: {why}" : $"Pulado: Rede privada: {why}");
            return !strict;
        }

        using (var identity = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return Skip("criar o adaptador virtual precisa de administrador.");
        var refusal = WintunAdapter.Check();
        if (refusal is not null) return Skip(refusal);

        var exe = Environment.ProcessPath!;
        const string ruleName = "ScreenFlow autoteste rede virtual";
        var defaultsBefore = await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '0.0.0.0/0','::/0'");
        WintunAdapter? adapter = null;
        try
        {
            // O tráfego chega por uma interface de verdade, então o firewall do Windows decide: uma regra só para este
            // programa e só durante o teste (é o que o serviço da rede privada também fará, restrita ao prefixo).
            await PrivateNetworkToolAsync("netsh", $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow program=\"{exe}\" protocol=UDP profile=any");

            var clock = Stopwatch.StartNew();
            try
            {
                adapter = WintunAdapter.Create(new WintunOptions(PrivateNetworkAdapterName, PrivateNetworkAdapterGuid, IPAddress.Parse(PrivateNetworkOwn), 24, 1300));
            }
            catch (WintunUnavailableException unavailable)
            {
                return Skip($"o adaptador não pôde ser criado ({unavailable.Message}).");
            }
            line($"Rede privada: adaptador criado em {clock.Elapsed.TotalSeconds:0.0}s (driver Wintun {DriverText(WintunAdapter.DriverVersion)}).");

            // 1. Configuração conferida pelo efeito, lendo de volta o que o Windows tem.
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == PrivateNetworkAdapterName);
            if (nic is null) { line("FALHOU: Rede privada: o Windows não lista o adaptador criado."); return false; }
            var properties = nic.GetIPProperties();
            var unicast = properties.UnicastAddresses.FirstOrDefault(a => a.Address.Equals(IPAddress.Parse(PrivateNetworkOwn)));
            var ifIndex = properties.GetIPv4Properties().Index;
            // O "Mtu" do NetworkInterface é o da camada de enlace (65535 no Wintun); o que vale para o IPv4 é o NlMtu da interface IP.
            // Conferido por duas vias independentes: a nossa leitura (iphlpapi) e o Get-NetIPInterface do Windows.
            var mtu = adapter.EffectiveMtu;
            var mtuText = await PrivateNetworkToolAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"(Get-NetIPInterface -InterfaceIndex {ifIndex} -AddressFamily IPv4).NlMtu\"");
            var mtuByWindows = int.TryParse(mtuText.Trim(), out var parsed) ? parsed : -1;
            var gateways = properties.GatewayAddresses.Count;
            var prefixOk = unicast is not null && unicast.PrefixLength == 24;
            line($"Rede privada: configuração lida de volta: endereço {(unicast is null ? "AUSENTE" : $"{unicast.Address}/{unicast.PrefixLength}")}, MTU IPv4 {mtu} (Get-NetIPInterface: {mtuByWindows}; enlace: {properties.GetIPv4Properties().Mtu}), gateways {gateways}.");
            if (!prefixOk || mtu != 1300 || mtuByWindows != 1300 || gateways != 0)
            {
                line("FALHOU: Rede privada: endereço, MTU ou ausência de gateway não conferem.");
                return false;
            }

            // 2. Nenhuma rota padrão nova nem trocada; e as rotas que o adaptador tem são só as do prefixo dele.
            var defaultsDuring = await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '0.0.0.0/0','::/0'");
            var own = await PrivateNetworkRoutesAsync($"Get-NetRoute -InterfaceIndex {ifIndex} -AddressFamily IPv4");
            line($"Rede privada: rotas IPv4 do adaptador: {(own.Length == 0 ? "nenhuma" : string.Join(" | ", own))}.");
            var routesOk = defaultsBefore.SequenceEqual(defaultsDuring)
                && own.All(r => r.StartsWith("10.231.77.", StringComparison.Ordinal) || r.StartsWith("224.0.0.0/4", StringComparison.Ordinal) || r.StartsWith("255.255.255.255/32", StringComparison.Ordinal));
            if (!routesOk)
            {
                line($"FALHOU: Rede privada: a tabela de rotas mudou além do prefixo da rede virtual. Padrão antes: [{string.Join(" | ", defaultsBefore)}], com o adaptador: [{string.Join(" | ", defaultsDuring)}].");
                return false;
            }

            // 3. Ida e volta: socket comum -> Wintun -> resposta -> mesmo socket.
            using var socket = new UdpClient(new IPEndPoint(IPAddress.Parse(PrivateNetworkOwn), 0));
            var socketPort = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            var hello = Encoding.ASCII.GetBytes("ida do autoteste");
            await socket.SendAsync(hello, hello.Length, new IPEndPoint(IPAddress.Parse(PrivateNetworkPeer), PrivateNetworkPeerPort));
            var outgoing = await PrivateNetworkNextUdpAsync(adapter, p => p.DestinationPort == PrivateNetworkPeerPort, TimeSpan.FromSeconds(10));
            if (outgoing is null)
            {
                line("FALHOU: Rede privada: o datagrama enviado ao endereço da rede virtual não saiu pelo Wintun em 10 s.");
                return false;
            }
            var outOk = outgoing.Value.Source.Equals(IPAddress.Parse(PrivateNetworkOwn)) && outgoing.Value.Destination.Equals(IPAddress.Parse(PrivateNetworkPeer))
                && outgoing.Value.SourcePort == socketPort && outgoing.Value.Payload.AsSpan().SequenceEqual(hello);

            var answer = Encoding.ASCII.GetBytes("volta do autoteste");
            var reply = PrivateNetworkBuildUdp(IPAddress.Parse(PrivateNetworkPeer), IPAddress.Parse(PrivateNetworkOwn), PrivateNetworkPeerPort, socketPort, answer);
            var written = adapter.Write(reply);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            UdpReceiveResult received = default;
            var backOk = false;
            try
            {
                received = await socket.ReceiveAsync(wait.Token);
                backOk = received.Buffer.AsSpan().SequenceEqual(answer) && received.RemoteEndPoint.Address.Equals(IPAddress.Parse(PrivateNetworkPeer)) && received.RemoteEndPoint.Port == PrivateNetworkPeerPort;
            }
            catch (OperationCanceledException) { }
            line($"Rede privada: ida {(outOk ? "OK" : "FALHOU")} (pacote de {outgoing.Value.Length} bytes visto no Wintun), volta {(backOk ? "OK" : "FALHOU")} (escrita {(written ? "aceita" : "recusada")}).");
            if (!outOk || !written || !backOk) return false;

            // 4. Rajada: 500 datagramas de 1000 bytes têm de aparecer todos, na ordem em que o Windows os entregou.
            const int burst = 500;
            var seen = new HashSet<int>();
            using var burstCancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var collector = Task.Run(async () =>
            {
                var buffer = new byte[2048];
                while (seen.Count < burst)
                {
                    int length;
                    try { length = await adapter.ReadAsync(buffer, burstCancel.Token); }
                    catch (OperationCanceledException) { return; }
                    if (PrivateNetworkTryReadUdp(buffer.AsSpan(0, length), out var packet) && packet.DestinationPort == PrivateNetworkBurstPort && packet.Payload.Length == 1000)
                        seen.Add(BinaryPrimitives.ReadInt32BigEndian(packet.Payload));
                }
            });
            var datagram = new byte[1000];
            for (var i = 0; i < burst; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(datagram, i);
                await socket.SendAsync(datagram, datagram.Length, new IPEndPoint(IPAddress.Parse(PrivateNetworkPeer), PrivateNetworkBurstPort));
            }
            await Task.WhenAny(collector, Task.Delay(TimeSpan.FromSeconds(15)));
            burstCancel.Cancel();
            await collector;
            var burstOk = seen.Count == burst && adapter.DroppedInbound == 0;
            line($"Rede privada: rajada de {burst} datagramas de 1000 bytes: {seen.Count} chegaram ao Wintun, {adapter.DroppedInbound} descartados na fila. {(burstOk ? "OK" : "FALHOU")}.");
            if (!burstOk) return false;

            // 5. Remoção: o adaptador e a rota do prefixo somem, e as rotas padrão continuam as de antes.
            adapter.Dispose();
            adapter = null;
            var gone = await WaitAsync(() => NetworkInterface.GetAllNetworkInterfaces().All(n => n.Name != PrivateNetworkAdapterName), 10);
            var routesGone = (await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '10.231.77.0/24'")).Length == 0;
            var defaultsAfter = await PrivateNetworkRoutesAsync("Get-NetRoute -DestinationPrefix '0.0.0.0/0','::/0'");
            var cleanOk = gone && routesGone && defaultsBefore.SequenceEqual(defaultsAfter);
            line($"Rede privada: remoção: adaptador {(gone ? "saiu" : "AINDA EXISTE")}, rota do prefixo {(routesGone ? "saiu" : "AINDA EXISTE")}, rotas padrão {(defaultsBefore.SequenceEqual(defaultsAfter) ? "iguais às de antes" : "DIFERENTES")}.");
            if (!cleanOk) return false;

            line("Rede privada: adaptador Wintun, endereço, MTU, ida e volta, rajada e remoção: OK.");
            return true;
        }
        catch (Exception exception)
        {
            line($"FALHOU: Rede privada: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
        finally
        {
            adapter?.Dispose();
            await PrivateNetworkToolAsync("netsh", $"advfirewall firewall delete rule name=\"{ruleName}\"");
        }
    }

    private static string DriverText(uint version) => version == 0 ? "?" : $"{version >> 16}.{version & 0xFFFF}";

    // ───────────── pacotes IPv4/UDP (só para o teste) ─────────────

    private readonly record struct PrivateNetworkUdp(IPAddress Source, IPAddress Destination, int SourcePort, int DestinationPort, byte[] Payload, int Length);

    private static bool PrivateNetworkTryReadUdp(ReadOnlySpan<byte> packet, out PrivateNetworkUdp udp)
    {
        udp = default;
        if (packet.Length < 28 || packet[0] != 0x45 || packet[9] != 17) return false;
        var total = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (total > packet.Length || total < 28) return false;
        var source = new IPAddress(packet.Slice(12, 4));
        var destination = new IPAddress(packet.Slice(16, 4));
        var segment = packet.Slice(20, total - 20);
        var length = BinaryPrimitives.ReadUInt16BigEndian(segment[4..]);
        if (length < 8 || length > segment.Length) return false;
        udp = new PrivateNetworkUdp(source, destination, BinaryPrimitives.ReadUInt16BigEndian(segment), BinaryPrimitives.ReadUInt16BigEndian(segment[2..]), segment.Slice(8, length - 8).ToArray(), total);
        return true;
    }

    private static byte[] PrivateNetworkBuildUdp(IPAddress source, IPAddress destination, int sourcePort, int destinationPort, byte[] payload)
    {
        var total = 20 + 8 + payload.Length;
        var packet = new byte[total];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)total);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), 0x4000); // não fragmentar
        packet[8] = 64;
        packet[9] = 17;
        source.TryWriteBytes(packet.AsSpan(12, 4), out _);
        destination.TryWriteBytes(packet.AsSpan(16, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), PrivateNetworkChecksum(packet.AsSpan(0, 20), 0));
        var segment = packet.AsSpan(20);
        BinaryPrimitives.WriteUInt16BigEndian(segment, (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(segment[2..], (ushort)destinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(segment[4..], (ushort)(8 + payload.Length));
        payload.CopyTo(segment[8..]);
        // Pseudo-cabeçalho: origem, destino, zero, protocolo, comprimento do UDP.
        uint pseudo = 0;
        for (var i = 12; i < 20; i += 2) pseudo += BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(i));
        pseudo += 17u + (uint)segment.Length;
        var checksum = PrivateNetworkChecksum(segment, pseudo);
        BinaryPrimitives.WriteUInt16BigEndian(segment[6..], checksum == 0 ? (ushort)0xFFFF : checksum);
        return packet;
    }

    private static ushort PrivateNetworkChecksum(ReadOnlySpan<byte> data, uint seed)
    {
        var sum = seed;
        for (var i = 0; i + 1 < data.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
        if ((data.Length & 1) != 0) sum += (uint)(data[^1] << 8);
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    /// <summary>Lê do Wintun até aparecer um UDP IPv4 que combine (o resto, como o ruído de IPv6, é ignorado).</summary>
    private static async Task<PrivateNetworkUdp?> PrivateNetworkNextUdpAsync(WintunAdapter adapter, Func<PrivateNetworkUdp, bool> match, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        var buffer = new byte[2048];
        try
        {
            while (true)
            {
                var length = await adapter.ReadAsync(buffer, cancel.Token);
                if (PrivateNetworkTryReadUdp(buffer.AsSpan(0, length), out var packet) && match(packet)) return packet;
            }
        }
        catch (OperationCanceledException) { return null; }
    }

    // ───────────── ferramentas do Windows (só para o teste) ─────────────

    private static async Task<string> PrivateNetworkToolAsync(string file, string arguments)
    {
        var info = new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(cancel.Token); }
        catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        return await output + await error;
    }

    /// <summary>Linhas "prefixo via próximo-salto (interface N, métrica M)" de um Get-NetRoute, ordenadas.</summary>
    private static async Task<string[]> PrivateNetworkRoutesAsync(string command)
    {
        var script = $"{command} -ErrorAction SilentlyContinue | ForEach-Object {{ '{{0}} via {{1}} (if {{2}}, metric {{3}})' -f $_.DestinationPrefix, $_.NextHop, $_.InterfaceIndex, $_.RouteMetric }}";
        var output = await PrivateNetworkToolAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();
    }
}
