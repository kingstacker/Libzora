using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudWorkerUploadTests
{
    [Theory]
    [InlineData("complete-not-ready", 2)]
    [InlineData("lost-complete", 1)]
    [InlineData("lost-part", 1)]
    public async Task OnlyAmbiguousAcknowledgementsFallBackToUploadStatus(string fault, int completeCalls)
    {
        using var fake = new FakeCloud { Fault = fault };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await transfer.ReadCapabilityAsync(scope, default);
        await transfer.CommitAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(1, fake.CapabilityCalls);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(completeCalls, fake.CompleteCalls);
        Assert.Single(fake.WorkerParts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteImmutableListingSkipsHeadAndCreateConflictsAreIdempotent(bool conflict)
    {
        using var fake = new FakeCloud { Fault = conflict ? "create-conflict" : null };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var grant = await accounts.GetOfficialCloudStorageAsync(scope, default);
        using var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true, verifiedCloud: grant);
        var prefix = "regions/international/libzora/objects/encrypted/" + new string('a', 64) + "/";
        Assert.Empty(await store.ListKeysAsync(prefix, default));
        var bytes = new byte[64]; "LIBZORA-SYNC1"u8.CopyTo(bytes);
        using var input = new MemoryStream(bytes, false);
        await store.PutAsync(prefix + new string('b', 64), input, "application/octet-stream", default);
        Assert.Equal(0, fake.HeadCalls);
        Assert.Equal(1, fake.CapabilityCalls);
        Assert.Equal(conflict ? 0 : 1, fake.CompleteCalls);
        Assert.Equal(0, fake.StatusCalls);
        Assert.Throws<SyncAuthExpiredException>(() => new OfficialCloudQaObjectStore(accounts, settings,
            Path.Combine(_path, "cache"), new(), sandbox: false, product: true, verifiedCloud: grant with { }));
        await accounts.SignOutAsync(revokeRemote: false);
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => store.ExistsAsync(prefix + new string('c', 64), default));
    }

    [Fact]
    public async Task ListedMutableSnapshotReusesObservedETagWithoutRedundantHead()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with
        {
            Enabled = true,
            ProviderChosenByUser = true,
            AccountRegion = scope.Region,
            AccountUserId = scope.AccountId,
            AccountServerUrl = scope.ServerUrl
        };
        var grant = await accounts.GetOfficialCloudStorageAsync(scope, default);
        var snapshotKey = "regions/international/libzora/devices/" + SnapshotDevice + "/snapshot.bin";
        fake.ListedKey = snapshotKey;
        using var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true, verifiedCloud: grant);
        var payload1 = new byte[64]; "LIBZORA-SYNC1"u8.CopyTo(payload1);
        using (var first = new MemoryStream(payload1, false))
            await store.PutAsync(snapshotKey, first, "application/octet-stream", default);
        Assert.Equal(1, fake.HeadCalls);

        // Next sync pass lists devices/, observing the snapshot's strong ETag, then updates it with zero HEAD calls.
        using var secondPass = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true, verifiedCloud: grant);
        var listed = await secondPass.ListObjectsAsync("regions/international/libzora/devices/", default);
        Assert.Contains(listed, item => item.Key == snapshotKey);
        var headsBeforePut = fake.HeadCalls;
        var payload2 = new byte[80]; "LIBZORA-SYNC1"u8.CopyTo(payload2);
        using (var second = new MemoryStream(payload2, false))
            await secondPass.PutAsync(snapshotKey, second, "application/octet-stream", default);
        Assert.Equal(headsBeforePut, fake.HeadCalls);
        Assert.False(fake.LastCreateOnly);
        Assert.Equal(2, fake.CompleteCalls);
    }

    [Fact]
    public async Task SinglePartInitInlinesFirstPartGrantAndSkipsPartRequest()
    {
        using var fake = new FakeCloud { InlineFirstPart = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await transfer.CommitAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(0, fake.PartRequests);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.Single(fake.WorkerParts);
    }

    [Fact]
    public async Task PrefetchedDeviceSnapshotsAndReadUrlsSkipListAndRedirectRoundTrips()
    {
        var peerKey = "regions/international/libzora/devices/peer1234/snapshot.bin";
        var ownKey = "regions/international/libzora/devices/" + SnapshotDevice + "/snapshot.bin";
        var peerBytes = "LIBZORA-SYNC3-PEER-PAYLOAD-0123456789"u8.ToArray();
        var peerEtag = $"\"{Guid.NewGuid():N}\"";
        var ownEtag = $"\"{Guid.NewGuid():N}\"";
        var workerReadUrl = "https://" + OfficialCloudEndpoints.Worker(sandbox: false)
            + "/v1/objects?ticket=peerpayloadticket." + new string('A', 43);

        using var fake = new FakeCloud
        {
            PrefetchedDeviceSnapshots =
            [
                new { key = peerKey, bytes = (long)peerBytes.Length, modifiedAt = DateTimeOffset.UtcNow, eTag = peerEtag, readUrl = workerReadUrl },
                new { key = ownKey, bytes = 64L, modifiedAt = DateTimeOffset.UtcNow, eTag = ownEtag }
            ]
        };
        var workerDownloadCalls = 0;
        using var downloadHandler = new DelegatingCallbackHandler(fake.NewEdgeHandler(), (request, _, _) =>
        {
            workerDownloadCalls++;
            Assert.Equal(workerReadUrl, request.RequestUri!.OriginalString);
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(peerBytes) };
            reply.Content.Headers.ContentLength = peerBytes.Length;
            return Task.FromResult(reply);
        });
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with
        {
            Enabled = true,
            ProviderChosenByUser = true,
            AccountRegion = scope.Region,
            AccountUserId = scope.AccountId,
            AccountServerUrl = scope.ServerUrl
        };
        var grant = await accounts.GetOfficialCloudStorageAsync(scope, default,
            includeDeviceSnapshots: true, syncGeneration: 0, excludeReadDeviceId: SnapshotDevice);
        using var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
            downloadHandler: downloadHandler, workerHandler: fake.NewEdgeHandler(),
            sandbox: false, product: true, verifiedCloud: grant);

        // First devices/ listing consumes prefetched snapshots with 0 /objects calls.
        var listed = await store.ListObjectsAsync("regions/international/libzora/devices/", default);
        Assert.Equal(2, listed.Count);
        Assert.Equal(0, fake.ListCalls);

        // Reading peer snapshot uses prefetched readUrl directly with 0 /object 302 calls.
        using (var read = await store.OpenReadAsync(peerKey, default))
        {
            using var ms = new MemoryStream();
            await read.ResponseStream.CopyToAsync(ms);
            Assert.Equal(peerBytes, ms.ToArray());
        }
        Assert.Equal(0, fake.ObjectReadCalls);
        Assert.Equal(1, workerDownloadCalls);
    }

    [Fact]
    public async Task CreateConflictNeverSkipsMutableSnapshotPublication()
    {
        using var fake = new FakeCloud { Fault = "create-conflict" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAsync<CloudObjectAlreadyExistsException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(0, fake.CompleteCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Theory]
    [InlineData("cloud_upload_quota_exceeded", "上传")]
    [InlineData("cloud_download_quota_exceeded", "下载")]
    public void PeriodLimitsKeepServerRetryAfterAndUseOnlyAllowlistedCopy(string code, string direction)
    {
        using var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        reply.Headers.Add("X-Libzora-Error", code);
        reply.Headers.RetryAfter = new(TimeSpan.FromHours(8));
        var error = Assert.Throws<SyncRateLimitedException>(() => OfficialCloudWorkerUpload.RequireStatus(reply));
        Assert.Equal(TimeSpan.FromHours(8), error.RetryAfter);
        Assert.Contains(direction, error.Message);
        Assert.Contains("周期安全上限", error.Message);
        var backoff = new OfficialCloudQaBackoff(); backoff.Observe(error);
        var waiting = Assert.Throws<SyncRateLimitedException>(() => backoff.ThrowIfLimited());
        Assert.Equal(error.Message, waiting.Message);
        Assert.True(waiting.RetryAfter > TimeSpan.FromHours(7));
    }

    [Fact]
    public void ConnectionPoolsRetainSafeHandlersAcrossStoreClientsAndKeepAccountsSeparate()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var pool = OfficialCloudHttpPool.For(accounts);
        Assert.Same(pool, OfficialCloudHttpPool.For(accounts));
        using (pool.Download()) { }
        using (pool.Worker()) { }
        Assert.Same(pool, OfficialCloudHttpPool.For(accounts));
        using var handler = OfficialCloudHttpPool.CreateHandler(accounts);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.Credentials);
        Assert.Same(accounts.AccountProxy, handler.Proxy);
        Assert.Equal(TimeSpan.FromMinutes(10), handler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(15), handler.ConnectTimeout);
        using var other = NewAccounts(fake);
        Assert.NotSame(pool, OfficialCloudHttpPool.For(other));
        using var product = NewAccounts(fake, product: true);
        var factory = new OfficialCloudProviderFactory(product, Path.Combine(_path, "private"));
        Assert.Equal(2, factory.Descriptor.Capabilities.MaxConcurrentRequests);
        Assert.Equal(6, factory.Descriptor.Capabilities.MaxConcurrentDownloads);
        using var workerClient = pool.Worker();
        Assert.Equal(TimeSpan.FromMinutes(15), workerClient.Timeout);
    }

    [Fact]
    public async Task WorkerPartResponseTimeoutAbortsStalledTransferAndRetriesCleanly()
    {
        OfficialCloudWorkerUpload.ResetAdaptiveConcurrencyForTests();
        var workerAttempts = 0;
        using var fake = new FakeCloud();
        using var stalledOnce = new DelegatingCallbackHandler(fake.NewEdgeHandler(), async (request, next, token) =>
        {
            if (Interlocked.Increment(ref workerAttempts) == 1)
            {
                await request.Content!.CopyToAsync(Stream.Null, token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return await next(request, token);
        });
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = new OfficialCloudWorkerUpload(accounts, Path.Combine(_path, "cache"),
            explicitEnable: true, offlineWorker: stalledOnce,
            partIdleTimeout: TimeSpan.FromMilliseconds(250),
            partResponseTimeout: TimeSpan.FromMilliseconds(150));
        var payload = "LIBZORA-SYNC3"u8.ToArray().Concat(new byte[1024]).ToArray();
        var opId = await transfer.StageAsync(scope, "objects/stalled-retry.bin", createOnly: true, ifMatch: null,
            (path, ct) => File.WriteAllBytesAsync(path, payload, ct), default);
        await transfer.CommitAsync(scope, opId, "objects/stalled-retry.bin", createOnly: true, ifMatch: null, default);
        Assert.Equal(2, workerAttempts);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.False(OfficialCloudWorkerUpload.IsFastLinkRecent());
    }

    [Fact]
    public async Task WorkerPartStreamingSteadilyPastIdleTimeoutCompletesWithoutAbort()
    {
        OfficialCloudWorkerUpload.ResetAdaptiveConcurrencyForTests();
        using var fake = new FakeCloud();
        using var slowSink = new DelegatingCallbackHandler(fake.NewEdgeHandler(), async (request, next, token) =>
        {
            await using var pacing = new ThrottledSinkStream(TimeSpan.FromMilliseconds(35));
            await request.Content!.CopyToAsync(pacing, token);
            Assert.Equal(request.Content.Headers.ContentLength, pacing.BytesWritten);
            return await next(request, token);
        });
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = new OfficialCloudWorkerUpload(accounts, Path.Combine(_path, "cache"),
            explicitEnable: true, offlineWorker: slowSink,
            partIdleTimeout: TimeSpan.FromMilliseconds(150),
            partResponseTimeout: TimeSpan.FromSeconds(5));
        // 8 chunks of 64 KiB * 35 ms = ~280 ms (> 150 ms idle timeout), but each chunk resets the timer.
        var payload = "LIBZORA-SYNC3"u8.ToArray().Concat(new byte[8 * 64 * 1024]).ToArray();
        var opId = await transfer.StageAsync(scope, "objects/slow-steady.bin", createOnly: true, ifMatch: null,
            (path, ct) => File.WriteAllBytesAsync(path, payload, ct), default);
        await transfer.CommitAsync(scope, opId, "objects/slow-steady.bin", createOnly: true, ifMatch: null, default);
        Assert.Equal(1, fake.CompleteCalls);
    }

    [Fact]
    public async Task DynamicPartBytesNegotiationUsesEightMiBOnColdStartAndHonorsServerChoice()
    {
        OfficialCloudWorkerUpload.ResetAdaptiveConcurrencyForTests();
        using var fake = new FakeCloud { HonorRequestedPartBytes = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        // 9 MiB ciphertext (> 8 MiB MinPartBytes, < 32 MiB PartBytes) should split into 2 parts when server accepts 8 MiB.
        var payload = new byte[OfficialCloudWorkerUpload.MinPartBytes + 1024 * 1024];
        "LIBZORA-SYNC3"u8.CopyTo(payload);
        RandomNumberGenerator.Fill(payload.AsSpan(13));
        var opId = await transfer.StageAsync(scope, "objects/dynamic-8m.bin", createOnly: true, ifMatch: null,
            (path, ct) => File.WriteAllBytesAsync(path, payload, ct), default);
        await transfer.CommitAsync(scope, opId, "objects/dynamic-8m.bin", createOnly: true, ifMatch: null, default);
        Assert.Equal(OfficialCloudWorkerUpload.MinPartBytes, fake.LastRequestedPartBytes);
        Assert.Equal(2, fake.PartDigests.Count);
        Assert.Equal(SHA256.HashData(payload.AsSpan(0, OfficialCloudWorkerUpload.MinPartBytes)), fake.PartDigests[1]);
        Assert.Equal(SHA256.HashData(payload.AsSpan(OfficialCloudWorkerUpload.MinPartBytes)), fake.PartDigests[2]);
        Assert.Equal(1, fake.CompleteCalls);
    }

    [Fact]
    public async Task BackgroundUploaderUploadsCiphertextSliceAndDeletesTemporaryFile()
    {
        OfficialCloudWorkerUpload.ResetAdaptiveConcurrencyForTests();
        using var fake = new FakeCloud { HonorRequestedPartBytes = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        var payload = "LIBZORA-SYNC3"u8.ToArray().Concat(new byte[4096]).ToArray();
        RandomNumberGenerator.Fill(payload.AsSpan(13));
        var observedSlices = new List<string>();
        long reportedBytes = 0;
        var uploader = new FakeBackgroundUploader((request, progress, token) =>
        {
            Assert.True(File.Exists(request.CiphertextSlicePath));
            var sliceBytes = File.ReadAllBytes(request.CiphertextSlicePath);
            Assert.Equal(payload, sliceBytes);
            Assert.Equal(payload.Length, request.ContentLength);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), request.PartSha256Hex);
            Assert.StartsWith("synthetic-edge-ticket.", request.UploadTicket, StringComparison.Ordinal);
            observedSlices.Add(request.CiphertextSlicePath);
            progress(sliceBytes.Length);
            fake.PartDigests[1] = SHA256.HashData(sliceBytes);
            return Task.FromResult(new OfficialCloudBackgroundUploadResult(204, null, null));
        });
        using var transfer = new OfficialCloudWorkerUpload(accounts, Path.Combine(_path, "cache"),
            explicitEnable: true, offlineWorker: fake.NewEdgeHandler(), backgroundUploader: uploader);
        var opId = await transfer.StageAsync(scope, "objects/bg-slice.bin", createOnly: true, ifMatch: null,
            (path, ct) => File.WriteAllBytesAsync(path, payload, ct), default);
        using (SyncByteProgressScope.Enter((sent, _) => reportedBytes = sent))
            await transfer.CommitAsync(scope, opId, "objects/bg-slice.bin", createOnly: true, ifMatch: null, default);
        Assert.Single(observedSlices);
        Assert.False(File.Exists(observedSlices[0]));
        Assert.Equal(payload.Length, reportedBytes);
        Assert.Equal(1, fake.CompleteCalls);
    }

    private sealed class FakeBackgroundUploader(
        Func<OfficialCloudBackgroundUploadRequest, Action<long>, CancellationToken, Task<OfficialCloudBackgroundUploadResult>> upload)
        : IOfficialCloudBackgroundUploader
    {
        public Task<OfficialCloudBackgroundUploadResult> UploadSliceAsync(
            OfficialCloudBackgroundUploadRequest request,
            Action<long> onBytesSent,
            CancellationToken cancellationToken) =>
            upload(request, onBytesSent, cancellationToken);
    }

    private sealed class DelegatingCallbackHandler(
        HttpMessageHandler inner,
        Func<HttpRequestMessage, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>, CancellationToken, Task<HttpResponseMessage>> handler)
        : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, base.SendAsync, cancellationToken);
    }

    private sealed class ThrottledSinkStream(TimeSpan chunkDelay) : Stream
    {
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => BytesWritten += count;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(chunkDelay, cancellationToken);
            BytesWritten += buffer.Length;
        }
    }
}
