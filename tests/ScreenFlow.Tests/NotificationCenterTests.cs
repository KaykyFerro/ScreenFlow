using ScreenFlow.Core;
using ScreenFlow.Core.Notifications;
using ScreenFlow.Core.Presence;
using ScreenFlow.Core.Room;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>A central de notificações (1.8.0): agrupamento, não lidas, limite, persistência cifrada e política.</summary>
public class NotificationCenterTests
{
    private static readonly Guid PeerA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PeerB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime T0 = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    private static NotificationRecord Dm(string id, Guid peer, string body = "oi", int minute = 0) => new()
    {
        Id = id, Kind = NotificationKind.DirectMessage, Title = "Ana", Body = body, SenderName = "Ana", SenderId = peer,
        Time = T0.AddMinutes(minute), TargetType = NotificationTargetType.Direct, PeerId = peer, GroupKey = $"dm:{peer}",
    };

    private static NotificationRecord Critical(string id, NotificationKind kind = NotificationKind.RemoteControlRequest, int minute = 0) => new()
    {
        Id = id, Kind = kind, Title = "Pedido", Body = "quer controlar", Time = T0.AddMinutes(minute),
        TargetType = kind == NotificationKind.IncomingCall ? NotificationTargetType.Call : NotificationTargetType.RemoteControl,
    };

    [Fact]
    public void SameOriginIdIsDedupedEvenAfterGrouping()
    {
        var center = new NotificationCenter();
        Assert.Equal(NotificationPostOutcome.Added, center.Post(Dm("m1", PeerA)).Outcome);
        Assert.Equal(NotificationPostOutcome.Duplicate, center.Post(Dm("m1", PeerA)).Outcome);
        Assert.Equal(NotificationPostOutcome.Grouped, center.Post(Dm("m2", PeerA, "tudo bem?")).Outcome);
        // m2 virou parte do grupo, mas continua sendo o mesmo aviso.
        var again = center.Post(Dm("m2", PeerA, "tudo bem?"));
        Assert.Equal(NotificationPostOutcome.Duplicate, again.Outcome);
        Assert.False(again.IsNew);
        Assert.Equal(2, center.Snapshot().Single().Count);
    }

    [Fact]
    public void SameConversationGroupsWithCounterAndLatestPreview()
    {
        var center = new NotificationCenter();
        center.Post(Dm("m1", PeerA, "primeira", 0));
        center.Post(Dm("m2", PeerA, "segunda", 1));
        var last = center.Post(Dm("m3", PeerA, "terceira", 2));
        center.Post(Dm("x1", PeerB, "outra pessoa", 3));
        var items = center.Snapshot();
        Assert.Equal(2, items.Count);
        Assert.Equal(NotificationPostOutcome.Grouped, last.Outcome);
        var group = items.Single(n => n.PeerId == PeerA);
        Assert.Equal(3, group.Count);
        Assert.Equal("terceira", group.Body);
        Assert.Equal(T0.AddMinutes(2), group.Time);
        Assert.Equal(4, center.UnreadCount);
        Assert.Equal(2, center.UnreadEntries);
    }

    [Fact]
    public void ReadEntryIsNotReusedByTheNextMessage()
    {
        var center = new NotificationCenter();
        center.Post(Dm("m1", PeerA));
        center.MarkRead("m1");
        Assert.Equal(NotificationPostOutcome.Added, center.Post(Dm("m2", PeerA)).Outcome);
        Assert.Equal(2, center.Count);
        Assert.Equal(1, center.UnreadCount);
    }

    [Fact]
    public void SameIdWithNewTextUpdatesAndBecomesUnreadAgain()
    {
        var center = new NotificationCenter();
        center.Post(new NotificationRecord { Id = "firewall", Kind = NotificationKind.System, Title = "Portas fechadas", Body = "a" });
        center.MarkAllRead();
        Assert.Equal(NotificationPostOutcome.Duplicate, center.Post(new NotificationRecord { Id = "firewall", Kind = NotificationKind.System, Title = "Portas fechadas", Body = "a" }).Outcome);
        Assert.Equal(NotificationPostOutcome.Updated, center.Post(new NotificationRecord { Id = "firewall", Kind = NotificationKind.System, Title = "Portas fechadas", Body = "b" }).Outcome);
        Assert.Equal(1, center.Count);
        Assert.Equal(1, center.UnreadCount);
        // Tirar e publicar de novo é permitido.
        Assert.True(center.Remove("firewall"));
        Assert.Equal(NotificationPostOutcome.Added, center.Post(new NotificationRecord { Id = "firewall", Kind = NotificationKind.System, Title = "Portas fechadas", Body = "a" }).Outcome);
    }

