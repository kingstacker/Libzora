using System.Net;
using System.Security.Cryptography;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    private const string TransportSnapshot = "sync/devices/test/snapshot.bin";
    private const string TransportBlob = "sync/objects/blob";
    private const string Octets = "application/octet-stream";
    private static S3SyncSettings TransportSettings() => new() { Bucket = Guid.NewGuid().ToString("N"), Prefix = "sync" };

    [Theory]
    [InlineData(null, null)]
    [InlineData("*", null)]
    [InlineData("W/\"weak\"", null)]
    [InlineData("\"one\", \"two\"", null)]
    [InlineData("invalid\r\n", null)]
    [InlineData("tag-2", "\"tag-2\"")]
    [InlineData("\"tag-2\"", "\"tag-2\"")]
    public void SnapshotTagAcceptsOnlySingleStrongValidators(string? raw, string? expected) =>
        Assert.Equal(expected, S3SyncObjectStore.StrongSnapshotETag(raw));

    [Fact]
    public async Task SnapshotWritesPinListAndGetVersionsAndNeverDowngradeConflicts()
    {
        var client = new TransportClient { ListedTag = "\"one\"", ReadTag = "two" };
        using var store = new S3SyncObjectStore(TransportSettings(), client);
        using var input = new MemoryStream([1]);
        await store.ListKeysAsync("sync/devices/", default);
        await Assert.ThrowsAsync<SyncConflictException>(() => store.OpenReadAsync(TransportSnapshot, default));
        Assert.False(client.LastRead!.CanRead);
        await Assert.ThrowsAsync<SyncConflictException>(() => store.PutAsync(TransportSnapshot, input, Octets, default));
        Assert.Equal(0, client.PutCount);

        await store.PutAsync(TransportBlob, input, Octets, default);
        Assert.Null(client.LastPut!.IfMatch);
        Assert.Null(client.LastPut.IfNoneMatch);
        await store.PutAsync("sync/devices/new/snapshot.bin", input, Octets, default);
        Assert.Equal("*", client.LastPut.IfNoneMatch);
        Assert.Null(client.LastPut.IfMatch);

        const string readOnlyKey = "sync/devices/read/snapshot.bin";
        using var read = await store.OpenReadAsync(readOnlyKey, default);
        client.RejectPut = true;
        await Assert.ThrowsAsync<SyncConflictException>(() => store.PutAsync(readOnlyKey, input, Octets, default));
        Assert.Equal("\"two\"", client.LastPut.IfMatch);
        Assert.Null(client.LastPut.IfNoneMatch);
        Assert.Equal(3, client.PutCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotWriteUsesListedVersionWithoutExtraRead(bool multipart)
    {
        var client = new TransportClient { ListedTag = "\"listed\"" };
        using var store = new S3SyncObjectStore(TransportSettings(), client);
        await store.ListObjectsAsync("sync/devices/", default);
        if (multipart)
        {
            await PutLargeAsync(store, TransportSnapshot);
            Assert.Equal("\"listed\"", client.LastComplete!.IfMatch);
            Assert.Null(client.LastComplete.IfNoneMatch);
        }
        else
        {
            using var input = new MemoryStream([1]);
            await store.PutAsync(TransportSnapshot, input, Octets, default);
            Assert.Equal("\"listed\"", client.LastPut!.IfMatch);
            Assert.Null(client.LastPut.IfNoneMatch);
        }
        Assert.Equal(1, client.ReadRequests);
    }

    [Fact]
    public async Task UnsupportedMultipartFallsBackWithSameSnapshotCondition()
    {
        var client = new TransportClient { ListedTag = "original", CompletionError = "NotImplemented" };
        using var store = new S3SyncObjectStore(TransportSettings(), client);
        await store.ListObjectsAsync("sync/devices/", default);
        await PutLargeAsync(store, TransportSnapshot);
        Assert.Equal("\"original\"", client.LastComplete!.IfMatch);
        Assert.Equal(client.LastComplete.IfMatch, client.LastPut!.IfMatch);
        Assert.Equal(TransportSnapshot, Assert.Single(client.Aborted));
        Assert.Equal(1, client.PutCount);
    }

    [Theory]
    [InlineData("InvalidPart")]
    [InlineData("NoSuchUpload")]
    public async Task InvalidResumedPartsRebuildOnceAndDiscardSecondFailure(string code)
    {
        var client = new TransportClient { InterruptCompletion = true };
        using var store = new S3SyncObjectStore(TransportSettings(), client);
        await Assert.ThrowsAsync<IOException>(() => PutLargeAsync(store, TransportBlob));
        client.InterruptCompletion = false;
        client.CompletionError = code;
        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => PutLargeAsync(store, TransportBlob));
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(2, client.Starts);
        Assert.Equal(new[] { 1, 2, 1, 2 }, client.Parts);
        Assert.Equal(code == "InvalidPart" ? 2 : 0, client.Aborted.Count);
        client.CompletionError = null;
        await PutLargeAsync(store, TransportBlob);
        Assert.Equal(3, client.Starts);
        Assert.Equal(new[] { 1, 2, 1, 2, 1, 2 }, client.Parts);
    }

    [Fact]
    public async Task RegionalGuardedCleanupOnlyAbortsMatchingDirectoryAndPreservesTimedOutRecords()
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        using var accounts = new AccountService(device.Paths, new TestHelpers.PlaintextSecretProtector(), dataRegion: AccountRegion.China);
        await accounts.SelectRegionAsync(AccountRegion.China);
        var client = new TransportClient { InterruptCompletion = true };
        var raw = new S3SyncObjectStore(TransportSettings(), client);
        using var store = new RegionalSyncObjectStore(new GuardedSyncObjectStore(raw, new()), accounts, AccountRegion.China);
        Assert.True(store.SupportsMultipartCleanup);
        const string china = "regions/china/" + TransportBlob;
        const string international = "regions/international/" + TransportBlob;
        const string sibling = "regions/china/sync-other/objects/blob";
        foreach (var key in new[] { china, international, sibling })
            await Assert.ThrowsAsync<IOException>(() => PutLargeAsync(raw, key));
        Assert.Equal(0, await store.CleanupIncompleteMultipartUploadsAsync("sync/", TimeSpan.FromDays(180), default));
        client.TimeoutAbort = true;
        Assert.Equal(0, await store.CleanupIncompleteMultipartUploadsAsync("sync/", TimeSpan.Zero, default));
        client.TimeoutAbort = false;
        Assert.Equal(1, await store.CleanupIncompleteMultipartUploadsAsync("sync/", TimeSpan.Zero, default));
        Assert.Equal(new[] { china, china }, client.Aborted);
        await accounts.SelectRegionAsync(AccountRegion.International);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CleanupIncompleteMultipartUploadsAsync("sync/", TimeSpan.Zero, default));
        Assert.Equal(2, client.Aborted.Count);
        Assert.Equal(1, await raw.CleanupIncompleteMultipartUploadsAsync("regions/international/sync/", TimeSpan.Zero, default));
        Assert.Equal(1, await raw.CleanupIncompleteMultipartUploadsAsync("regions/china/sync-other/", TimeSpan.Zero, default));
    }

    [Fact]
    public async Task ReadTimeoutsRetryOnceButCallerCancellationAndInitiationDoNotRetry()
    {
        var client = new TransportClient { TimeoutRead = true, TimeoutStart = true };
        using var store = new GuardedSyncObjectStore(new S3SyncObjectStore(TransportSettings(), client), new(), (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<TimeoutException>(() => store.ListObjectsAsync("sync/", default));
        await Assert.ThrowsAsync<TimeoutException>(() => store.ExistsAsync(TransportBlob, default));
        await Assert.ThrowsAsync<TimeoutException>(() => store.OpenReadAsync(TransportBlob, default));
        Assert.Equal(6, client.ReadRequests);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.OpenReadAsync(TransportBlob, cancelled.Token));
        Assert.Equal(6, client.ReadRequests);
        await Assert.ThrowsAsync<TimeoutException>(() => PutLargeAsync(store, TransportBlob));
        Assert.Equal(1, client.Starts);
    }

    [Fact]
    public async Task EncryptedMultipartPassesVerifiedCiphertextDigestOnFreshAndResumedUpload()
    {
        var probe = new CiphertextProbe();
        await using var device = await Device.CreateAsync(new MemoryBucket(), store: _ => probe);
        var book = await device.AddBookAsync();
        var path = Path.Combine(device.Paths.Library, book.BookId.ToString("N"), "book.epub");
        await using (var file = File.OpenWrite(path)) file.SetLength(S3SyncObjectStore.MultipartThresholdBytes);
        var hash = await Hashing.Sha256Async(path);
        await device.SqlAsync("UPDATE BookFiles SET Size=$size, Sha256=$hash WHERE Id=$id;",
            ("$size", new FileInfo(path).Length), ("$hash", hash), ("$id", book.FileId.ToString()));
        await Assert.ThrowsAsync<IOException>(() => device.SyncAsync());
        var progress = new TransportProgress();
        await Assert.ThrowsAsync<IOException>(() => device.Service.SyncAsync(device.Id, device.Settings, progress));
        Assert.Equal(2, probe.Digests.Count);
        Assert.Equal(probe.Digests[0], probe.Digests[1]);
        Assert.False(string.Equals(hash, probe.Digests[0], StringComparison.OrdinalIgnoreCase));
        Assert.True(progress.Sent.Count >= 2);
        Assert.Equal(progress.Sent.Order(), progress.Sent);
    }

    private sealed class TransportProgress : IProgress<string>, IProgress<S3SyncFileProgress>
    {
        public List<long> Sent { get; } = [];
        public void Report(string value) { }
        public void Report(S3SyncFileProgress value)
        {
            if (value.Stage != S3SyncFileStage.Uploading || value.BookId is null) return;
            Assert.True(value.CompletedBytes < value.TotalBytes);
            Sent.Add(value.CompletedBytes);
        }
    }

    private sealed class CiphertextProbe : ISyncObjectStore
    {
        public List<string> Digests { get; } = [];
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token) => Task.FromResult<IReadOnlyList<SyncObjectMetadata>>([]);
        public Task<bool> ExistsAsync(string key, CancellationToken token) => Task.FromResult(false);
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0) => throw new SyncObjectNotFoundException("missing");
        public Task DeleteAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task TestWriteAsync(string prefix, CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }

        public async Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null)
        {
            if (input.Length < S3SyncObjectStore.MultipartThresholdBytes) return;
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
            Assert.Equal(digest, knownSha256);
            Digests.Add(digest);
            input.Position = 0;
            await input.CopyToAsync(Stream.Null, token);
            throw new IOException("interrupted before publication");
        }
    }

    private static async Task PutLargeAsync(ISyncObjectStore store, string key)
    {
        using var input = new MultipartInput();
        await store.PutAsync(key, input, Octets, default, new string('A', 64));
    }

    // The SDK stub records part numbers only, so these tests need no large allocation.
    private sealed class MultipartInput : MemoryStream
    {
        public override long Length => S3SyncObjectStore.MultipartThresholdBytes;
    }

    private sealed class TransportClient()
        : AmazonS3Client("test-access", "test-secret", new AmazonS3Config { RegionEndpoint = RegionEndpoint.USEast1 })
    {
        public int Starts, PutCount, ReadRequests;
        public bool InterruptCompletion, TimeoutAbort, TimeoutRead, TimeoutStart, RejectPut;
        public string? CompletionError, ListedTag, ReadTag;
        public MemoryStream? LastRead;
        public PutObjectRequest? LastPut;
        public CompleteMultipartUploadRequest? LastComplete;
        public List<int> Parts { get; } = [];
        public List<string> Aborted { get; } = [];

        private void CheckRead(CancellationToken token)
        {
            ReadRequests++;
            Assert.True(token.CanBeCanceled);
            if (TimeoutRead) throw new OperationCanceledException();
        }

        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request, CancellationToken cancellationToken = default)
        {
            CheckRead(cancellationToken);
            return Task.FromResult(new ListObjectsV2Response { S3Objects = [new S3Object { Key = TransportSnapshot, ETag = ListedTag }] });
        }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(GetObjectMetadataRequest request, CancellationToken cancellationToken = default)
        {
            CheckRead(cancellationToken);
            return Task.FromResult(new GetObjectMetadataResponse());
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            CheckRead(cancellationToken);
            if (request.Key == TransportSnapshot) Assert.Equal(ListedTag, request.EtagToMatch);
            LastRead = new MemoryStream([1]);
            return Task.FromResult(new GetObjectResponse { ResponseStream = LastRead, ContentLength = 1, ETag = ReadTag });
        }

        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            PutCount++;
            LastPut = request;
            if (RejectPut) throw new AmazonS3Exception("conflict") { StatusCode = HttpStatusCode.PreconditionFailed };
            return Task.FromResult(new PutObjectResponse { ETag = "\"published\"" });
        }

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(InitiateMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Starts++;
            Assert.True(cancellationToken.CanBeCanceled);
            if (TimeoutStart) throw new OperationCanceledException();
            return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = $"id-{Starts}" });
        }

        public override Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
        {
            Parts.Add((int)request.PartNumber!);
            return Task.FromResult(new UploadPartResponse { ETag = $"part-{request.PartNumber}" });
        }

        public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(CompleteMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            LastComplete = request;
            if (InterruptCompletion) throw new IOException("interrupted");
            if (CompletionError is not null) throw new AmazonS3Exception(CompletionError) { ErrorCode = CompletionError };
            return Task.FromResult(new CompleteMultipartUploadResponse());
        }

        public override Task<AbortMultipartUploadResponse> AbortMultipartUploadAsync(AbortMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Assert.True(cancellationToken.CanBeCanceled);
            Aborted.Add(request.Key);
            if (TimeoutAbort) throw new OperationCanceledException();
            return Task.FromResult(new AbortMultipartUploadResponse());
        }
    }
}
