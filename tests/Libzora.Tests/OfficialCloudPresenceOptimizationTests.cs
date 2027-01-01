using System.Reflection;
using System.Security.Cryptography;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests : IDisposable
{
    private readonly string _root = TestHelpers.CreateTempDirectory();
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task KnownObjectsSkipListingAndSurviveStateReloadButNotStorageSwitchOrBaselineReset()
    {
        var paths = new AppPaths(_root); paths.EnsureDirectories();
        var store = new Store();
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(store)));
        var settings = new S3SyncSettings { Provider = SyncProvider.OfficialCloud, AccountRegion = AccountRegion.International,
            AccountUserId = Guid.NewGuid(), AccountServerUrl = "https://api.libzora.org", EncryptionKey = "synthetic-presence-key" };
        var device = Guid.NewGuid().ToString("N");
        var state = new S3SyncState { DeviceId = device, StorageIdentity = "first" };
        typeof(S3SyncService).GetMethod("InitializeBlobNamingSession", Hidden)!.Invoke(engine,
            [settings, state, Array.Empty<S3SyncSnapshot>(), true]);
        var file = Path.Combine(paths.Data, "book.txt"); await File.WriteAllTextAsync(file, "Synthetic local book.");
        var id = Guid.NewGuid();
        var snapshot = new S3SyncSnapshot { DeviceId = device,
            Files = [new() { Id = id, Sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file))), FileName = "book.txt" }] };
        snapshot.LocalFilePaths[id] = "book.txt";
        async Task Upload() => await (Task)typeof(S3SyncService).GetMethod("UploadLocalObjectsAsync", Hidden)!.Invoke(engine,
            [store, settings, snapshot, state, new HashSet<string>(), new HashSet<string>(), null, CancellationToken.None])!;
        await Upload();
        Assert.Equal(1, store.Lists); Assert.Equal(1, store.Puts); Assert.Single(state.KnownUploadedBlobKeys);
        await (Task)typeof(S3SyncService).GetMethod("SaveStateAsync", Hidden)!.Invoke(engine, [state, CancellationToken.None])!;
        state = await (Task<S3SyncState>)typeof(S3SyncService).GetMethod("LoadStateAsync", Hidden)!.Invoke(engine,
            [device, "first", CancellationToken.None])!;
        await Upload();
        Assert.Equal(1, store.Lists); Assert.Equal(1, store.Puts);
        var other = await (Task<S3SyncState>)typeof(S3SyncService).GetMethod("LoadStateAsync", Hidden)!.Invoke(engine,
            [device, "second", CancellationToken.None])!;
        Assert.Empty(other.KnownUploadedBlobKeys);
        await engine.ResetLocalBaselineAsync(device);
        var reset = await (Task<S3SyncState>)typeof(S3SyncService).GetMethod("LoadStateAsync", Hidden)!.Invoke(engine,
            [device, "first", CancellationToken.None])!;
        Assert.Empty(reset.KnownUploadedBlobKeys);
    }

    [Fact]
    public async Task DeletionInvalidatesPresenceDurablyBeforeAnyRemoteRequest()
    {
        var paths = new AppPaths(_root); paths.EnsureDirectories();
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector());
        var state = new S3SyncState { DeviceId = Guid.NewGuid().ToString("N"), StorageIdentity = "first",
            KnownUploadedBlobKeys = ["libzora/objects/encrypted/kept", "libzora/objects/encrypted/deleted"] };
        await (Task)typeof(S3SyncService).GetMethod("ForgetUploadedBlobKeysAsync", Hidden)!.Invoke(engine,
            [state, new[] { "libzora/objects/encrypted/deleted" }, CancellationToken.None])!;
        var loaded = await (Task<S3SyncState>)typeof(S3SyncService).GetMethod("LoadStateAsync", Hidden)!.Invoke(engine,
            [state.DeviceId, state.StorageIdentity, CancellationToken.None])!;
        Assert.Equal("libzora/objects/encrypted/kept", Assert.Single(loaded.KnownUploadedBlobKeys));
    }

    [Fact]
    public async Task UnchangedOfficialCloudSyncShortCircuitsWithoutMergingOrUploading()
    {
        var paths = new AppPaths(_root);
        paths.EnsureDirectories();
        var store = new FullStore();
        var protector = new TestHelpers.PlaintextSecretProtector();
        var engine = new S3SyncService(
            paths,
            protector,
            SyncProviderRegistry.CreateDefault().Register(new Factory(store)),
            new AllowAllFeatures());
        var settings = new S3SyncSettings
        {
            Enabled = true,
            Provider = SyncProvider.OfficialCloud,
            AccountRegion = AccountRegion.International,
            AccountUserId = Guid.NewGuid(),
            AccountServerUrl = "https://api.libzora.org",
            Prefix = "libzora",
            EncryptionKey = "synthetic-noop-fastpath-key"
        };
        var deviceId = Guid.NewGuid().ToString("N");

        var library = new SqliteBookLibraryService(paths, new BookMetadataService());
        await library.InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();

        // Sync #1: baseline sync + daily cleanup stamp.
        var first = await engine.SyncAsync(deviceId, settings);
        Assert.Null(first.Warning);
        Assert.True(store.Puts >= 1);

        // Sync #2: nothing changed locally or remotely -> fast-path short-circuit.
        store.Reads = 0;
        store.Puts = 0;
        var messages = new List<string>();
        var second = await engine.SyncAsync(deviceId, settings, new Progress<string>(messages.Add));
        Assert.False(second.Changed);
        Assert.Null(second.Warning);
        Assert.Equal(0, store.Reads);
        Assert.Equal(0, store.Puts);
        Assert.DoesNotContain(messages, m => m.Contains("正在合并书籍和阅读数据", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("正在上传本地书籍文件", StringComparison.Ordinal));

        // Sync #3: remote peer snapshot appears -> must NOT short-circuit.
        var peer = await PeerFixture(new Fixture(paths, engine, store, library, new ReaderDataService(paths), settings, deviceId));
        await peer.Sync();
        store.Reads = 0;
        var third = await engine.SyncAsync(deviceId, settings);
        Assert.Null(third.Warning);
        Assert.Equal(2, store.Reads); // authenticated head and checkpoint

        // Sync #4: peer unchanged again -> short-circuits with 0 reads and 0 puts.
        store.Reads = 0;
        store.Puts = 0;
        var fourth = await engine.SyncAsync(deviceId, settings);
        Assert.False(fourth.Changed);
        Assert.Equal(0, store.Reads);
        Assert.Equal(0, store.Puts);

        // Sync #5: local book added -> must NOT short-circuit and uploads new snapshot.
        var epubPath = Path.Combine(_root, "noop-test.txt");
        await File.WriteAllTextAsync(epubPath, "hello fast path");
        await library.ImportAsync([epubPath]);
        var fifth = await engine.SyncAsync(deviceId, settings);
        Assert.Null(fifth.Warning);
        Assert.True(store.Puts >= 1);
    }

    private sealed class AllowAllFeatures : IDeviceFeatureAccess
    {
        public Task EnsureFeatureAsync(DeviceFeature feature, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Factory(ISyncObjectStore store) : ISyncProviderFactory
    {
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.OfficialCloud, "official-cloud", "Fixture", new());
        public ISyncObjectStore Create(S3SyncSettings settings) => store;
        public string BuildStorageIdentity(S3SyncSettings settings) => "fixture";
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => true;
    }

    private sealed partial class FullStore : ISyncObjectStore, ISyncRevisionedCleanupStore
    {
        private readonly Dictionary<string, (byte[] Data, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);
        private int _revision;
        public int Reads, Puts, Lists, Heads, RevisionLists, Deletes;
        public List<int> DeleteBatchSizes { get; } = [];
        public string? ExcludedDevice;
        public bool WeakVersions;
        public bool SupportsRevisionedCleanup { get; set; }
        public bool FailCleanup, ConflictCleanup;
        public string? ProtectedHead { get; set; }
        public Func<Task>? BeforeHead, BeforeSnapshotPut;
        public void InjectCopy(string fromKey, string toKey, DateTimeOffset modified) =>
            _objects[toKey] = (_objects[fromKey].Data.ToArray(), modified);
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(_objects.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(key => key, StringComparer.Ordinal).ToArray());
        private IReadOnlyList<SyncObjectMetadata> Metadata(string prefix) => _objects
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new SyncObjectMetadata(pair.Key, pair.Value.Modified, pair.Value.Data.Length)
                { ETag = (WeakVersions ? "W/" : "") + (pair.Key.EndsWith("/snapshot.bin", StringComparison.Ordinal)
                    ? $"\"{new Guid(SHA256.HashData(pair.Value.Data).AsSpan(0, 16)):N}\""
                    : Convert.ToHexString(SHA256.HashData(pair.Value.Data))) })
            .ToArray();
        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token)
        {
            Lists++;
            return Task.FromResult<IReadOnlyList<SyncObjectMetadata>>(Metadata(prefix)
                .Where(item => !prefix.EndsWith("/devices/", StringComparison.Ordinal)
                    || ExcludedDevice is null || !item.Key.Contains("/" + ExcludedDevice + "/", StringComparison.Ordinal))
                .ToArray());
        }
        public async Task<bool> ExistsAsync(string key, CancellationToken token)
        {
            Heads++;
            if (BeforeHead is { } before) await before();
            return _objects.ContainsKey(key);
        }
        public Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken token)
        {
            RevisionLists++;
            if (FailCleanup) throw new IOException("Synthetic cleanup failure.");
            var objects = Metadata(prefix);
            if (ProtectedHead is not null)
                objects = objects.Select(item => item with { Protected = item.Key == ProtectedHead }).ToArray();
            return Task.FromResult(new SyncVersionedListing(_revision.ToString(), objects));
        }
        public Task<string> DeleteBatchIfRevisionAsync(IReadOnlyList<string> keys, string expectedRevision, CancellationToken token)
        {
            if (ConflictCleanup || expectedRevision != _revision.ToString()) throw new SyncConflictException("Synthetic revision conflict.");
            DeleteBatchSizes.Add(keys.Count);
            foreach (var key in keys) { _objects.Remove(key); Deletes++; }
            return Task.FromResult((++_revision).ToString());
        }
        public void Clear()
        {
            foreach (var key in _objects.Keys) Feed.Add(new(DeltaCursor + 1, key, true, null));
            _objects.Clear();
            _revision++;
        }
        public void Inject(string key, byte[] bytes, DateTimeOffset modified)
        { _objects[key] = (bytes, modified); _revision++; }
        public Action<string>? BeforeOpenRead;
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0)
        {
            BeforeOpenRead?.Invoke(key);
            Reads++;
            if (!_objects.TryGetValue(key, out var item)) throw new SyncObjectNotFoundException(key);
            var stream = new MemoryStream(item.Data, writable: false);
            return Task.FromResult(new SyncObjectRead(stream, item.Data.Length, stream));
        }
        public async Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null)
        {
            if (key.EndsWith("/snapshot.bin", StringComparison.Ordinal) && BeforeSnapshotPut is { } before)
                await before();
            Puts++;
            using var ms = new MemoryStream();
            input.CopyTo(ms);
            if (_commits.ContainsKey(key)) ArchivePrior(key);
            _objects[key] = (ms.ToArray(), DateTimeOffset.UtcNow);
            _revision++;
            if (DeltaProtocol == 7 && _commits.ContainsKey(key)) CommitDelta(key);
        }
        public Task DeleteAsync(string key, CancellationToken token) { _objects.Remove(key); _revision++; return Task.CompletedTask; }
        public Task TestWriteAsync(string prefix, CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }
    private sealed class Store : ISyncObjectStore
    {
        private readonly HashSet<string> _objects = [];
        public int Lists, Puts;
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token)
        { Lists++; return Task.FromResult<IReadOnlyList<string>>(_objects.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray()); }
        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string key, CancellationToken token) => Task.FromResult(_objects.Contains(key));
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0) => throw new NotSupportedException();
        public Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null)
        { Puts++; _objects.Add(key); return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken token) { _objects.Remove(key); return Task.CompletedTask; }
        public Task TestWriteAsync(string prefix, CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }
    public void Dispose() => TestHelpers.TryDelete(_root);
}
