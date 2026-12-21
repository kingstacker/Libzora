using System.Net;
using System.Reflection;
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
        Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(5), handler.ConnectTimeout);
        using var other = NewAccounts(fake);
        Assert.NotSame(pool, OfficialCloudHttpPool.For(other));
        using var product = NewAccounts(fake, product: true);
        var factory = new OfficialCloudProviderFactory(product, Path.Combine(_path, "private"));
        Assert.Equal(2, factory.Descriptor.Capabilities.MaxConcurrentRequests);
        Assert.Equal(6, factory.Descriptor.Capabilities.MaxConcurrentDownloads);
    }
}
