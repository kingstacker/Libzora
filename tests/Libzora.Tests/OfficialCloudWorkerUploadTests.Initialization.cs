using System.Security.Cryptography;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudWorkerUploadTests
{
    [Fact]
    public async Task SnapshotRecoversLostInitializationBeforeReplacingCurrentCiphertext()
    {
        using var fake = new FakeCloud { Fault = "lost-init", PreservePendingInitialization = true };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var old = new byte[64]; "LIBZORA-SYNC3"u8.CopyTo(old);
        var current = new byte[80]; "LIBZORA-SYNC3"u8.CopyTo(current); current[^1] = 7;
        OfficialCloudQaObjectStore Store() => new(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        const string key = "regions/international/" + SnapshotKey;
        using (var first = Store())
        using (var input = new MemoryStream(old, false))
            await Assert.ThrowsAnyAsync<IOException>(() => first.PutAsync(key, input, "application/octet-stream", default));
        var operation = Assert.Single(fake.Operations);
        Assert.True(File.Exists(Path.Combine(Checkpoint(operation), "resume.json")));
        using (var second = Store())
        using (var input = new MemoryStream(current, false))
            await second.PutAsync(key, input, "application/octet-stream", default);
        Assert.Equal(3, fake.InitCalls);
        Assert.Equal(operation, fake.Operations[1]); // Recover original operation, not a new pending key.
        Assert.NotEqual(operation, fake.Operations[2]);
        Assert.Equal(1, fake.AbortCalls);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.Single(fake.WorkerParts);
        Assert.Equal(SHA256.HashData(current), fake.PartDigests[1]);
        Assert.False(File.Exists(Path.Combine(Checkpoint(operation), "resume.json")));
    }

    [Fact]
    public async Task FailedLocalUploadIdPublicationKeepsTheOriginalOperationForAbortRecovery()
    {
        using var fake = new FakeCloud { PreservePendingInitialization = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var obstructed = Path.Combine(Checkpoint(id), "resume.tmp");
        Directory.CreateDirectory(obstructed);
        await Assert.ThrowsAnyAsync<IOException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
        Directory.Delete(obstructed); // Remove only this test's synthetic obstruction.
        await transfer.AbortAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(new[] { id, id }, fake.Operations);
        Assert.Equal(1, fake.AbortCalls);
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Theory]
    [InlineData("init-throttle")]
    [InlineData("init-failure")]
    [InlineData("init-unauthorized")]
    [InlineData("init-malformed")]
    public async Task FailedInitializationRecoveryKeepsTheOriginalCheckpoint(string fault)
    {
        using var fake = new FakeCloud { Fault = "lost-init", PreservePendingInitialization = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAnyAsync<IOException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        var manifest = await File.ReadAllBytesAsync(Path.Combine(Checkpoint(id), "resume.json"));
        fake.Fault = fault;
        await Assert.ThrowsAnyAsync<Exception>(() => transfer.AbortAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(manifest, await File.ReadAllBytesAsync(Path.Combine(Checkpoint(id), "resume.json")));
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(0, fake.CompleteCalls);
        fake.Fault = null;
        await transfer.AbortAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(1, fake.AbortCalls);
        Assert.Equal(new[] { id, id }, fake.Operations);
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Theory]
    [InlineData("init-ready")]
    [InlineData("init-expired")]
    public async Task RecoveredTerminalInitializationDiscardsOnlyItsLocalCheckpoint(string state)
    {
        using var fake = new FakeCloud { Fault = "lost-init", PreservePendingInitialization = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAnyAsync<IOException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        fake.Fault = state;
        var published = await transfer.AbortAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(state == "init-ready", published is not null);
        Assert.Equal(0, fake.AbortCalls);
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Fact]
    public async Task LostInitializationCommitResumesTheExactCiphertext()
    {
        using var fake = new FakeCloud { Fault = "lost-init", PreservePendingInitialization = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(Checkpoint(id), "ciphertext.bin"));
        await Assert.ThrowsAnyAsync<IOException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        await transfer.CommitAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(new[] { id, id }, fake.Operations);
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.Equal(SHA256.HashData(bytes), fake.PartDigests[1]);
    }
}