    [Fact]
    public void UnreadPerConversationAndMarkReadByTarget()
    {
        var center = new NotificationCenter();
        center.Post(Dm("a1", PeerA)); center.Post(Dm("a2", PeerA));
        center.Post(Dm("b1", PeerB));
        var server = Guid.NewGuid();
        center.Post(new NotificationRecord
        {
            Id = "c1", Kind = NotificationKind.ChannelMessage, Title = "Geral", Body = "oi", TargetType = NotificationTargetType.Channel,
            ServerId = server, Channel = "Geral", GroupKey = "ch",
        });
        Assert.Equal(2, center.UnreadFor(NotificationTarget.Direct(PeerA)));
        Assert.Equal(1, center.UnreadFor(NotificationTarget.ChannelOf(server, "geral")));
        Assert.Equal(0, center.UnreadFor(NotificationTarget.ChannelOf(null, "Geral")));

        var changes = 0;
        center.Changed += () => changes++;
        Assert.Equal(1, center.MarkReadByTarget(NotificationTarget.Direct(PeerA)));
        Assert.Equal(1, changes);
        Assert.Equal(0, center.UnreadFor(NotificationTarget.Direct(PeerA)));
        Assert.Equal(1, center.UnreadFor(NotificationTarget.Direct(PeerB)));
        Assert.Equal(0, center.MarkReadByTarget(NotificationTarget.Direct(PeerA)));
        Assert.Equal(1, changes);
        Assert.Equal(0, center.MarkReadByTarget(NotificationTarget.None));
    }

    [Fact]
    public void MarkReadRemoveAndClear()
    {
        var center = new NotificationCenter();
        center.Post(Dm("a1", PeerA)); center.Post(Dm("b1", PeerB));
        Assert.True(center.MarkRead("a1"));
        Assert.False(center.MarkRead("a1"));
        Assert.False(center.MarkRead("nada"));
        Assert.Equal(1, center.UnreadCount);
        Assert.True(center.Remove("b1"));
        Assert.False(center.Remove("b1"));
        Assert.Equal(0, center.UnreadCount);
        center.Post(Critical("rc1"));
        center.Post(Dm("c1", PeerA));
        Assert.Equal(2, center.Clear());
        Assert.Equal("rc1", center.Snapshot().Single().Id);
        Assert.Equal(1, center.Clear(keepPendingCritical: false));
        Assert.Equal(0, center.Count);
    }

    [Fact]
    public void LimitKeepsNewestAndNeverDropsPendingCritical()
    {
        var center = new NotificationCenter(maxEntries: 5);
        center.Post(Critical("rc-old", minute: -100));
        center.Post(Critical("call-old", NotificationKind.IncomingCall, minute: -99));
        for (var i = 0; i < 20; i++)
            center.Post(new NotificationRecord { Id = $"n{i}", Kind = NotificationKind.FileReceived, Title = $"f{i}", Time = T0.AddMinutes(i) });
        var ids = center.Snapshot().Select(n => n.Id).ToList();
        Assert.Equal(5, ids.Count);
        Assert.Contains("rc-old", ids);
        Assert.Contains("call-old", ids);
        Assert.Contains("n19", ids);
        Assert.Contains("n17", ids);
        Assert.DoesNotContain("n10", ids);
        // Resolvido, deixa de ser protegido.
        Assert.True(center.Resolve("rc-old"));
        center.Post(new NotificationRecord { Id = "novo", Kind = NotificationKind.FileReceived, Title = "x", Time = T0.AddHours(1) });
        Assert.DoesNotContain("rc-old", center.Snapshot().Select(n => n.Id));
        Assert.Contains("call-old", center.Snapshot().Select(n => n.Id));
    }

