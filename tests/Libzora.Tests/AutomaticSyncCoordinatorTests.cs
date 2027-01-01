using Libzora.Core;

namespace Libzora.Tests;

public sealed class AutomaticSyncCoordinatorTests
{
    [Fact]
    public void PendingChangesOverrideIntervalButNotReadiness()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(AutomaticSyncCoordinator.IsDue(false, now, now, 30));
        Assert.True(AutomaticSyncCoordinator.IsDue(true, now, now, 30));
        Assert.True(AutomaticSyncCoordinator.IsDue(false, now.AddMinutes(-30), now, 30));
        Assert.False(AutomaticSyncCoordinator.IsReady(new S3SyncSettings(), true, true, false, false, false));
        var configured = new S3SyncSettings { Provider = SyncProvider.WebDav, WebDavEndpoint = "https://example.test", EncryptionKey = "sync-key", Enabled = true };
        Assert.True(AutomaticSyncCoordinator.IsReady(configured, true, true, false, false, false));
        Assert.False(AutomaticSyncCoordinator.IsReady(configured with { EncryptionKey = "" }, true, true, false, false, false));
        Assert.False(AutomaticSyncCoordinator.IsReady(configured, true, true, true, false, false));
        Assert.False(AutomaticSyncCoordinator.IsReady(configured, true, true, false, true, false));
        Assert.False(AutomaticSyncCoordinator.IsReady(configured, true, true, false, false, true));
        Assert.False(AutomaticSyncCoordinator.IsReady(configured, true, false, false, false, false));
    }

    [Fact]
    public async Task CheckpointsContinueForConcurrentWritesButStopAfterThree()
    {
        var runs = 0;
        await AutomaticSyncCoordinator.RunCheckpointsAsync(_ =>
        {
            runs++;
            return Task.FromResult(true);
        }, () => true, CancellationToken.None);
        Assert.Equal(3, runs);
    }

    [Fact]
    public async Task FailedCheckpointDoesNotRetry()
    {
        var runs = 0;
        await AutomaticSyncCoordinator.RunCheckpointsAsync(_ =>
        {
            runs++;
            return Task.FromResult(false);
        }, () => true, CancellationToken.None);
        Assert.Equal(1, runs);
    }
}

