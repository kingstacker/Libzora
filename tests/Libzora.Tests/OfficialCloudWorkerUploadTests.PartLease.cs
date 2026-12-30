using System.Diagnostics;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudWorkerUploadTests
{
    private sealed class LeaseClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LongPartLeaseSurvivesReopenWithoutTicketStatusOrAbortUntilDeadline(bool ticket)
    {
        var clock = new LeaseClock();
        using var fake = new FakeCloud { HonorRequestedPartBytes = true };
        using var accounts = new AccountService(new AppPaths(_path), new TestHelpers.PlaintextSecretProtector(),
            fake.AccountClient, clock: clock, dataRegion: AccountRegion.International);
        var scope = await LoginAsync(accounts);
        var conflicts = 0;
        HttpResponseMessage Conflict()
        {
            conflicts++;
            return UploadConflict("cloud_object_busy", 420);
        }
        if (ticket) fake.OnControl = (route, _) => route == "/api/cloud-sync/uploads/part" ? Conflict() : null;
        Guid id;
        using (var transfer = new OfficialCloudWorkerUpload(accounts, Path.Combine(_path, "cache"), explicitEnable: true,
                   offlineWorker: new Handler((_, _) => Task.FromResult(Conflict()))))
        {
            id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var error = await Assert.ThrowsAsync<CloudPartLeaseException>(() =>
                transfer.CommitAsync(scope, id, SnapshotKey, true, null, deadline.Token));
            Assert.Equal(TimeSpan.FromSeconds(420), error.RetryAfter);
            Assert.Contains("420", error.Message);
        }
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
        using var reopened = Transfer(accounts, fake);
        clock.Now = clock.Now.AddSeconds(419);
        var pending = await Assert.ThrowsAsync<CloudPartLeaseException>(() =>
            reopened.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(TimeSpan.FromSeconds(1), pending.RetryAfter);
        await Assert.ThrowsAsync<CloudPartLeaseException>(() => reopened.AbortAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(1, conflicts);
        Assert.Equal(0, fake.StatusCalls);
        Assert.Equal(0, fake.AbortCalls);
        clock.Now = clock.Now.AddSeconds(1);
        fake.Fault = "status_publishes";
        await reopened.CommitAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(1, conflicts);
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Fact]
    public async Task PartDelayReachesSchedulerWithoutThrottlingUnrelatedReads()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        using var store = RepairStore(accounts, scope, fake);
        var requests = 0;
        fake.OnControl = (route, _) =>
        {
            if (route != "/api/cloud-sync/uploads/part") return null;
            requests++;
            return UploadConflict("cloud_object_busy", 420);
        };
        using var input = new MemoryStream(RepairEnvelope(1), false);
        Task Upload() => store.PutAsync(RepairKey, input, "application/octet-stream", default);
        var busy = await Assert.ThrowsAsync<SyncRateLimitedException>(Upload);
        Assert.Equal(TimeSpan.FromSeconds(420), busy.RetryAfter);
        Assert.False(await store.ExistsAsync("regions/international/" + SnapshotKey, default));
        input.Position = 0;
        await Assert.ThrowsAsync<SyncRateLimitedException>(Upload);
        Assert.Equal(1, requests);
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(0, fake.StatusCalls);
        Assert.Equal(0, fake.AbortCalls);
    }

    [Fact]
    public async Task ShortPartLeaseWaitsBeforeReconciliationAndReissuesOnlyMissingPart()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var wait = new Stopwatch();
        fake.OnControl = (route, _) =>
        {
            if (route == "/api/cloud-sync/uploads/status") wait.Stop();
            if (route != "/api/cloud-sync/uploads/part" || wait.Elapsed != TimeSpan.Zero) return null;
            wait.Start();
            return UploadConflict("cloud_object_busy", 1);
        };
        await transfer.CommitAsync(scope, id, SnapshotKey, true, null, default);
        Assert.True(wait.Elapsed >= TimeSpan.FromMilliseconds(950));
        Assert.Equal(1, fake.StatusCalls);
        Assert.Single(fake.WorkerParts);
        Assert.Equal(1, fake.CompleteCalls);
    }
}