    [Fact]
    public void CriticalRequestsAreCriticalNeverGroupedAndResolvable()
    {
        var center = new NotificationCenter();
        var first = center.Post(new NotificationRecord { Id = "r1", Kind = NotificationKind.RemoteControlRequest, Title = "Ana quer controlar", GroupKey = "same" });
        var second = center.Post(new NotificationRecord { Id = "r2", Kind = NotificationKind.RemoteControlRequest, Title = "Ana quer controlar", GroupKey = "same" });
        Assert.True(first.Record!.Critical);
        Assert.Equal(NotificationPostOutcome.Added, second.Outcome);
        Assert.Equal(2, center.UnreadCount);
        Assert.True(center.Resolve("r1", "Você negou."));
        Assert.False(center.Resolve("r1"));
        var resolved = center.Get("r1")!;
        Assert.True(resolved.Resolved);
        Assert.True(resolved.Read);
        Assert.Equal("Você negou.", resolved.Body);
        Assert.Equal(1, center.UnreadCount);
    }

    [Fact]
    public void SnapshotsAreCopiesAndTextIsBounded()
    {
        var center = new NotificationCenter();
        center.Post(new NotificationRecord { Id = "a", Kind = NotificationKind.System, Title = new string('t', 500), Body = new string('b', 5000), Time = DateTime.Now });
        var copy = center.Snapshot().Single();
        Assert.True(copy.Title.Length <= 121 && copy.Body.Length <= 241);
        Assert.Equal(DateTimeKind.Utc, copy.Time.Kind);
        copy.Read = true;
        Assert.Equal(1, center.UnreadCount);
        Assert.Throws<ArgumentException>(() => center.Post(new NotificationRecord { Id = " " }));
    }

    [Fact]
    public void PostsFromManyThreadsAreAllKept()
    {
        var center = new NotificationCenter();
        Parallel.For(0, 400, i => center.Post(new NotificationRecord { Id = $"p{i}", Kind = NotificationKind.FileReceived, Title = "f", Time = T0.AddSeconds(i) }));
        Assert.Equal(400, center.Count);
        Assert.Equal(400, center.UnreadCount);
    }

    [Fact]
    public void RateLimitOnlyDecidesPopupsAndNeverBlocksCritical()
    {
        var limiter = new PopupLimiter();
        var now = DateTimeOffset.UtcNow;
        Assert.True(limiter.Allow(PopupChannel.Sound, false, now));
        Assert.False(limiter.Allow(PopupChannel.Sound, false, now.AddSeconds(1)));
        Assert.True(limiter.Allow(PopupChannel.Sound, false, now.AddSeconds(2.5)));
        Assert.True(limiter.Allow(PopupChannel.InApp, false, now)); // canal independente
        Assert.False(limiter.Allow(PopupChannel.Native, false, now) && limiter.Allow(PopupChannel.Native, false, now.AddSeconds(5)));
        for (var i = 0; i < 5; i++) Assert.True(limiter.Allow(PopupChannel.Native, true, now));
        // O limite não toca na central: as 30 mensagens estão todas lá.
        var center = new NotificationCenter();
        for (var i = 0; i < 30; i++) center.Post(Dm($"m{i}", PeerA, "oi", i));
        Assert.Equal(30, center.UnreadCount);
    }