public sealed class PreferenceBatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DeltaReadingDeadlineDoesNotSlideOrDelayExitAndAnnotations()
    {
        var clock = new LocalSyncChanges();
        clock.MarkChanged(LocalDataChangeKind.ReadingProgress, Now, true);
        clock.MarkChanged(LocalDataChangeKind.ReadingStats, Now.AddSeconds(40), true);
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Delay(Now.AddSeconds(40)));
        var captured = clock.BeginPass();
        clock.MarkChanged(LocalDataChangeKind.ReadingProgress, Now.AddSeconds(46), true);
        clock.MarkSynced(captured);
        Assert.Equal(TimeSpan.FromSeconds(45), clock.Delay(Now.AddSeconds(46)));
        clock.MarkChanged(LocalDataChangeKind.Annotation, Now.AddSeconds(47));
        clock.MarkChanged(LocalDataChangeKind.ReadingProgress, Now.AddSeconds(47), true);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.Delay(Now.AddSeconds(47)));
        clock.FlushDataDebounce(Now.AddSeconds(47));
        Assert.Equal(TimeSpan.Zero, clock.Delay(Now.AddSeconds(47)));
    }

    [Fact]
    public void ConcurrentSettingsAreBatchedButCannotStarve()
    {
        var clock = new LocalSyncChanges();
        for (var n = 0; n < 30; n++)
        {
            var at = Now.AddSeconds(10 * n);
            clock.MarkChanged(LocalDataChangeKind.Settings, at);
            Assert.Equal(TimeSpan.FromSeconds(Math.Min(60, 300 - 10 * n)), clock.Delay(at));
        }
        Assert.Equal(TimeSpan.Zero, clock.Delay(Now.AddMinutes(5)));
        var captured = clock.BeginPass();
        clock.AutomaticStarted(Now.AddMinutes(5));
        clock.MarkChanged(LocalDataChangeKind.ReadingLayout, Now.AddSeconds(305));
        clock.MarkSynced(captured);
        Assert.True(clock.HasPendingChanges);
        Assert.Equal(TimeSpan.FromSeconds(115), clock.Delay(Now.AddSeconds(305)));
        clock.MarkChanged(LocalDataChangeKind.Settings, Now.AddSeconds(415));
        Assert.Equal(TimeSpan.FromSeconds(60), clock.Delay(Now.AddSeconds(415)));
        clock.MarkSynced(clock.BeginPass());
        Assert.False(clock.HasPendingChanges);
    }

    [Fact]
    public void ProgressCanCarryPreferencesButNeverBypassAServerThrottle()
    {
        var clock = new LocalSyncChanges();
        clock.AutomaticStarted(Now);
        clock.MarkChanged(LocalDataChangeKind.ReadingProgress, Now);
        clock.MarkChanged(LocalDataChangeKind.Settings, Now.AddSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(2), clock.Delay(Now.AddSeconds(1)));
        clock.Throttle(Now, TimeSpan.FromMinutes(3));
        clock.MarkChanged(LocalDataChangeKind.Bookmark, Now.AddSeconds(10));
        Assert.False(clock.CanFlushAtExit(Now.AddSeconds(179)));
        Assert.True(clock.CanFlushAtExit(Now.AddMinutes(3)));
        Assert.Equal(TimeSpan.FromSeconds(170), clock.Delay(Now.AddSeconds(10)));
        var captured = clock.BeginPass();
        clock.SwitchTarget();
        Assert.False(clock.CanFlushAtExit(Now));
        clock.MarkChanged(LocalDataChangeKind.Settings, Now);
        clock.MarkSynced(captured);
        Assert.Equal(TimeSpan.FromSeconds(60), clock.Delay(Now));
    }

    [Fact]
    public void AnnotationsAndBookmarksUseFastDebounce()
    {
        var clock = new LocalSyncChanges();
        clock.AutomaticStarted(Now);
        clock.MarkChanged(LocalDataChangeKind.ReadingProgress, Now);
        Assert.True(clock.HasPendingChanges);
        Assert.False(clock.HasImmediateDataChanges);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Delay(Now));

        clock.MarkChanged(LocalDataChangeKind.Annotation, Now);
        Assert.True(clock.HasImmediateDataChanges);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.Delay(Now));
        Assert.Equal(TimeSpan.Zero, clock.Delay(Now.AddMilliseconds(250)));

        clock.MarkChanged(LocalDataChangeKind.Bookmark, Now.AddSeconds(2));
        Assert.True(clock.HasImmediateDataChanges);
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.Delay(Now.AddSeconds(2)));

        clock.MarkSynced(clock.BeginPass());
        Assert.False(clock.HasImmediateDataChanges);
        clock.MarkChanged(LocalDataChangeKind.ReadingStats, Now.AddSeconds(5));
        Assert.False(clock.HasImmediateDataChanges);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Delay(Now.AddSeconds(5)));
    }

    [Fact]
    public void RemotePushBypassesRoutineCooldownButRespectsServerThrottle()
    {
        var clock = new LocalSyncChanges();
        clock.AutomaticStarted(Now);
        // Ordinary automatic sync waits 2 minutes, while SSE remote push is immediate.
        Assert.Equal(TimeSpan.FromMinutes(2), clock.Delay(Now));
        Assert.Equal(TimeSpan.Zero, clock.RemotePushDelay(Now));

        // Explicit server 429 throttle still gates SSE remote push.
        clock.Throttle(Now, TimeSpan.FromSeconds(45));
        Assert.Equal(TimeSpan.FromSeconds(45), clock.RemotePushDelay(Now));
        Assert.Equal(TimeSpan.Zero, clock.RemotePushDelay(Now.AddSeconds(45)));
    }

    [Fact]
    public void OfficialTargetIsStableButRejectsAccountKeyAndCloudResetChanges()
    {
        var settings = new S3SyncSettings
        {
            Provider = SyncProvider.OfficialCloud, AccountRegion = AccountRegion.International,
            AccountUserId = Guid.NewGuid(), AccountServerUrl = "https://account.example.invalid",
            EncryptionKey = "fixture-key", OfficialCloudGeneration = 2
        };
        var stored = new Libzora.Infrastructure.S3SyncStoredSettings("fixture-device", settings);
        Assert.True(SyncScheduleTarget.Same(stored, stored with { Settings = settings with { IntervalMinutes = 4 } }));
        foreach (var other in new[] { settings with { AccountUserId = Guid.NewGuid() },
            settings with { AccountRegion = AccountRegion.China }, settings with { EncryptionKey = "other-key" },
            settings with { OfficialCloudGeneration = 3 }, settings with { AccountServerUrl = "https://other.example.invalid" } })
            Assert.False(SyncScheduleTarget.Same(stored, stored with { Settings = other }));
    }

    [Theory]
    [InlineData(SyncProvider.S3)]
    [InlineData(SyncProvider.WebDav)]
    public void AQueuedTargetDoesNotAdoptChangedCredentials(SyncProvider provider)
    {
        var settings = new S3SyncSettings { Provider = provider };
        var stored = new Libzora.Infrastructure.S3SyncStoredSettings("fixture", settings);
        var other = provider == SyncProvider.S3 ? settings with { SecretKey = "changed" }
            : settings with { WebDavPassword = "changed" };
        Assert.False(SyncScheduleTarget.Same(stored, stored with { Settings = other }));
    }

    [Fact]
    public void TargetIncludesDeviceAccountRegionAndProviderRoot()
    {
        var settings = new S3SyncSettings { Provider = SyncProvider.WebDav, Prefix = "one", AccountUserId = Guid.NewGuid() };
        var stored = new Libzora.Infrastructure.S3SyncStoredSettings("test", settings);
        Assert.True(SyncScheduleTarget.Same(stored, stored with { Settings = settings with { IntervalMinutes = 6 } }));
        Assert.False(SyncScheduleTarget.Same(stored, stored with { DeviceId = "other" }));
        foreach (var other in new[] { settings with { AccountRegion = AccountRegion.International },
            settings with { AccountUserId = Guid.NewGuid() }, settings with { Prefix = "two" },
            settings with { WebDavUsername = "other" }, settings with { Provider = SyncProvider.ICloud } })
            Assert.False(SyncScheduleTarget.Same(stored, stored with { Settings = other }));
    }
}
