using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudWorkerUploadTests
{
    private static HttpResponseMessage UploadConflict(string code, int? seconds = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Conflict);
        response.Headers.Add("X-Libzora-Error", code);
        if (seconds is { } delay) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(delay));
        return response;
    }

    [Fact]
    public async Task MultipartRecoveryWaitsOnSameOperationThenReplacesOnlyRetiredUpload()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        using var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        var key = "regions/international/libzora/objects/encrypted/" + new string('a', 64) + "/" + new string('b', 64);
        var bytes = new byte[OfficialCloudWorkerUpload.MinPartBytes + 1];
        "LIBZORA-SYNC3"u8.CopyTo(bytes);
        var requests = new List<Guid>();
        var wait = new Stopwatch();
        fake.OnControl = (route, body) =>
        {
            if (route != "/api/cloud-sync/uploads/init") return null;
            using var doc = JsonDocument.Parse(body!);
            requests.Add(doc.RootElement.GetProperty("operationId").GetGuid());
            if (requests.Count == 1)
            {
                wait.Start();
                return UploadConflict("cloud_multipart_recovery_pending", 2);
            }
            if (requests.Count != 2) return null;
            wait.Stop();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                uploadId = Guid.NewGuid(), transport = "worker", partBytes = OfficialCloudWorkerUpload.MinPartBytes,
                partCount = 2, bytes = bytes.Length, state = "retired", completedParts = Array.Empty<int>(),
                expiresAt = DateTimeOffset.UtcNow.AddHours(1), completeBy = DateTimeOffset.UtcNow.AddHours(1)
            }) };
        };
        using var input = new MemoryStream(bytes, false);
        await store.PutAsync(key, input, "application/octet-stream", default);
        Assert.True(wait.Elapsed >= TimeSpan.FromSeconds(1.9));
        Assert.Equal(3, requests.Count);
        Assert.Equal(requests[0], requests[1]);
        Assert.NotEqual(requests[1], requests[2]);
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.False(File.Exists(Path.Combine(Checkpoint(requests[0]), "resume.json")));
    }

    [Fact]
    public async Task CompletionWaitsForRetryAfterBeforeReconcilingWithoutResendingParts()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var wait = new Stopwatch();
        var calls = 0;
        fake.OnControl = (route, _) =>
        {
            if (route == "/api/cloud-sync/uploads/complete" && ++calls == 1)
            {
                wait.Start();
                return UploadConflict("cloud_upload_not_ready", 2);
            }
            if (route == "/api/cloud-sync/uploads/status") wait.Stop();
            return null;
        };
        await transfer.CommitAsync(scope, id, SnapshotKey, true, null, default);
        Assert.True(wait.Elapsed >= TimeSpan.FromSeconds(1.9));
        Assert.Equal(2, calls);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Single(fake.WorkerParts);
    }

    [Theory]
    [InlineData("init", "cloud_multipart_recovery_pending")]
    [InlineData("complete", "cloud_upload_not_ready")]
    public async Task CancellationDuringPerUploadWaitKeepsCheckpoint(string action, string code)
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        using var cancellation = new CancellationTokenSource();
        fake.OnControl = (route, _) =>
        {
            if (route != "/api/cloud-sync/uploads/" + action) return null;
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(50));
            return UploadConflict(code, 2);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, cancellation.Token));
        Assert.Equal(0, fake.StatusCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Theory]
    [InlineData("cloud_delta_commit_conflict", true)]
    [InlineData("cloud_reclaim_conflict", false)]
    public async Task OnlyCommitIdConflictAtRegistrationAllowsRebuildingTheDelta(string code, bool rebuild)
    {
        using var fake = new FakeCloud { OnControl = (route, _) => route == "/api/cloud-sync/uploads/references" ? UploadConflict(code) : null };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        using var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        var bytes = new byte[64];
        "LIBZORA-SYNC3"u8.CopyTo(bytes);
        using var input = new MemoryStream(bytes, false);
        var error = await Assert.ThrowsAsync<SyncConflictException>(() => PutFixtureAsync(store, "regions/international/" + SnapshotKey, input));
        Assert.Equal(rebuild, error.InnerException is OfficialCloudQaObjectStore.DeltaCommitAlreadyUsedException);
        Assert.Empty(fake.WorkerParts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredCommitCannotBeReboundAfterInterruptedSnapshot(bool lostRegistrationReply)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        const string key = "regions/international/" + SnapshotKey;
        var commit = Guid.NewGuid().ToString("N");
        var registrations = new List<string>();
        fake.OnControl = (route, body) =>
        {
            if (route != "/api/cloud-sync/uploads/references") return null;
            using var doc = JsonDocument.Parse(body!);
            registrations.Add(doc.RootElement.GetProperty("commitId").GetString()!);
            if (lostRegistrationReply && registrations.Count == 1) throw new HttpRequestException();
            return null;
        };
        async Task Publish(string id)
        {
            using var store = new OfficialCloudQaObjectStore(accounts, settings, Path.Combine(_path, "cache"), new(),
                workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
            await store.VerifyReadyAsync(default);
            store.SetDeltaCommit(key, id);
            await store.SetSnapshotReferencesAsync(key, [], [], true, default);
            var bytes = new byte[64];
            "LIBZORA-SYNC3"u8.CopyTo(bytes);
            using var input = new MemoryStream(bytes, false);
            await store.PutAsync(key, input, "application/octet-stream", default);
        }
        if (lostRegistrationReply) await Assert.ThrowsAnyAsync<HttpRequestException>(() => Publish(commit));
        else await Assert.ThrowsAsync<SyncRateLimitedException>(() => Publish(commit));
        fake.Fault = null;
        var collision = await Assert.ThrowsAsync<SyncConflictException>(() => Publish(commit));
        Assert.IsType<OfficialCloudQaObjectStore.DeltaCommitAlreadyUsedException>(collision.InnerException);
        Assert.Equal(1, fake.AbortCalls);
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(commit, Assert.Single(registrations));
        var replacement = Guid.NewGuid().ToString("N");
        await Publish(replacement);
        Assert.Equal(new[] { commit, replacement }, registrations);
        Assert.Equal(1, fake.CompleteCalls);
    }
}
