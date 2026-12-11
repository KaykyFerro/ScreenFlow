using System.Net;
using System.Security.Cryptography;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>Um protetor de segredos de mentira, mas autenticado (AES-GCM): a chave errada falha como o DPAPI de outra conta.</summary>
internal sealed class FakeProtector(string scheme = "teste", byte keyByte = 1) : ISecretProtector
{
    private readonly byte[] _key = Enumerable.Repeat(keyByte, 32).ToArray();
    public string Scheme => scheme;

    public byte[] Protect(byte[] data)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, data, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public byte[] Unprotect(byte[] data)
    {
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
        return plain;
    }
}

public sealed class StoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-net-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private NetworkStore Store(ISecretProtector? protector = null) => new(_dir, protector ?? new FakeProtector()) { AllowLoopback = true };

    [Fact]
    public void Identity_is_created_once_stored_encrypted_and_reloaded_unchanged()
    {
        var store = Store();
        using var first = store.LoadOrCreateIdentity();
        var privateKey = first.Export();
        var file = File.ReadAllBytes(Path.Combine(_dir, "identity.bin"));
        Assert.True(file.AsSpan().IndexOf(privateKey) < 0, "a chave privada não pode estar em texto puro no arquivo");

        using var second = Store().LoadOrCreateIdentity();
        Assert.Equal(first.PublicKey, second.PublicKey);
    }

    [Fact]
    public void Without_a_protector_the_identity_is_never_written_to_disk()
    {
        var store = new NetworkStore(_dir, null);
        Assert.False(store.CanPersistIdentity);
        using var a = store.LoadOrCreateIdentity();
        using var b = store.LoadOrCreateIdentity();
        Assert.False(File.Exists(Path.Combine(_dir, "identity.bin")));
        Assert.NotEqual(a.PublicKey, b.PublicKey);
    }

    [Fact]
    public void Identity_that_does_not_open_is_never_replaced_silently()
    {
        using var original = Store(new FakeProtector(keyByte: 1)).LoadOrCreateIdentity();
        var path = Path.Combine(_dir, "identity.bin");
        var before = File.ReadAllBytes(path);

        // Outra conta do Windows: mesmo esquema, chave diferente.
        var otherAccount = Store(new FakeProtector(keyByte: 2));
        Assert.Throws<IdentityUnreadableException>(otherAccount.LoadOrCreateIdentity);
        Assert.Equal(before, File.ReadAllBytes(path));

        // Outro esquema (arquivo de outro PC).
        var otherScheme = Store(new FakeProtector(scheme: "dpapi"));
        Assert.Throws<IdentityUnreadableException>(otherScheme.LoadOrCreateIdentity);
        Assert.Equal(before, File.ReadAllBytes(path));

        // Só depois do pedido explícito: o arquivo antigo é posto de lado (não apagado) e nasce outra identidade.
        otherAccount.ResetIdentity();
        Assert.Single(Directory.GetFiles(_dir, "identity.bin.sem-uso-*"));
        using var fresh = otherAccount.LoadOrCreateIdentity();
        Assert.NotEqual(original.PublicKey, fresh.PublicKey);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { (byte)'S', (byte)'F', (byte)'I', (byte)'D', (byte)'1', 200, 1 })]       // tamanho do esquema além do arquivo
    [InlineData(new byte[] { (byte)'S', (byte)'F', (byte)'I', (byte)'D', (byte)'1', 5, (byte)'t', (byte)'e', (byte)'s', (byte)'t', (byte)'e', 0, 0, 0 })]
    public void Corrupt_identity_files_fail_cleanly(byte[] content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "identity.bin"), content);
        Assert.Throws<IdentityUnreadableException>(Store().LoadOrCreateIdentity);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_dir, "identity.bin")));
    }

    [Fact]
    public void Host_settings_round_trip_and_reject_garbage()
    {
        var store = Store();
        Assert.Null(store.LoadHostSettings());
        var settings = new HostSettings("Meu grupo", RandomNumberGenerator.GetBytes(16), new Ipv4Prefix(0x0A4D0300, 24), 47900, DateTimeOffset.UtcNow);
        store.SaveHostSettings(settings);
        var loaded = store.LoadHostSettings()!;
        Assert.Equal("Meu grupo", loaded.NetworkName);
        Assert.Equal(settings.NetworkId, loaded.NetworkId);
        Assert.Equal(settings.Prefix, loaded.Prefix);
        Assert.Equal(47900, loaded.Port);

        foreach (var garbage in new[] { "{", "[]", "null", "{\"Port\":80}", "{\"Name\":\"x\",\"NetworkId\":\"zz\",\"Prefix\":\"10.0.0.0/24\",\"Port\":50000,\"Created\":\"2026-01-01T00:00:00Z\"}" })
        {
            File.WriteAllText(Path.Combine(_dir, "host.json"), garbage);
            Assert.Null(store.LoadHostSettings());
        }
        // Porta privilegiada não é aceita mesmo com o resto certo.
        store.SaveHostSettings(settings with { Port = 80 });
        Assert.Null(store.LoadHostSettings());
    }

    [Fact]
    public void Memberships_are_saved_capped_and_forgotten_without_the_secret()
    {
        var store = Store();
        using var host = SpaceSigner.Create();
        var now = DateTimeOffset.UtcNow;
        var ids = new List<byte[]>();
        for (var i = 0; i < NetworkStore.MaxMemberships + 3; i++)
        {
            var id = RandomNumberGenerator.GetBytes(16);
            ids.Add(id);
            store.SaveMembership(new GuestMembership(id, $"Rede {i}", host.PublicKey, [new IPEndPoint(IPAddress.Loopback, 50000 + i)], now.AddMinutes(i)));
        }
        var all = store.LoadMemberships();
        Assert.Equal(NetworkStore.MaxMemberships, all.Count);
        Assert.DoesNotContain(all, m => m.Key == Convert.ToHexString(ids[0]));      // a mais antiga saiu
        Assert.Contains(all, m => m.Key == Convert.ToHexString(ids[^1]));

        store.ForgetMembership(ids[^1]);
        Assert.DoesNotContain(store.LoadMemberships(), m => m.Key == Convert.ToHexString(ids[^1]));
        Assert.Equal(NetworkStore.MaxMemberships - 1, store.LoadMemberships().Count);

        // Nada parecido com um segredo de convite no arquivo: o convite de volta tem credencial zerada.
        var rejoin = all[0].ToRejoinInvite();
        Assert.All(rejoin.Secret, b => Assert.Equal(0, b));
        Assert.DoesNotContain("Secret", File.ReadAllText(Path.Combine(_dir, "guest.json")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Memberships_drop_invalid_entries_and_unusable_endpoints()
    {
        using var host = SpaceSigner.Create();
        var key = Convert.ToBase64String(host.PublicKey);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "guest.json"), $$"""
            [
              {"NetworkId":"{{id}}","Name":"ok","HostKey":"{{key}}","Endpoints":["203.0.113.5:47900","0.0.0.0:1","169.254.1.1:5","224.0.0.1:9","127.0.0.1:47900","lixo","203.0.113.6:0"],"Joined":"2026-01-01T00:00:00Z"},
              {"NetworkId":"curto","Name":"x","HostKey":"{{key}}","Endpoints":[],"Joined":"2026-01-01T00:00:00Z"},
              {"NetworkId":"{{id}}","Name":"y","HostKey":"AAAA","Endpoints":[],"Joined":"2026-01-01T00:00:00Z"}
            ]
            """);
        var strict = new NetworkStore(_dir, new FakeProtector());           // sem AllowLoopback: como no app
        var loaded = Assert.Single(strict.LoadMemberships());
        Assert.Equal([new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47900)], loaded.Endpoints);
    }

    [Fact]
    public void Invites_and_members_survive_a_restart_through_autosave()
    {
        var store = Store();
        var leases = new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24));
        var members = new MemberBook(leases);
        var invites = new InviteBook();
        using var guest = SpaceSigner.Create();
        string inviteId;
        using (store.AutoSave(invites, members))
        {
            var created = invites.Create(DateTimeOffset.UtcNow, TimeSpan.FromHours(1), 2, false)!.Value;
            inviteId = created.Info.Id;
            Assert.NotNull(members.Admit(guest.PublicKey, "Amigo", needsApproval: false, DateTimeOffset.UtcNow));
        }   // Dispose grava na hora

        var leases2 = new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24));
        var members2 = new MemberBook(leases2);
        var invites2 = new InviteBook();
        store.LoadInto(invites2);
        store.LoadInto(members2);
        Assert.Contains(invites2.List(), i => i.Id == inviteId);
        var restored = members2.Find(guest.PublicKey)!;
        Assert.Equal("Amigo", restored.Name);
        Assert.Equal(members.Find(guest.PublicKey)!.Lease, restored.Lease);
        Assert.Equal(restored.Lease, leases2.Find(restored.Id));        // o endereço não é dado a outra pessoa
    }

    [Fact]
    public async Task Autosave_coalesces_changes_and_writes_the_latest_state()
    {
        var store = Store();
        var members = new MemberBook(new LeaseTable(new Ipv4Prefix(0x0A4D0300, 24)));
        var invites = new InviteBook();
        using var saver = store.AutoSave(invites, members);
        for (var i = 0; i < 5; i++) invites.Create(DateTimeOffset.UtcNow, TimeSpan.FromHours(1), 1, false);
        Assert.True(await Wait.Until(() => File.Exists(Path.Combine(_dir, "invites.json")) && File.ReadAllText(Path.Combine(_dir, "invites.json")).Split("\"Id\"").Length - 1 == 5, 5000));
    }

    [Fact]
    public async Task Host_and_guest_restart_and_the_member_comes_back_without_the_invite()
    {
        var hostStore = new NetworkStore(Path.Combine(_dir, "host"), new FakeProtector(keyByte: 7)) { AllowLoopback = true };
        var guestStore = new NetworkStore(Path.Combine(_dir, "guest"), new FakeProtector(keyByte: 9)) { AllowLoopback = true };

        // ---- primeira vida: o host cria a rede e um convite de uso único; o convidado entra e lembra da rede ----
        var firstHost = HostNode.Start(hostStore);
        var invite = firstHost.NewInvite(maxUses: 1);
        uint leaseAddress;
        byte[] guestKey;
        await using (var firstGuest = GuestNode.Start(guestStore))
        {
            guestKey = firstGuest.Signer.PublicKey;
            var outcome = await firstGuest.Guest.ConnectAsync(invite, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(JoinOutcomeKind.Connected, outcome.Kind);
            leaseAddress = firstGuest.Guest.Lease!.LeaseAddress;
            guestStore.SaveMembership(new GuestMembership(invite.NetworkId, invite.NetworkName, invite.HostKey, invite.Endpoints, DateTimeOffset.UtcNow));
        }
        var hostKey = firstHost.Signer.PublicKey;
        await firstHost.DisposeAsync();

        // ---- segunda vida: processos novos, só com o que está no disco ----
        await using var secondHost = HostNode.Start(hostStore);
        Assert.Equal(hostKey, secondHost.Signer.PublicKey);                      // mesma identidade: os convites seguem valendo
        var memberships = guestStore.LoadMemberships();
        var saved = Assert.Single(memberships);
        await using var secondGuest = GuestNode.Start(guestStore);
        Assert.Equal(guestKey, secondGuest.Signer.PublicKey);

        var back = await secondGuest.Guest.ConnectAsync(saved.ToRejoinInvite(), TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(JoinOutcomeKind.Connected, back.Kind);
        Assert.Equal(leaseAddress, secondGuest.Guest.Lease!.LeaseAddress);             // o mesmo endereço de antes
        Assert.Equal(PathKind.Ipv4Direct, secondGuest.Guest.Path);

        // O convite de uso único continua gasto depois do reinício: outra pessoa não entra com ele.
        await using var stranger = GuestNode.Start(new NetworkStore(Path.Combine(_dir, "stranger"), new FakeProtector(keyByte: 3)) { AllowLoopback = true });
        var refused = await stranger.Guest.ConnectAsync(invite, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(JoinOutcomeKind.Refused, refused.Kind);
        Assert.Equal(JoinReason.InviteRejected, refused.Reason);

        // Quem nunca foi membro não entra com a credencial zerada do "voltar".
        var forged = saved.ToRejoinInvite();
        await using var impostor = GuestNode.Start(new NetworkStore(Path.Combine(_dir, "impostor"), new FakeProtector(keyByte: 4)) { AllowLoopback = true });
        var rejected = await impostor.Guest.ConnectAsync(forged, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(JoinOutcomeKind.Refused, rejected.Kind);
        Assert.Equal(JoinReason.InviteRejected, rejected.Reason);
    }

    [Fact]
    public async Task A_revoked_member_cannot_come_back_after_a_restart()
    {
        var hostStore = new NetworkStore(Path.Combine(_dir, "host"), new FakeProtector(keyByte: 7)) { AllowLoopback = true };
        var guestStore = new NetworkStore(Path.Combine(_dir, "guest"), new FakeProtector(keyByte: 9)) { AllowLoopback = true };
        var firstHost = HostNode.Start(hostStore);
        var invite = firstHost.NewInvite(maxUses: 3);
        await using (var guest = GuestNode.Start(guestStore))
        {
            Assert.Equal(JoinOutcomeKind.Connected, (await guest.Guest.ConnectAsync(invite, TimeSpan.FromSeconds(10), CancellationToken.None)).Kind);
            guestStore.SaveMembership(new GuestMembership(invite.NetworkId, invite.NetworkName, invite.HostKey, invite.Endpoints, DateTimeOffset.UtcNow));
            Assert.True(firstHost.Host.Revoke(Fingerprint.Id(guest.Signer.PublicKey)));
        }
        await firstHost.DisposeAsync();

        await using var secondHost = HostNode.Start(hostStore);
        await using var again = GuestNode.Start(guestStore);
        var outcome = await again.Guest.ConnectAsync(guestStore.LoadMemberships()[0].ToRejoinInvite(), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(JoinOutcomeKind.Refused, outcome.Kind);
        Assert.Equal(JoinReason.Revoked, outcome.Reason);
    }

    // ---- nós de teste que usam o armazenamento como o app usará ----

    private sealed class HostNode : IAsyncDisposable
    {
        public required NetworkHost Host { get; init; }
        public required SpaceSigner Signer { get; init; }
        public required IDisposable Saver { get; init; }
        public required UdpDatagramTransport Transport { get; init; }
        public required MemoryDevice Device { get; init; }

        public static HostNode Start(NetworkStore store)
        {
            var signer = store.LoadOrCreateIdentity();
            var settings = store.LoadHostSettings();
            var transport = new UdpDatagramTransport(settings?.Port ?? 0, allowIpv6: false);
            var port = transport.LocalEndPoint.Port;
            settings ??= new HostSettings("Rede restaurada", RandomNumberGenerator.GetBytes(16), new Ipv4Prefix(0x0A4D0300, 24), port, DateTimeOffset.UtcNow);
            store.SaveHostSettings(settings);
            var leases = new LeaseTable(settings.Prefix);
            var members = new MemberBook(leases);
            var invites = new InviteBook();
            store.LoadInto(invites);
            store.LoadInto(members);
            var saver = store.AutoSave(invites, members);
            var device = new MemoryDevice();
            var host = new NetworkHost(new HostOptions
            {
                Signer = signer, Transport = transport, Device = device, NetworkName = settings.NetworkName, NetworkId = settings.NetworkId,
                Leases = leases, Members = members, Invites = invites,
                Candidates = () => [new IPEndPoint(IPAddress.Loopback, port)], PingInterval = TimeSpan.FromMilliseconds(200),
            });
            host.Start();
            return new HostNode { Host = host, Signer = signer, Saver = saver, Transport = transport, Device = device };
        }

        public Invite NewInvite(int maxUses)
        {
            var created = Host.CreateInvite(TimeSpan.FromHours(1), maxUses, false)!.Value;
            Assert.Equal(InviteError.None, Invite.TryDecode(InviteLink.ExtractToken(created.Link)!, DateTimeOffset.UtcNow, out var decoded, allowLoopback: true));
            return decoded!;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            Saver.Dispose();
            Transport.Dispose();
        }
    }

    private sealed class GuestNode : IAsyncDisposable
    {
        public required NetworkGuest Guest { get; init; }
        public required SpaceSigner Signer { get; init; }
        public required SwitchableTransport Transport { get; init; }

        public static GuestNode Start(NetworkStore store)
        {
            var signer = store.LoadOrCreateIdentity();
            var transport = new SwitchableTransport();
            var device = new MemoryDevice();
            var guest = new NetworkGuest(new GuestOptions
            {
                Signer = signer, Transport = transport, CreateDevice = _ => device, DeviceName = "PC do convidado",
                LocalNetworks = () => [], PingInterval = TimeSpan.FromMilliseconds(200), HandshakeTimeout = TimeSpan.FromSeconds(2),
                EndpointStagger = TimeSpan.FromMilliseconds(50),
            });
            return new GuestNode { Guest = guest, Signer = signer, Transport = transport };
        }

        public async ValueTask DisposeAsync()
        {
            await Guest.DisposeAsync();
            Transport.Dispose();
        }
    }
}
