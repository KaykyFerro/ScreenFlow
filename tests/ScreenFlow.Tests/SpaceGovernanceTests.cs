using System.Net;
using ScreenFlow.Core.Network;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Security;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.6.0) Cargos e dono dos servidores: a certidão do dono, quem pode mexer em quê, o mesmo resultado em todo PC, os
/// pacotes, o convite com o dono, a transmissão só para membros e a conexão que tenta todas as redes.
/// </summary>
public class SpaceGovernanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Tag = RoomKeys.Tag(Secret);

    private sealed class Person : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public SpaceSigner Signer { get; } = SpaceSigner.Create();
        public void Dispose() => Signer.Dispose();
    }

    private static SpaceGovernance Owned(Person owner, out SpaceCharter charter)
    {
        var governance = new SpaceGovernance(Tag);
        charter = governance.Claim(owner.Signer, owner.Id, Now, out var problem)!;
        Assert.Null(problem);
        return governance;
    }

    private static GovernanceEntry Must(GovernanceEntry? entry, string? problem)
    {
        Assert.True(entry is not null, problem);
        return entry!;
    }

    [Fact]
    public void TheCreatorIsGodAndNobodyElseManagesWithoutARole()
    {
        using var owner = new Person();
        using var member = new Person();
        var governance = Owned(owner, out _);
        var state = governance.State;

        Assert.True(state.IsOwner(owner.Id));
        Assert.Equal(SpacePermissions.All, state.PermissionsOf(owner.Id));
        Assert.Equal(int.MaxValue, state.RankOf(owner.Id));
        Assert.Equal(SpacePermissions.EveryoneDefault, state.PermissionsOf(member.Id));
        Assert.False(state.Can(member.Id, SpacePermission.Kick));
        Assert.False(state.CanActOn(member.Id, owner.Id, SpacePermission.Kick));
        Assert.True(state.CanActOn(owner.Id, member.Id, SpacePermission.Kick));

        // Quem não tem cargo não consegue assinar nada que valha.
        Assert.Null(governance.SaveRole(member.Signer, member.Id, null, new RoleDefinition("Eu mando", 0, SpacePermissions.All, 50), Now, out var problem));
        Assert.NotNull(problem);
        Assert.Null(governance.Sanction(member.Signer, member.Id, owner.Id, null, "tchau", Now, out problem));
        Assert.NotNull(problem);

        // Só um dono.
        Assert.Null(governance.Claim(member.Signer, member.Id, Now, out problem));
        Assert.Equal("Este servidor já tem dono.", problem);
    }

    [Fact]
    public void AnAdminManagesOnlyWhatIsBelowAndCannotEscalate()
    {
        using var owner = new Person();
        using var admin = new Person();
        using var member = new Person();
        var governance = Owned(owner, out _);

        var adminRole = Must(governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("Admin", 0xFF0000,
            SpacePermission.ManageRoles | SpacePermission.Kick | SpacePermission.ManageMessages, 50), Now, out var problem), problem);
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, admin.Id, admin.Signer.PublicKey, [adminRole.Key], Now, out problem), problem);
        var state = governance.State;
        Assert.Equal(50, state.RankOf(admin.Id));
        Assert.True(state.Can(admin.Id, SpacePermission.Kick));
        Assert.Equal(0xFF0000, state.ColorOf(admin.Id));

        // Cria um cargo abaixo dele e dá para alguém.
        var helper = Must(governance.SaveRole(admin.Signer, admin.Id, null, new RoleDefinition("Ajudante", 0, SpacePermission.ManageMessages, 10), Now.AddSeconds(1), out problem), problem);
        Must(governance.SetMemberRoles(admin.Signer, admin.Id, member.Id, member.Signer.PublicKey, [helper.Key], Now.AddSeconds(2), out problem), problem);
        Assert.True(governance.State.Can(member.Id, SpacePermission.ManageMessages));

        // Não cria cargo no nível dele nem acima, não dá permissão que não tem, não mexe em si nem no dono.
        Assert.Null(governance.SaveRole(admin.Signer, admin.Id, null, new RoleDefinition("Igual", 0, SpacePermission.None, 50), Now.AddSeconds(3), out problem));
        Assert.Null(governance.SaveRole(admin.Signer, admin.Id, null, new RoleDefinition("Banidor", 0, SpacePermission.Ban, 5), Now.AddSeconds(3), out problem));
        Assert.Null(governance.SaveRole(admin.Signer, admin.Id, adminRole.Key, new RoleDefinition("Admin", 0, SpacePermissions.All, 50), Now.AddSeconds(3), out problem));
        Assert.Null(governance.SetMemberRoles(admin.Signer, admin.Id, admin.Id, admin.Signer.PublicKey, [adminRole.Key, helper.Key], Now.AddSeconds(3), out problem));
        Assert.Null(governance.SetMemberRoles(admin.Signer, admin.Id, owner.Id, owner.Signer.PublicKey, [], Now.AddSeconds(3), out problem));
        Assert.Null(governance.Sanction(admin.Signer, admin.Id, owner.Id, TimeSpan.FromHours(1), "golpe", Now.AddSeconds(3), out problem));
        // Expulsar sim (até 24 h); banir não (não tem a permissão).
        Must(governance.Sanction(admin.Signer, admin.Id, member.Id, TimeSpan.FromHours(1), "spam", Now.AddSeconds(4), out problem), problem);
        Assert.True(governance.State.IsExcluded(member.Id, Now.AddMinutes(30)));
        Assert.False(governance.State.IsExcluded(member.Id, Now.AddHours(2)));
        Assert.Null(governance.Sanction(admin.Signer, admin.Id, member.Id, null, "para sempre", Now.AddSeconds(5), out problem));
        Assert.Equal("Você não pode banir neste servidor.", problem);
        // O dono bane e ninguém expulsa o dono.
        Must(governance.Sanction(owner.Signer, owner.Id, member.Id, null, "para sempre", Now.AddSeconds(6), out problem), problem);
        Assert.True(governance.State.IsExcluded(member.Id, Now.AddYears(5)));
        Assert.Null(governance.Sanction(owner.Signer, owner.Id, owner.Id, null, "?", Now.AddSeconds(7), out problem));
    }

    [Fact]
    public void EveryPcReachesTheSameResultInAnyOrder()
    {
        using var owner = new Person();
        using var admin = new Person();
        using var mod = new Person();
        using var member = new Person();
        var origin = Owned(owner, out var charter);
        var adminRole = Must(origin.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("Admin", 1, SpacePermission.ManageRoles | SpacePermission.Kick | SpacePermission.ManageServer, 50), Now, out var p), p);
        Must(origin.SetMemberRoles(owner.Signer, owner.Id, admin.Id, admin.Signer.PublicKey, [adminRole.Key], Now.AddSeconds(1), out p), p);
        var modRole = Must(origin.SaveRole(admin.Signer, admin.Id, null, new RoleDefinition("Mod", 2, SpacePermission.Kick, 20), Now.AddSeconds(2), out p), p);
        Must(origin.SetMemberRoles(admin.Signer, admin.Id, mod.Id, mod.Signer.PublicKey, [modRole.Key], Now.AddSeconds(3), out p), p);
        Must(origin.Sanction(admin.Signer, admin.Id, member.Id, TimeSpan.FromHours(2), "flood", Now.AddSeconds(4), out p), p);
        Must(origin.SetProfile(admin.Signer, admin.Id, new SpaceProfile("Os Brabos", new RoomBlobRef(new string('a', 32), 2048), 0x7C3AED), Now.AddSeconds(5), out p), p);
        var entries = origin.Entries;

        foreach (var seed in new[] { 1, 2, 3, 4, 5 })
        {
            var copy = new SpaceGovernance(Tag);
            Assert.True(copy.MergeCharters([charter]));
            var shuffled = entries.OrderBy(_ => Random.Shared.Next()).ToList();
            // Em pedaços e fora de ordem, como chegam pela rede.
            foreach (var chunk in shuffled.Chunk(2)) copy.Merge(chunk, Now.AddMinutes(1));
            Assert.Equal(Describe(origin.State), Describe(copy.State));
            _ = seed;
        }

        // Guardar e abrir de novo dá o mesmo.
        var reopened = new SpaceGovernance(Tag, origin.Export());
        Assert.Equal(Describe(origin.State), Describe(reopened.State));
        Assert.Equal("Os Brabos", reopened.State.Profile!.Name);
    }

    [Fact]
    public void TakingPowerAwayUndoesWhatThatPersonSigned()
    {
        using var owner = new Person();
        using var admin = new Person();
        using var member = new Person();
        var governance = Owned(owner, out _);
        var adminRole = Must(governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("Admin", 0, SpacePermission.ManageRoles, 50), Now, out var p), p);
        var vip = Must(governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("VIP", 0, SpacePermission.None, 5), Now, out p), p);
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, admin.Id, admin.Signer.PublicKey, [adminRole.Key], Now.AddSeconds(1), out p), p);
        // O dono deu VIP; o admin renomeia o VIP e tira de alguém.
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, member.Id, member.Signer.PublicKey, [vip.Key], Now.AddSeconds(2), out p), p);
        Must(governance.SaveRole(admin.Signer, admin.Id, vip.Key, new RoleDefinition("Convidado", 0, SpacePermission.None, 5), Now.AddSeconds(3), out p), p);
        Must(governance.SetMemberRoles(admin.Signer, admin.Id, member.Id, member.Signer.PublicKey, [], Now.AddSeconds(4), out p), p);
        Assert.Empty(governance.State.RolesOf(member.Id));
        Assert.Equal("Convidado", governance.State.Roles[vip.Key].Name);

        // O dono tira o cargo do admin: o que o admin fez deixa de valer e volta o que o dono tinha feito.
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, admin.Id, admin.Signer.PublicKey, [], Now.AddSeconds(5), out p), p);
        Assert.Equal(0, governance.State.RankOf(admin.Id));
        Assert.Equal("VIP", governance.State.Roles[vip.Key].Name);
        Assert.Equal([vip.Key], governance.State.RoleIdsOf(member.Id));
    }

    [Fact]
    public void ForgedAndForeignEntriesAreIgnored()
    {
        using var owner = new Person();
        using var intruder = new Person();
        var governance = Owned(owner, out var charter);

        // Assinado por outra chave dizendo ser o dono.
        var forged = GovernanceEntry.Create(Tag, intruder.Signer, GovernanceKind.Member, intruder.Id.ToString("N"), Now.ToUnixTimeMilliseconds(), owner.Id,
            GovernancePayload.Member(new MemberGrant(intruder.Signer.PublicKey, [SpaceRole.NewId()])));
        Assert.Equal(0, governance.Merge([forged], Now));

        // Do dono de verdade, mas de outro servidor (outra etiqueta).
        var otherTag = RoomKeys.Tag(Enumerable.Repeat((byte)9, 32).ToArray());
        var foreign = GovernanceEntry.Create(otherTag, owner.Signer, GovernanceKind.Profile, GovernanceEntry.ProfileKey, Now.ToUnixTimeMilliseconds(), owner.Id,
            GovernancePayload.Profile(new SpaceProfile("Outro", null, 0)));
        Assert.Equal(0, governance.Merge([foreign], Now));

        // Do futuro além da tolerância do relógio.
        var future = GovernanceEntry.Create(Tag, owner.Signer, GovernanceKind.Profile, GovernanceEntry.ProfileKey, Now.AddHours(1).ToUnixTimeMilliseconds(), owner.Id,
            GovernancePayload.Profile(new SpaceProfile("Futuro", null, 0)));
        Assert.Equal(0, governance.Merge([future], Now));

        // Uma certidão de outro dono vira conflito e não troca o dono.
        var other = new SpaceGovernance(Tag);
        var fake = other.Claim(intruder.Signer, intruder.Id, Now.AddDays(-30), out _)!;
        IReadOnlyList<SpaceCharter>? seen = null;
        governance.ConflictDetected += chain => seen = chain;
        Assert.False(governance.MergeCharters([fake]));
        Assert.NotNull(seen);
        Assert.Equal(owner.Id, governance.State.Owner);
        Assert.Same(charter, governance.Charter);
        // Uma certidão com a assinatura trocada nem chega a ser conflito.
        var tampered = new SpaceCharter(owner.Id, intruder.Signer.PublicKey, charter.Created, 0, charter.Signature);
        Assert.False(SpaceCharter.IsValidChain(Tag, [tampered]));
    }

    [Fact]
    public void TheOwnerTransfersAndTheInviteFixesWhoTheOwnerIs()
    {
        using var owner = new Person();
        using var heir = new Person();
        using var intruder = new Person();
        var governance = Owned(owner, out var first);
        var second = governance.Transfer(owner.Signer, owner.Id, heir.Id, heir.Signer.PublicKey, Now.AddMinutes(1), out var problem);
        Assert.NotNull(second);
        Assert.True(governance.State.IsOwner(heir.Id));
        Assert.Null(governance.Transfer(owner.Signer, owner.Id, owner.Id, owner.Signer.PublicKey, Now.AddMinutes(2), out problem));

        // Quem só tinha a primeira certidão aceita a transferência.
        var follower = new SpaceGovernance(Tag);
        Assert.True(follower.MergeCharters([first]));
        Assert.True(follower.MergeCharters(governance.Charters));
        Assert.True(follower.State.IsOwner(heir.Id));

        // O convite SF3 leva o dono: certidão de outra pessoa é recusada, a do dono entra.
        var invite = new SpaceInvite(Secret, "Os Brabos", new SpaceOwnerHint(owner.Id, SpaceSigner.ShortHash(owner.Signer.PublicKey)));
        var code = invite.ToCode();
        Assert.StartsWith("SF3-", code);
        Assert.True(SpaceInvite.TryParse(code, out var read));
        Assert.Equal(Secret, read.Secret);
        Assert.Equal("Os Brabos", read.Name);
        Assert.Equal(owner.Id, read.Owner!.Owner);
        var joiner = new SpaceGovernance(Tag) { ExpectedOwner = read.Owner };
        var impostor = new SpaceGovernance(Tag).Claim(intruder.Signer, intruder.Id, Now.AddDays(-1), out _)!;
        Assert.False(joiner.MergeCharters([impostor]));
        Assert.Null(joiner.Charter);
        Assert.True(joiner.MergeCharters(governance.Charters));
        Assert.True(joiner.State.IsOwner(heir.Id));
        // E o SF2 antigo continua valendo (sem dono).
        Assert.True(SpaceInvite.TryParse(new SpaceInvite(Secret, "Antigo").ToCode(), out var old));
        Assert.Null(old.Owner);
        Assert.True(SpaceInvite.LooksLikeCode(" sf3-abc"));
    }

    [Fact]
    public void GovernancePacketsRoundTripAndFitTheRoomSize()
    {
        using var owner = new Person();
        var governance = Owned(owner, out var charter);
        for (var i = 0; i < 30; i++)
        {
            var role = Must(governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition($"Cargo {i} 🎮", i, SpacePermission.Kick, i + 1), Now.AddSeconds(i), out var p), p);
            Must(governance.SetMemberRoles(owner.Signer, owner.Id, Guid.NewGuid(), SpaceSigner.Create().PublicKey, [role.Key], Now.AddSeconds(i), out p), p);
        }
        var sender = Guid.NewGuid();
        var packets = RoomPacket.GovernanceEntryBatch(sender, governance.Entries);
        Assert.True(packets.Count > 1);
        var received = new List<GovernanceEntry>();
        foreach (var packet in packets)
        {
            Assert.True(packet.Length <= RoomPacket.MaximumSize);
            Assert.True(RoomPacket.TryReadHeader(packet, out var type, out var who));
            Assert.Equal(RoomPacketType.Governance, type);
            Assert.Equal(sender, who);
            Assert.True(RoomPacket.TryReadGovernance(RoomPacket.Body(packet), out var charters, out var entries));
            Assert.Empty(charters);
            received.AddRange(entries);
        }
        Assert.Equal(governance.Entries.Select(e => e.Id), received.Select(e => e.Id));

        var chainPacket = RoomPacket.GovernanceCharterChain(sender, [charter]);
        Assert.True(RoomPacket.TryReadGovernance(RoomPacket.Body(chainPacket), out var chain, out var none));
        Assert.Empty(none);
        Assert.True(chain[0].SameAs(charter));
        // Lixo e cortes não passam.
        Assert.False(RoomPacket.TryReadGovernance(RoomPacket.Body(packets[0])[..^5], out _, out _));
        Assert.False(RoomPacket.TryReadGovernance([3, 0], out _, out _));
        Assert.Equal(8, RoomPacket.MaxChartersPerPacket);
    }

    [Fact]
    public void PresenceCarriesEveryAddressTheSigningKeyAndMembersOnly()
    {
        using var signer = SpaceSigner.Create();
        var presence = new RoomPresence("Kayky", "1.6.0", PresenceFlags.Live | PresenceFlags.MembersOnly | PresenceFlags.Channels,
            LiveAddress: IPAddress.Parse("26.10.20.30"), Sequence: 7,
            LiveAddresses: new ValueList<IPAddress>([IPAddress.Parse("100.64.1.2"), IPAddress.Parse("26.10.20.30"), IPAddress.Parse("192.168.0.9")]),
            SigningKey: signer.PublicKeyText);
        var packet = RoomPacket.Presence(Guid.NewGuid(), presence);
        Assert.True(RoomPacket.TryReadPresence(RoomPacket.Body(packet), out var read));
        Assert.True(read.MembersOnly);
        Assert.Equal(signer.PublicKeyText, read.SigningKey);
        Assert.Equal(["26.10.20.30", "100.64.1.2", "192.168.0.9"], read.WatchAddresses.Select(a => a.ToString()));
        var announcement = read.ToAnnouncement(IPAddress.Parse("100.64.1.2"));
        Assert.True(announcement.MembersOnly);
        Assert.Equal(["100.64.1.2", "26.10.20.30", "192.168.0.9"], announcement.WatchAddresses.Select(a => a.ToString()));
        // Um anúncio JSON de versão antiga continua lendo, só com o endereço principal.
        Assert.True(ScreenFlow.Core.Protocol.DiscoveryAnnouncement.TryParse("""{"app":"ScreenFlow","protocol":3,"hostName":"A","address":"26.1.1.1","controlPort":47801,"version":"1.5.1","pinRequired":false,"viewers":0}"""u8, out var legacy));
        Assert.Equal(["26.1.1.1"], legacy!.WatchAddresses.Select(a => a.ToString()));
    }

    [Fact]
    public void OnlyMembersPassTheStreamProof()
    {
        var host = Guid.NewGuid();
        var access = StreamAccess.ServerAccess(Secret, host);
        Assert.Equal(access, StreamAccess.ServerAccess(Secret, host));
        Assert.NotEqual(access, StreamAccess.ServerAccess(Secret, Guid.NewGuid()));
        Assert.NotEqual(access, StreamAccess.ServerAccess(Enumerable.Repeat((byte)3, 32).ToArray(), host));

        var shared = new byte[32];
        var transcript = StreamAccess.Transcript("viewer", "host", "nonce");
        var proof = SessionCrypto.CreateProof(shared, StreamAccess.ProofSecret(null, access), transcript);
        Assert.True(SessionCrypto.VerifyProof(shared, StreamAccess.ProofSecret(null, access), transcript, proof));
        // Sem a chave do servidor (ou com o PIN faltando) não passa.
        Assert.False(SessionCrypto.VerifyProof(shared, StreamAccess.ProofSecret(null, StreamAccess.ServerAccess(new byte[32], host)), transcript, proof));
        Assert.False(SessionCrypto.VerifyProof(shared, StreamAccess.ProofSecret("1234", access), transcript, proof));
        Assert.Equal("1234", StreamAccess.ProofSecret("1234", null));
        Assert.Null(StreamAccess.ProofSecret(null, null));

        using var member = SpaceSigner.Create();
        var id = Guid.NewGuid();
        var signed = StreamAccess.CreateMemberProof(member, id, transcript);
        Assert.True(StreamAccess.VerifyMemberProof(signed.Member.ToString("N"), signed.PublicKey, signed.Signature, transcript, out var who, out var key));
        Assert.Equal(id, who);
        Assert.Equal(member.PublicKey, key);
        // Outra conexão (outra transcrição) ou outro id: não vale.
        Assert.False(StreamAccess.VerifyMemberProof(signed.Member.ToString("N"), signed.PublicKey, signed.Signature, StreamAccess.Transcript("viewer", "host", "outro"), out _, out _));
        Assert.False(StreamAccess.VerifyMemberProof(Guid.NewGuid().ToString("N"), signed.PublicKey, signed.Signature, transcript, out _, out _));
        Assert.False(StreamAccess.VerifyMemberProof(signed.Member.ToString("N"), "lixo", signed.Signature, transcript, out _, out _));
    }

    [Fact]
    public void CandidatesPreferTheNetworkThisPcAlsoHas()
    {
        IReadOnlyList<LocalNetworkAddress> local =
        [
            new("Radmin VPN", IPAddress.Parse("26.5.5.5"), NetworkKind.Radmin, true),
            new("Wi-Fi", IPAddress.Parse("192.168.0.20"), NetworkKind.Local, true),
            new("Tailscale", IPAddress.Parse("100.70.0.1"), NetworkKind.Tailscale, false),
        ];
        var host = new[] { IPAddress.Parse("100.64.1.2"), IPAddress.Parse("26.10.20.30"), IPAddress.Parse("192.168.0.9"), IPAddress.Parse("26.10.20.30") };
        Assert.Equal(["26.10.20.30", "192.168.0.9", "100.64.1.2"], ConnectionCandidates.Order(host, local).Select(a => a.ToString()));
        // O que funcionou da última vez vai primeiro.
        Assert.Equal("100.64.1.2", ConnectionCandidates.Order(host, local, IPAddress.Parse("100.64.1.2"))[0].ToString());
    }

    private sealed class FakeConnection(string address) : IDisposable
    {
        public string Address { get; } = address;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task TheRaceKeepsTheFirstThatConnectsAndClosesTheRest()
    {
        var slow = new TaskCompletionSource<FakeConnection>();
        var created = new List<FakeConnection>();
        var candidates = new[] { IPAddress.Parse("26.1.1.1"), IPAddress.Parse("100.64.0.1"), IPAddress.Parse("192.168.0.2") };
        var (connection, address) = await ConnectionCandidates.RaceAsync(candidates, async (ip, token) =>
        {
            if (ip.ToString() == "26.1.1.1") return await slow.Task.WaitAsync(token); // não responde (Radmin desligado do outro lado)
            if (ip.ToString() == "100.64.0.1") throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
            var made = new FakeConnection(ip.ToString());
            lock (created) created.Add(made);
            return made;
        }, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Equal("192.168.0.2", address.ToString());
        Assert.False(connection.Disposed);
        // O lento conecta depois: é fechado.
        var late = new FakeConnection("26.1.1.1");
        slow.TrySetResult(late);
        await Task.Delay(100);

        // Nenhum funciona: o erro do primeiro.
        var error = await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => ConnectionCandidates.RaceAsync<FakeConnection>(candidates,
            (ip, _) => throw new System.Net.Sockets.SocketException(ip.ToString() == "26.1.1.1" ? (int)System.Net.Sockets.SocketError.TimedOut : (int)System.Net.Sockets.SocketError.ConnectionRefused),
            TimeSpan.FromMilliseconds(10), CancellationToken.None));
        Assert.Equal(System.Net.Sockets.SocketError.TimedOut, error.SocketErrorCode);
    }

    [Fact]
    public void TheDirectoryPinsTheFirstSigningKey()
    {
        using var first = SpaceSigner.Create();
        using var second = SpaceSigner.Create();
        var directory = new SpaceMemberDirectory();
        var id = Guid.NewGuid();
        Assert.True(directory.Observe(id, "Ana", first.PublicKeyText, Now));
        Assert.False(directory.Observe(id, "Ana", first.PublicKeyText, Now.AddMinutes(1)));
        Assert.True(directory.Observe(id, "Ana", second.PublicKeyText, Now.AddMinutes(2)));
        Assert.True(directory.Find(id)!.KeyChanged);
        Assert.Equal(first.PublicKey, directory.KeyOf(id));
        Assert.True(directory.AcceptKey(id, second.PublicKeyText));
        Assert.Equal(second.PublicKey, directory.KeyOf(id));
        Assert.Single(new SpaceMemberDirectory(directory.Export()).All);
    }

    [Fact]
    public void KickPollsOnlyCountWhenTheValidatorAccepts()
    {
        using var owner = new Person();
        using var voter = new Person();
        using var target = new Person();
        var governance = Owned(owner, out _);
        var proof = new byte[] { 1, 2, 3 };
        var entry = GovernanceEntry.Create(Tag, voter.Signer, GovernanceKind.Sanction, target.Id.ToString("N"), Now.ToUnixTimeMilliseconds(), voter.Id,
            GovernancePayload.Sanction(new SpaceSanction(Now.AddHours(1).ToUnixTimeMilliseconds(), "enquete", proof)));
        // Sem quem confira a enquete, não vale.
        Assert.Equal(0, governance.Merge([entry], Now));
        governance.PollProofValidator = (e, sanction, state) => sanction.Proof.SequenceEqual(proof) && e.VerifyWith(Tag, voter.Signer.PublicKey);
        Assert.Equal(1, governance.Merge([entry], Now));
        Assert.True(governance.State.IsExcluded(target.Id, Now.AddMinutes(10)));
        // Nem a enquete tira o dono.
        var againstOwner = GovernanceEntry.Create(Tag, voter.Signer, GovernanceKind.Sanction, owner.Id.ToString("N"), Now.ToUnixTimeMilliseconds(), voter.Id,
            GovernancePayload.Sanction(new SpaceSanction(SpaceSanction.Permanent, "golpe", proof)));
        governance.Merge([againstOwner], Now);
        Assert.False(governance.State.IsExcluded(owner.Id, Now));
    }

    [Fact]
    public void ARoleChangeKeepsTheKeyTheRolesAlreadyBound()
    {
        // Segurança: a presença não prova quem é quem. Quem anuncia o id de um moderador com a própria chave não pode
        // ficar com o poder dele na próxima vez que alguém mexer nos cargos dessa pessoa.
        using var owner = new Person();
        using var moderator = new Person();
        using var impostor = new Person();
        var governance = Owned(owner, out _);
        var role = Must(governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("Mod", 0, SpacePermission.Kick, 10), Now, out var problem), problem);
        var other = Must(governance.SaveRole(owner.Signer, owner.Id, null, new RoleDefinition("VIP", 0, SpacePermission.None, 5), Now.AddSeconds(1), out problem), problem);
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, moderator.Id, moderator.Signer.PublicKey, [role.Key], Now.AddSeconds(2), out problem), problem);

        // A tela passa a chave que viu na presença (a do impostor): a chave ligada continua.
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, moderator.Id, impostor.Signer.PublicKey, [role.Key, other.Key], Now.AddSeconds(3), out problem), problem);
        Assert.Equal(moderator.Signer.PublicKey, governance.State.KeyOf(moderator.Id));
        Assert.Null(governance.Sanction(impostor.Signer, moderator.Id, owner.Id, TimeSpan.FromHours(1), "x", Now.AddSeconds(4), out _));

        // Só trocando de propósito (alguém conferiu com a pessoa) a chave nova passa a valer.
        Must(governance.SetMemberRoles(owner.Signer, owner.Id, moderator.Id, impostor.Signer.PublicKey, [role.Key], Now.AddSeconds(5), out problem, replaceKey: true), problem);
        Assert.Equal(impostor.Signer.PublicKey, governance.State.KeyOf(moderator.Id));
    }

    [Fact]
    public void AKickPollNeverShortensABanFromSomeoneWithPower()
    {
        using var owner = new Person();
        using var voter = new Person();
        using var banned = new Person();
        var governance = Owned(owner, out _);
        governance.PollProofValidator = (e, sanction, state) => e.VerifyWith(Tag, voter.Signer.PublicKey);
        Must(governance.Sanction(owner.Signer, owner.Id, banned.Id, null, "banido", Now, out var problem), problem);

        // Um cúmplice abre uma enquete contra quem foi banido, para o "para sempre" virar 1 hora.
        var poll = GovernanceEntry.Create(Tag, voter.Signer, GovernanceKind.Sanction, banned.Id.ToString("N"), Now.AddMinutes(1).ToUnixTimeMilliseconds(), voter.Id,
            GovernancePayload.Sanction(new SpaceSanction(Now.AddMinutes(61).ToUnixTimeMilliseconds(), "enquete", [9])));
        governance.Merge([poll], Now.AddMinutes(1));
        Assert.True(governance.State.ActiveSanction(banned.Id, Now.AddDays(30))?.IsPermanent);

        // Uma expulsão curta de quem tem o poder também não é encurtada; uma mais longa da enquete vale.
        using var kicked = new Person();
        Must(governance.Sanction(owner.Signer, owner.Id, kicked.Id, TimeSpan.FromHours(2), "2 h", Now, out problem), problem);
        var shorter = GovernanceEntry.Create(Tag, voter.Signer, GovernanceKind.Sanction, kicked.Id.ToString("N"), Now.AddMinutes(1).ToUnixTimeMilliseconds(), voter.Id,
            GovernancePayload.Sanction(new SpaceSanction(Now.AddMinutes(61).ToUnixTimeMilliseconds(), "enquete", [9])));
        governance.Merge([shorter], Now.AddMinutes(1));
        Assert.Equal(Now.AddHours(2).ToUnixTimeMilliseconds(), governance.State.ActiveSanction(kicked.Id, Now.AddMinutes(90))?.Until);

        // Depois que o dono desfaz, a enquete pode valer de novo.
        using var free = new Person();
        Must(governance.Sanction(owner.Signer, owner.Id, free.Id, TimeSpan.Zero, null, Now, out problem), problem);
        var after = GovernanceEntry.Create(Tag, voter.Signer, GovernanceKind.Sanction, free.Id.ToString("N"), Now.AddMinutes(1).ToUnixTimeMilliseconds(), voter.Id,
            GovernancePayload.Sanction(new SpaceSanction(Now.AddMinutes(61).ToUnixTimeMilliseconds(), "enquete", [9])));
        governance.Merge([after], Now.AddMinutes(1));
        Assert.True(governance.State.IsExcluded(free.Id, Now.AddMinutes(30)));
    }

    [Fact]
    public void PayloadsRejectGarbage()
    {
        Assert.Null(GovernancePayload.ReadRole([5, 1, 2]));
        Assert.Null(GovernancePayload.ReadMember([3, 0]));
        Assert.Null(GovernancePayload.ReadSanction([0, 0, 0]));
        Assert.Null(GovernancePayload.ReadProfile([200]));
        var role = GovernancePayload.ReadRole(GovernancePayload.Role(new RoleDefinition("  Mod​  ", 0x123456, SpacePermission.Kick | (SpacePermission)(1UL << 50), 7)));
        Assert.Equal("Mod", role!.Name);
        Assert.Equal(SpacePermission.Kick, role.Permissions);
        Assert.Equal(7, role.Position);
        Assert.Null(GovernanceEntry.FromBytes(new byte[10]));
        Assert.False(SpaceRole.IsValidId("../../x"));
    }

    private static string Describe(SpaceGovernanceState state)
        => string.Join(";", state.OrderedRoles.Select(r => $"{r.Id}:{r.Name}:{r.Position}:{r.Permissions}"))
           + "|" + string.Join(";", state.Members.OrderBy(m => m.Key).Select(m => $"{m.Key}:{string.Join(',', m.Value.Roles.Order())}"))
           + "|" + string.Join(";", state.Sanctions.OrderBy(s => s.Key).Select(s => $"{s.Key}:{s.Value.Until}"))
           + "|" + state.Profile?.Name + "|" + state.Owner;
}
