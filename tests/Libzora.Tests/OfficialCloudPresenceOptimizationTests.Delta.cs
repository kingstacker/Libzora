using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private sealed partial class FullStore : IOfficialCloudDeltaStore, ISyncSnapshotReferencesStore
    {
        public int DeltaProtocol { get; set; } = 7;
        public string? SnapshotVersionTag(string key) => _history.SingleOrDefault(x => x.Key == key) is { } item
            ? $"\"{item.Id:N}\"" : Metadata(key).FirstOrDefault(item => item.Key == key)?.ETag;
        public long DeltaCursor => Feed.Count;
        public bool SupportsSnapshotReferences => DeltaProtocol == 7;
        public List<CloudDeltaChange> Feed { get; } = [];
        public bool ForceReset, DropChange, LoseAck;
        public int FeedReads;
        public Dictionary<string, string[]> References { get; } = new();
        private readonly Dictionary<string, string> _commits = new();
        public void SetDeltaCommit(string key, string commitId) => _commits[key] = commitId;
        public Task<CloudDeltaPage> ReadDeltaChangesAsync(long after, CancellationToken token)
        {
            FeedReads++;
            return Task.FromResult(new CloudDeltaPage(ForceReset ? DeltaCursor : Math.Min(DeltaCursor, after + 500), ForceReset,
                ForceReset || DropChange ? [] : Feed.Where(item => item.Sequence > after).Take(500).ToArray()));
        }
        public Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references,
            IReadOnlyList<string[]> groups, bool compatible, CancellationToken token)
        {
            if (DeltaProtocol == 7)
            {
                Assert.All(groups, group => Assert.Contains(group, _objects.ContainsKey));
                References[key] = references.ToArray();
            }
            return Task.CompletedTask;
        }
        private void CommitDelta(string key)
        {
            Feed.Add(new(DeltaCursor + 1, key, false, _commits[key]));
            if (LoseAck) { LoseAck = false; throw new IOException("Simulated lost commit response"); }
        }
        public byte[] Ciphertext(string key) => _objects[key].Data.ToArray();
    }

    private async Task<Fixture> NewCloud()
    {
        var a = await CreateFixture(revisioned: true, withBook: true);
        Assert.Equal(7, a.Store.DeltaProtocol);
        var first = Assert.Single((await a.State()).DeltaHead!.Segments);
        Assert.Contains(first.Key, a.Store.References[a.OwnKey]);
        Assert.Equal(first.Id, Assert.Single(a.Store.Feed).CommitId);
        return a;
    }

    [Fact]
    public async Task CleanupUsesSuccessiveRevisionsAndPreservesEveryLiveSegment()
    {
        var a = await NewCloud();
        var live = a.Store.References[a.OwnKey];
        var prefix = live[0][..(live[0].LastIndexOf('/') + 1)];
        var expired = DateTimeOffset.UtcNow.AddDays(-40);
        for (var i = 0; i < 10_001; i++) a.Store.Inject(prefix + i.ToString("x64"), [42], expired);
        await a.EditState(state => state.LastRemoteCleanupAt = expired);
        Assert.False((await a.Sync()).IsPartial);
        Assert.Equal(new[] { 10_000, 1 }, a.Store.DeleteBatchSizes);
        foreach (var key in live) Assert.True(await a.Store.ExistsAsync(key, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DailyCleanupReadsExpiredHeadsForCompactionAndRetainsPinnedReferences(bool pinned)
    {
        var a = await CreateFixture(revisioned: true);
        var b = await PeerFixture(a);
        Assert.False((await b.Sync()).IsPartial);
        var expired = DateTimeOffset.UtcNow.AddDays(-400);
        var segment = Assert.Single((await b.State()).DeltaHead!.Segments).Key;
        a.Store.InjectCopy(b.OwnKey, b.OwnKey, expired);
        a.Store.InjectCopy(segment, segment, expired);
        a.Store.ProtectedHead = b.OwnKey;

        // B's independently created default collection has its own ID and version.
        // Cover that row with a later deletion so B is otherwise redundant.
        var collection = Assert.Single(await b.Library.GetCollectionSummariesAsync()).Collection.Id.ToString("N");
        var deleted = Guid.NewGuid().ToString("N");
        var coveredAt = DateTimeOffset.UtcNow;
        await a.EditState(state =>
        {
            state.Tombstones.Add(new() { EntityType = "collection", Key = collection, DeletedAt = coveredAt });
            state.Tombstones.Add(new() { EntityType = "book", Key = deleted, DeletedAt = expired });
        });
        void AssertDeletionsRetained(S3SyncState state) => Assert.Equal(
            new[] { ("book", deleted, expired), ("collection", collection, coveredAt) },
            state.Tombstones.OrderBy(t => t.DeletedAt).Select(t => (t.EntityType, t.Key, t.DeletedAt)));

        // Only A has seen the expired deletion. B must block its compaction even when pinned.
        Assert.False((await a.Sync()).IsPartial);
        AssertDeletionsRetained(await a.State());
        Assert.True(await a.Store.ExistsAsync(b.OwnKey, default));
        Assert.True(await a.Store.ExistsAsync(segment, default));

        if (!pinned) a.Store.ProtectedHead = null;
        var orphan = segment[..^64] + new string('f', 64);
        a.Store.Inject(orphan, [42], expired);
        await a.EditState(state => state.LastRemoteCleanupAt = expired);
        var reads = a.Store.Reads;
        var captures = a.Engine.LocalSnapshotCaptureCount;
        Assert.False((await a.Sync()).IsPartial);
        Assert.Equal(captures, a.Engine.LocalSnapshotCaptureCount);
        Assert.True(a.Store.Reads > reads);
        AssertDeletionsRetained(await a.State());
        Assert.Equal(pinned, await a.Store.ExistsAsync(b.OwnKey, default));
        Assert.Equal(pinned, await a.Store.ExistsAsync(segment, default));
        Assert.False(await a.Store.ExistsAsync(orphan, default));
    }

    [Fact]
    public async Task TerminalPurgeDoesNotRewriteOrRetirePinnedPeerOrReleaseItsBook()
    {
        var a = await NewCloud();
        var b = await PeerFixture(a);
        Assert.False((await b.Sync()).IsPartial);
        a.Store.ProtectedHead = b.OwnKey;
        var original = a.Store.Ciphertext(b.OwnKey);
        var references = a.Store.References[b.OwnKey];
        var book = Assert.Single(await a.Library.SearchAsync());
        await a.Library.DeleteAsync(book.Id);
        await a.Library.PurgeTrashItemAsync(Assert.Single(await a.Library.GetTrashItemsAsync()).Id);
        var orphan = references[0][..^64] + new string('f', 64);
        a.Store.Inject(orphan, [42], DateTimeOffset.UtcNow.AddDays(-40));

        Assert.False((await a.Sync()).IsPartial);
        Assert.Empty(await a.Library.SearchAsync());
        Assert.Equal(original, a.Store.Ciphertext(b.OwnKey));
        foreach (var key in references) Assert.True(await a.Store.ExistsAsync(key, default));
        Assert.False(await a.Store.ExistsAsync(orphan, default));
    }

    [Fact]
    public async Task MissingProtocolIsRejectedBeforeFirstWrite()
    {
        var a = await NewCloud();
        var b = await PeerFixture(a);
        a.Store.DeltaProtocol = 0;
        var puts = a.Store.Puts;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => b.Sync());
        Assert.Equal("官方云服务未提供同步协议 v7，已停止同步。", error.Message);
        Assert.Equal(puts, a.Store.Puts);
        Assert.Empty(await b.Library.SearchAsync());
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(8, false)]
    [InlineData(7, false)]
    [InlineData(7, true)]
    public async Task IncompatibleDeviceHeadStopsSyncBeforeApplyingValidPeersOrPublishing(int version, bool malformedHead)
    {
        var a = await NewCloud();
        var b = await PeerFixture(a);
        // Older official clients encrypted the portable snapshot directly, without a v7 envelope.
        var snapshot = new S3SyncSnapshot { DeviceId = Guid.NewGuid().ToString("N"), Version = version };
        if (version >= 7) snapshot.MinimumReaderVersion = version;
        if (malformedHead)
            snapshot.ExtensionData = new() { ["libzoraDeltaHead"] = JsonSerializer.SerializeToElement(new { Segments = 1 }) };
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(gzip, snapshot);
        var payload = (byte[])typeof(S3SyncService).GetMethod("ProtectPayloadForSync", Hidden)!
            .Invoke(a.Engine, [compressed.ToArray(), a.Settings.EncryptionKey])!;
        var key = $"{a.Settings.Prefix}/devices/{snapshot.DeviceId}/snapshot.bin";
        a.Store.Inject(key, payload, DateTimeOffset.UtcNow);
        var puts = a.Store.Puts;
        var deletes = a.Store.Deletes;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => b.Sync());
        Assert.Equal(version == 7 ? "云端设备快照缺少有效的 v7 清单，已停止同步。"
            : "云端存在不受支持的设备快照版本，已停止同步。官方云仅支持 v7 快照。", error.Message);
        Assert.Equal(puts, a.Store.Puts);
        Assert.Equal(deletes, a.Store.Deletes);
        Assert.Equal(payload, a.Store.Ciphertext(key));
        Assert.Empty(await b.Library.SearchAsync());
    }

    [Fact]
    public async Task EnablingBookDownloadsHydratesPreviouslyLazyBooksEvenWhenPeersAreIdle()
    {
        var a = await NewCloud();
        var b = await PeerFixture(a);
        await b.Sync();
        var file = Assert.Single(Assert.Single(await b.Library.SearchAsync()).Files);
        var path = b.Library.GetAbsoluteFilePath(file);
        Assert.False(File.Exists(path));
        Assert.NotEmpty((await b.State()).RemoteOnlyFileHashes);
        var result = await b.Engine.SyncAsync(b.Device, b.Settings with { DownloadBookFilesOnSync = true });
        Assert.False(result.IsPartial);
        Assert.True(File.Exists(path));
        Assert.Empty((await b.State()).RemoteOnlyFileHashes);
    }

    [Fact]
    public async Task ChangedSelfETagForcesReadEvenWhenFeedStillReportsPreviousCursor()
    {
        var a = await NewCloud();
        await a.Sync();
        var before = a.Store.Puts;
        var original = a.Store.Ciphertext(a.OwnKey);
        var damaged = original.ToArray();
        damaged[^1] ^= 1;
        a.Store.Inject(a.OwnKey, damaged, DateTimeOffset.UtcNow);
        var book = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(book.Id, "Concurrent edit");
        await Assert.ThrowsAsync<InvalidDataException>(() => a.Sync());
        Assert.Equal(before, a.Store.Puts);
        Assert.Equal(damaged, a.Store.Ciphertext(a.OwnKey));
    }

    [Fact]
    public async Task DeferredPositionIsNotReplacedByAnOlderPeerDuringMerge()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        async Task Move(Fixture fixture, int percent) => await fixture.Reader.SaveProgressAsync(
            new(book.Id, file.Id, "chapter", null, 0, percent, percent, 0, DateTimeOffset.UtcNow));
        await Move(a, 20);
        await a.Sync();
        var b = await PeerFixture(a);
        await b.Sync();
        await Move(b, 40);
        await b.Sync();
        await Move(a, 80);
        await a.Sync(new S3SyncOptions { DeferredProgressBookFileId = file.Id });
        Assert.Equal(80, (await a.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
        await a.Sync();
        await b.Sync();
        Assert.Equal(80, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
    }

    [Fact]
    public async Task DeltaIncrementalCatchupKeepExistingBookObjectsAndProgress()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var before = a.Store.Puts;
        await a.Sync();
        Assert.Equal(before, a.Store.Puts);
        Assert.Equal(a.Store.DeltaCursor, (await a.State()).DeltaCursor);
        await a.Reader.SaveProgressAsync(new(book.Id, file.Id, "secret-chapter", null, 0, 5, 31, 0, DateTimeOffset.UtcNow));
        Assert.False((await a.Sync()).IsPartial);
        var head = (await a.State()).DeltaHead!;
        Assert.Equal(2, head.Segments.Length);
        Assert.Equal(before + 2, a.Store.Puts);
        foreach (var segment in head.Segments)
        {
            Assert.Contains(segment.Key, a.Store.References[a.OwnKey]);
            Assert.DoesNotContain("secret-chapter", Encoding.UTF8.GetString(a.Store.Ciphertext(segment.Key)));
        }
        var b = await PeerFixture(a);
        Assert.False((await b.Sync()).IsPartial);
        Assert.Equal(31, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
        await b.Library.RenameBookAsync(book.Id, "reconstructed");
        await b.Sync();
        await a.Sync();
        Assert.Equal("reconstructed", Assert.Single(await a.Library.SearchAsync()).Title);
        Assert.True(a.Store.FeedReads > 0);
    }

    [Fact]
    public async Task DeltaPeerReplaysOnlyAppendedSegmentAndRejectsReplacedHead()
    {
        var a = await NewCloud();
        var b = await PeerFixture(a);
        await b.Sync();
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        await a.Sync();
        await b.Sync();
        var oldHead = a.Store.Ciphertext(a.OwnKey);
        var decoded = b.Engine.DeltaSegmentsDecoded;
        await a.Reader.SaveProgressAsync(new(book.Id, file.Id, "chapter", null, 1, 3, 71, 0, DateTimeOffset.UtcNow));
        await a.Sync();
        var valid = a.Store.Ciphertext(a.OwnKey);
        var cursor = (await b.State()).DeltaCursor;
        a.Store.Inject(a.OwnKey, oldHead, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidDataException>(() => b.Sync());
        Assert.Equal(cursor, (await b.State()).DeltaCursor);
        a.Store.Inject(a.OwnKey, valid, DateTimeOffset.UtcNow);
        Assert.False((await b.Sync()).IsPartial);
        Assert.Equal(71, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
        Assert.Equal(decoded + 1, b.Engine.DeltaSegmentsDecoded);
    }

    [Fact]
    public async Task DeltaPagedReclamationDoesNotLoseTheNextPeerCommit()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        var b = await PeerFixture(a);
        await b.Sync();
        for (var i = 0; i < 502; i++)
            a.Store.Feed.Add(new(a.Store.DeltaCursor + 1, $"libzora/objects/encrypted/{i:x64}/{i:x64}", true, null));
        await b.Library.RenameBookAsync(book.Id, "last page");
        await b.Sync();
        var reads = a.Store.FeedReads;
        Assert.False((await a.Sync()).IsPartial);
        Assert.Equal(reads + 2, a.Store.FeedReads);
        Assert.Equal("last page", Assert.Single(await a.Library.SearchAsync()).Title);
    }

    [Fact]
    public async Task DeltaRejectsWrongKeyBeforeAppendingAndLocalCacheDoesNotHideReplacement()
    {
        var a = await NewCloud();
        await a.Sync();
        await a.Sync();
        Assert.True(a.Engine.BaselineCacheHits > 0);
        var puts = a.Store.Puts;
        await Assert.ThrowsAsync<InvalidDataException>(() => a.Engine.SyncAsync(a.Device,
            a.Settings with { EncryptionKey = Guid.NewGuid().ToString("N") }));
        Assert.Equal(puts, a.Store.Puts);
        var path = Path.Combine(a.Paths.Data, "s3-sync-baseline.json.gz");
        var time = File.GetLastWriteTimeUtc(path);
        var data = await File.ReadAllBytesAsync(path);
        data[0] ^= 1;
        await File.WriteAllBytesAsync(path, data);
        File.SetLastWriteTimeUtc(path, time);
        var captures = a.Engine.LocalSnapshotCaptureCount;
        await a.Sync();
        Assert.True(a.Engine.LocalSnapshotCaptureCount > captures);
    }

    [Fact]
    public async Task DeltaMissingFeedEntryAndProtocolDowngradeCannotPublishOrAdvanceCursor()
    {
        var a = await NewCloud();
        var cursor = (await a.State()).DeltaCursor;
        var puts = a.Store.Puts;
        a.Store.DropChange = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => a.Sync());
        a.Store.DeltaProtocol = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => a.Sync());
        Assert.Equal(cursor, (await a.State()).DeltaCursor);
        Assert.Equal(puts, a.Store.Puts);
    }

    [Fact]
    public async Task DeltaStagedSegmentSurvivesRestartWithoutChangingItsCommitIdentity()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        await a.Reader.SaveProgressAsync(new(book.Id, file.Id, "chapter", null, 1, 3, 44, 0, DateTimeOffset.UtcNow));
        a.Store.BeforeSnapshotPut = () => throw new IOException("Interrupted before publishing the head");
        await Assert.ThrowsAsync<IOException>(() => a.Sync());
        var pendingReferences = a.Store.References[a.OwnKey];
        var first = Assert.Single((await a.State()).DeltaHead!.Segments);
        a.Store.BeforeSnapshotPut = null;
        var restarted = new S3SyncService(a.Paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(a.Store)), new AllowAllFeatures());
        await restarted.SyncAsync(a.Device, a.Settings);
        var committed = (await a.State()).DeltaHead!.Segments;
        Assert.Equal(first.Id, committed[0].Id);
        Assert.Equal(2, committed.Length);
        Assert.Contains(committed[^1].Key, pendingReferences);
        Assert.Equal(2, a.Store.Feed.Count);
    }

    [Fact]
    public async Task DeltaCheckpointRotationKeepsOnlyNewChainAndNewDeviceCanRestore()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var original = Assert.Single((await a.State()).DeltaHead!.Segments);
        for (var i = 1; i <= 16; i++)
        {
            await a.Reader.SaveProgressAsync(new(book.Id, file.Id, "chapter", null, i, i, i, 0, DateTimeOffset.UtcNow));
            Assert.False((await a.Sync()).IsPartial);
        }
        var current = Assert.Single((await a.State()).DeltaHead!.Segments);
        Assert.NotEqual(original.Id, current.Id);
        Assert.DoesNotContain(original.Key, a.Store.References[a.OwnKey]);
        Assert.Contains(current.Key, a.Store.References[a.OwnKey]);
        var b = await PeerFixture(a);
        await b.Sync();
        Assert.Equal(16, (await b.Reader.GetProgressAsync(file.Id))!.ProgressPercent);
    }

    [Fact]
    public async Task DeltaTamperFailsBeforePublishingAnyPeerState()
    {
        var a = await NewCloud();
        var segment = Assert.Single((await a.State()).DeltaHead!.Segments);
        var bytes = a.Store.Ciphertext(segment.Key);
        bytes[^1] ^= 1;
        a.Store.Inject(segment.Key, bytes, DateTimeOffset.UtcNow);
        var b = await PeerFixture(a);
        var before = a.Store.Puts;
        await Assert.ThrowsAsync<InvalidDataException>(() => b.Sync());
        Assert.Empty(await b.Library.SearchAsync());
        Assert.Equal(before, a.Store.Puts);
    }

    [Fact]
    public async Task DeltaLostCommitResponseAndExpiredCursorRecoverFromAuthenticatedHead()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(book.Id, "durable after retry");
        a.Store.LoseAck = true;
        await Assert.ThrowsAsync<IOException>(() => a.Sync());
        a.Store.ExcludedDevice = a.Device;
        a.Store.ForceReset = true;
        Assert.False((await a.Sync()).IsPartial);
        Assert.Single((await a.State()).DeltaHead!.Segments);
        a.Store.ExcludedDevice = null;
        a.Store.ForceReset = false;
        var b = await PeerFixture(a);
        await b.Sync();
        Assert.Equal("durable after retry", Assert.Single(await b.Library.SearchAsync()).Title);
    }
}
