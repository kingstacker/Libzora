using System.Reflection;
using System.Security.Cryptography;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class OfficialCloudPresenceOptimizationTests : IDisposable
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
            [store, settings, snapshot, state, new HashSet<string>(), null, CancellationToken.None])!;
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

    private sealed class Factory(Store store) : ISyncProviderFactory
    {
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.OfficialCloud, "official-cloud", "Fixture", new());
        public ISyncObjectStore Create(S3SyncSettings settings) => store;
        public string BuildStorageIdentity(S3SyncSettings settings) => "fixture";
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => true;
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