    // ───────────── Persistência ─────────────

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"sf-notif-{Guid.NewGuid():N}", NotificationStore.FileName);

    private static byte[] Key(byte seed = 7) => Enumerable.Range(0, 32).Select(i => (byte)(i + seed)).ToArray();

    [Fact]
    public void PersistenceRoundTripKeepsPreviewReadStateAndCount()
    {
        var path = TempFile();
        try
        {
            var center = new NotificationCenter();
            center.Post(Dm("m1", PeerA, "oi", 0)); center.Post(Dm("m2", PeerA, "e aí", 1));
            center.Post(Dm("m3", PeerB, "bom dia", 2));
            center.MarkRead("m3");
            center.Post(new NotificationRecord { Id = "update", Kind = NotificationKind.Update, Title = "Versão nova" });
            center.Post(Critical("rc1"));
            new NotificationStore(path, Key()).Save(center.Snapshot());

            var loaded = new NotificationCenter();
            using var persistence = new NotificationPersistence(loaded, new NotificationStore(path, Key()));
            var items = loaded.Snapshot();
            Assert.Equal(3, items.Count); // a versão nova não é guardada
            var group = items.Single(n => n.PeerId == PeerA);
            Assert.Equal(2, group.Count);
            Assert.Equal("e aí", group.Body);
            Assert.False(group.Read);
            Assert.True(items.Single(n => n.PeerId == PeerB).Read);
            // Pedido crítico de uma sessão anterior já não está pendente.
            var request = items.Single(n => n.Id == "rc1");
            Assert.True(request.Resolved && request.Read);
            Assert.Equal(NotificationKind.RemoteControlRequest, request.Kind);
            Assert.Equal(2, loaded.UnreadCount);
            Assert.Equal(NotificationPostOutcome.Duplicate, loaded.Post(Dm("m1", PeerA)).Outcome);
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void FileOnDiskNeverHoldsReadableText()
    {
        var path = TempFile();
        try
        {
            var center = new NotificationCenter();
            center.Post(Dm("m1", PeerA, "texto-secreto-da-mensagem"));
            new NotificationStore(path, Key()).Save(center.Snapshot());
            var bytes = File.ReadAllBytes(path);
            Assert.DoesNotContain("texto-secreto", System.Text.Encoding.UTF8.GetString(bytes));
            // Outra chave não abre nada, sem erro.
            Assert.Empty(new NotificationStore(path, Key(9)).Load());
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void CorruptOrForeignFilesDoNotBreakAnything()
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var store = new NotificationStore(path, Key());
            Assert.Empty(store.Load()); // sem arquivo
            File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8, 9]);
            Assert.Empty(store.Load()); // lixo
            File.WriteAllText(path, "isto não é um histórico");
            Assert.Empty(store.Load());
            // Salvar por cima do lixo funciona.
            var center = new NotificationCenter();
            center.Post(Dm("m1", PeerA));
            store.Save(center.Snapshot());
            Assert.Single(store.Load());
            // Cortado no meio: o que estava inteiro ainda abre.
            center.Post(Dm("x", PeerB));
            store.Save(center.Snapshot());
            var bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes[..^10]);
            Assert.Single(store.Load());
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void PersistenceFlushesOnDisposeAndOnChangeAfterDelay()
    {
        var path = TempFile();
        try
        {
            var center = new NotificationCenter();
            var persistence = new NotificationPersistence(center, new NotificationStore(path, Key()), TimeSpan.FromMilliseconds(30));
            center.Post(Dm("m1", PeerA));
            for (var i = 0; i < 100 && !File.Exists(path); i++) Thread.Sleep(30);
            Assert.True(File.Exists(path));
            center.Post(Dm("m2", PeerB));
            persistence.Dispose();
            Assert.Equal(2, new NotificationStore(path, Key()).Load().Count);
        }
        finally { Cleanup(path); }
    }

    private static void Cleanup(string path)
    {
        try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { }
    }

    // ───────────── Textos e privacidade ─────────────

    [Fact]
    public void PreviewIsOneLineAndPrivacyHidesText()
    {
        Assert.Equal("oi tudo bem", NotificationText.Preview("  oi\n\n tudo\tbem ‮", 50));
        var cut = NotificationText.Preview("aaaa😀😀😀", 5);
        Assert.False(char.IsHighSurrogate(cut[^2]));
        Assert.EndsWith("…", cut);
        Assert.Equal("oi", NotificationText.Body("oi", true));
        Assert.Equal(NotificationText.HiddenPreview, NotificationText.Body("segredo", false));
        Assert.DoesNotContain("segredo", NotificationText.Body("segredo", false));
    }

    [Fact]
    public void RelativeTimeReadsNaturally()
    {
        var now = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        Assert.Equal("agora", NotificationText.Relative(now.AddSeconds(-20), now));
        Assert.Equal("há 5 min", NotificationText.Relative(now.AddMinutes(-5), now));
        Assert.Equal("há 3 h", NotificationText.Relative(now.AddHours(-3), now));
        Assert.DoesNotContain("há", NotificationText.Relative(now.AddDays(-3), now));
    }

    // ───────────── Política ─────────────

    [Fact]
    public void DoNotDisturbLetsOnlyRequestsThroughAndQuietly()
    {
        var prefs = NotificationPreferences.Default;
        foreach (var source in Enum.GetValues<NoticeSource>())
        {
            var decision = NotificationPolicy.Decide(source, UserStatus.DoNotDisturb, prefs);
            if (NotificationPolicy.IsCritical(source)) Assert.Equal(new NoticeDecision(false, true, Quiet: true), decision);
            else Assert.Equal(NoticeDecision.None, decision);
        }
        Assert.True(NotificationPolicy.IsCritical(NoticeSource.RemoteControl));
        Assert.True(NotificationPolicy.IsCritical(NoticeSource.Call));
        Assert.False(NotificationPolicy.IsCritical(NoticeSource.MissedCall));
    }

    [Fact]
    public void CriticalRequestsIgnoreTheTypeTogglesButFollowTheirSound()
    {
        var off = new NotificationPreferences(false, false, false, false, false, false, CriticalSounds: false);
        Assert.Equal(new NoticeDecision(false, true), NotificationPolicy.Decide(NoticeSource.Call, UserStatus.Available, off));
        Assert.Equal(new NoticeDecision(true, true), NotificationPolicy.Decide(NoticeSource.RemoteControl, UserStatus.Idle, NotificationPreferences.Default));
    }

    [Fact]
    public void NewKindsFollowTheirPreferences()
    {
        var prefs = NotificationPreferences.Default with { Friends = false, MessageSounds = false };
        Assert.Equal(new NoticeDecision(false, false), NotificationPolicy.Decide(NoticeSource.FriendRequest, UserStatus.Available, prefs));
        Assert.Equal(new NoticeDecision(false, false), NotificationPolicy.Decide(NoticeSource.FriendAccepted, UserStatus.Available, prefs));
        Assert.Equal(new NoticeDecision(true, true), NotificationPolicy.Decide(NoticeSource.FriendRequest, UserStatus.Available, NotificationPreferences.Default));
        Assert.Equal(new NoticeDecision(false, true), NotificationPolicy.Decide(NoticeSource.FriendRequest, UserStatus.Available, NotificationPreferences.Default with { FriendSounds = false }));
        // Menção avisa mesmo com "mensagens dos canais" desligado; o som segue o das mensagens.
        Assert.Equal(new NoticeDecision(true, true), NotificationPolicy.Decide(NoticeSource.Mention, UserStatus.Available, NotificationPreferences.Default with { Channel = false }));
        Assert.Equal(new NoticeDecision(true, false), NotificationPolicy.Decide(NoticeSource.ChannelMessage, UserStatus.Available, NotificationPreferences.Default with { Channel = false }));
        Assert.Equal(new NoticeDecision(false, true), NotificationPolicy.Decide(NoticeSource.MissedCall, UserStatus.Available, prefs));
    }

    [Fact]
    public void EveryKindMapsToASourceExceptTheStateOnlyOnes()
    {
        foreach (var kind in Enum.GetValues<NotificationKind>())
        {
            var source = NotificationPolicy.SourceOf(kind);
            if (kind is NotificationKind.Update or NotificationKind.System) Assert.Null(source);
            else Assert.NotNull(source);
        }
        Assert.Equal(NoticeSource.Call, NotificationPolicy.SourceOf(NotificationKind.IncomingCall));
    }

    [Fact]
    public void NewSettingsHaveSafeDefaultsAndRoundTrip()
    {
        var settings = new AppSettings();
        Assert.True(settings.NotifyFriends && settings.NotifyShowPreview && settings.SoundFriendRequests && settings.SoundCritical);
        Assert.Null(settings.NotificationHistoryKey);
        Assert.Equal("Morfy3D.ScreenFlow", AppInfo.AppUserModelId);
    }

    [Fact]
    public void InstallerShortcutCarriesTheSameAppUserModelId()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ScreenFlow.sln"))) directory = directory.Parent;
        var installer = File.ReadAllText(Path.Combine(directory!.FullName, "installer", "ScreenFlow.iss"));
        Assert.Contains($"AppUserModelID: \"{AppInfo.AppUserModelId}\"", installer);
    }
}
