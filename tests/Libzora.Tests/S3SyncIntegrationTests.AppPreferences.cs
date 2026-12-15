using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public void PreferenceProjectionExcludesDeviceOnlyChanges()
    {
        var original = new AppSettings();
        Assert.False(S3SyncService.HaveSyncedAppSettingsChanged(original, original with
        {
            AutoConnectDevice = !original.AutoConnectDevice,
            NetworkEnabled = !original.NetworkEnabled,
            DefaultReaderLayout = original.DefaultReaderLayout with { BodyBottomPadding = 44 }
        }));
        Assert.True(S3SyncService.HaveSyncedAppSettingsChanged(original, original with
        {
            ShowSyncStatusIcon = !original.ShowSyncStatusIcon
        }));
    }

    [Fact]
    public async Task PreferenceEditsOnDifferentDevicesConvergeWithoutRestampingOrPingPong()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var storeA = new AppSettingsStore(a.Paths);
        var storeB = new AppSettingsStore(b.Paths);
        await a.SyncAsync();
        await b.SyncAsync();
        await storeA.SaveAsync((await storeA.LoadAsync()) with { ShowSyncStatusIcon = false });
        await storeB.SaveAsync((await storeB.LoadAsync()) with { AutoBackupEnabled = true, AutoBackupRetention = 23 });
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        foreach (var store in new[] { storeA, storeB })
        {
            var merged = await store.LoadAsync();
            Assert.False(merged.ShowSyncStatusIcon);
            Assert.True(merged.AutoBackupEnabled);
            Assert.Equal(23, merged.AutoBackupRetention);
        }
        var before = bucket.WriteCount;
        await storeB.SaveAsync((await storeB.LoadAsync()) with { AutoConnectDevice = false });
        Assert.Equal(0, (await b.SyncAsync()).SettingsApplied);
        Assert.Equal(0, (await a.SyncAsync()).SettingsApplied);
        Assert.Equal(before, bucket.WriteCount);
    }

    [Fact]
    public async Task PreferenceTieBreakIsStableAndBackupPolicyIsAtomic()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        var storeA = new AppSettingsStore(a.Paths);
        var storeB = new AppSettingsStore(b.Paths);
        var at = DateTime.UtcNow.AddMinutes(-2);
        await storeA.SaveAsync(new AppSettings { AutoBackupEnabled = true, AutoBackupRetention = 7 });
        await storeB.SaveAsync(new AppSettings { AutoBackupEnabled = false, AutoBackupRetention = 17 });
        File.SetLastWriteTimeUtc(a.Paths.Settings, at);
        File.SetLastWriteTimeUtc(b.Paths.Settings, at);
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        var aWins = string.CompareOrdinal(a.Id, b.Id) > 0;
        foreach (var store in new[] { storeA, storeB })
        {
            var current = await store.LoadAsync();
            Assert.Equal(aWins, current.AutoBackupEnabled);
            Assert.Equal(aWins ? 7 : 17, current.AutoBackupRetention);
        }
        // After observing that version, even a clock rollback must not hide a later edit.
        await b.SaveAppSettingsAsync(29, at.AddMinutes(-10));
        await b.SyncAsync();
        await a.SyncAsync();
        Assert.Equal(29, (await storeA.LoadAsync()).AutoBackupRetention);
        Assert.Equal(0, (await b.SyncAsync()).SettingsApplied);
    }

    [Fact]
    public async Task PreferenceLegacyOmissionsAndForwardedStaleClocksDoNotResetOtherValues()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        await a.SaveAppSettingsAsync(21);
        await a.SyncAsync();
        await b.SyncAsync();
        var legacy = bucket.Snapshot(b.SnapshotKey);
        legacy.Settings!.AppFieldVersions = null;
        legacy.Settings.AppUpdatedAt = legacy.Settings.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        legacy.Settings.App = new S3SyncAppSettings { ShowSyncStatusIcon = false, AutoBackupEnabled = true };
        bucket.Objects[b.SnapshotKey] = MemoryBucket.Encode(legacy);
        await a.SyncAsync();
        var settings = await new AppSettingsStore(a.Paths).LoadAsync();
        Assert.False(settings.ShowSyncStatusIcon);
        Assert.False(settings.AutoBackupEnabled);
        Assert.Equal(21, settings.AutoBackupRetention);

        var forwarded = bucket.Snapshot(a.SnapshotKey);
        forwarded.DeviceId = b.Id;
        forwarded.Settings!.App.ShowSyncStatusIcon = true;
        forwarded.Settings.AppUpdatedAt = forwarded.Settings.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(2);
        bucket.Objects[b.SnapshotKey] = MemoryBucket.Encode(forwarded);
        await a.SyncAsync();
        Assert.True((await new AppSettingsStore(a.Paths).LoadAsync()).ShowSyncStatusIcon);
    }

    [Fact]
    public async Task PreferenceInterruptedPublishRetainsIndividualProvenanceAfterRestart()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        await a.SaveAppSettingsAsync(11, DateTime.UtcNow.AddMinutes(-3));
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SaveAppSettingsAsync(15, DateTime.UtcNow.AddMinutes(-2));
        await a.SyncAsync();
        var original = bucket.Snapshot(a.SnapshotKey).Settings!.AppFieldVersions!["AutoBackup"];
        await new AppSettingsStore(b.Paths).SaveAsync(new AppSettings { AutoBackupRetention = 11, ShowSyncStatusIcon = false });
        bucket.BeforePut = (key, _) => key == b.SnapshotKey ? throw new IOException("Test interruption") : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => b.SyncAsync());
        bucket.BeforePut = null;
        var restarted = new S3SyncService(b.Paths, new TestHelpers.PlaintextSecretProtector(), _ => new MemoryClient(bucket), TestHelpers.ActivatedFeatures);
        await restarted.SyncAsync(b.Id, b.Settings);
        var published = bucket.Snapshot(b.SnapshotKey).Settings!;
        Assert.Equal(original, published.AppFieldVersions!["AutoBackup"]);
        Assert.False(published.App.ShowSyncStatusIcon);
    }
}
