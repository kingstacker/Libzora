using System.Reflection;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class CloudKitSnapshotLegacyReferenceTests
{
    private static readonly string Body = new('a', 64);
    private static readonly string Trash = new('b', 64);
    private const string Root = "libzora/objects/encrypted/";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingGroupRetriesOnlyWithListedLegacyNamesAndTheSameEncryptedHead(bool listed)
    {
        var directory = TestHelpers.CreateTempDirectory();
        try
        {
            var service = new S3SyncService(new AppPaths(directory), new TestHelpers.PlaintextSecretProtector());
            var settings = new S3SyncSettings
            {
                Prefix = "libzora", Provider = SyncProvider.ICloud, EncryptionKey = "synthetic fixture key",
                DownloadBookFilesOnSync = false
            };
            var snapshot = new S3SyncSnapshot
            {
                DeviceId = Guid.NewGuid().ToString("N"), Files = [new() { Sha256 = Body }],
                TrashItems = [new() { File = new() { Sha256 = Trash } }],
                BlobNamingSalts = [new string('c', 64), new string('d', 64)]
            };
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(S3SyncService).GetMethod("InitializeBlobNamingSession", flags)!.Invoke(service,
                [settings, new S3SyncState(), new[] { snapshot }, false]);
            var upload = typeof(S3SyncService).GetMethod("UploadSnapshotAsync", flags)!
                .CreateDelegate<Func<ISyncObjectStore, S3SyncSettings, S3SyncSnapshot, CancellationToken, bool, S3SyncState?, Task>>(service);
            using var store = new LegacyStore(listed);
            Task Publish() => upload(store, settings, snapshot, default, true, null);
            if (listed) await Publish();
            else await Assert.ThrowsAsync<SyncConflictException>(Publish);
            Assert.Equal(1, store.Lists);
            Assert.Equal(listed ? 2 : 1, store.Attempts);
        }
        finally { TestHelpers.TryDelete(directory); }
    }

    private sealed class LegacyStore(bool listed) : ISyncObjectStore, ISyncSnapshotReferencesStore
    {
        public bool SupportsSnapshotReferences => true;
        public int Attempts { get; private set; }
        public int Lists { get; private set; }
        private byte[]? _encrypted;

        public Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references,
            IReadOnlyList<string[]> groups, bool compatible, CancellationToken token)
        {
            Assert.Equal(2, groups.Count);
            Assert.Equal(2, groups[0].Length);
            Assert.DoesNotContain(references, key => key.Contains(Body) || key.Contains(Trash));
            if (Attempts == 0)
            {
                Assert.Equal(2, groups[1].Length);
                Assert.Equal(0, Lists);
            }
            else Assert.Equal(Root + "v2/" + Trash, groups[1][2]);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token)
        {
            Assert.Equal(Root, prefix);
            Lists++;
            return Task.FromResult<IReadOnlyList<string>>(listed ? [Root + "v2/" + Trash] : []);
        }

        public async Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null)
        {
            using var copy = new MemoryStream();
            await input.CopyToAsync(copy, token);
            if (++Attempts == 1)
            {
                _encrypted = copy.ToArray();
                Assert.NotEmpty(_encrypted);
                throw new SyncConflictException("Missing reference", new SyncObjectNotFoundException("Missing body"));
            }
            Assert.Equal(_encrypted, copy.ToArray());
        }

        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token) => throw new NotSupportedException();
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task TestWriteAsync(string prefix, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
