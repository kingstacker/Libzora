using Avalonia.Threading;
using Libzora.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task ExternalChangeNearLocalChangeStillRefreshesTheShelf() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        await SeedLayoutLibrary(scope);
        scope.Call("InitializeCrossProcessDatabaseWatcher");
        var bookId = scope.Window.ViewModel.Books[0].Book.Id;
        await using var db = new SqliteConnection($"Data Source={scope.Paths.Database}");
        await db.OpenAsync();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE Books SET Title='External title' WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", bookId.ToString());
        await command.ExecuteNonQueryAsync();
        scope.Set("_lastInProcessDataChangeUtc", DateTime.UtcNow);
        scope.Call("ScheduleCrossProcessDatabaseRefresh");
        Dispatcher.UIThread.RunJobs();
        Assert.True(scope.Field<DispatcherTimer>("_crossProcessDataRefreshTimer").IsEnabled);
        scope.Call("CrossProcessDataRefreshTimer_Tick", null, EventArgs.Empty);
        await Until(() => scope.Window.ViewModel.Books.Any(card => card.Book.Id == bookId && card.Book.Title == "External title"));
    });

    [Fact]
    public Task SyncDatabaseNotificationsDoNotQueueAnotherSync() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Call("InitializeCrossProcessDatabaseWatcher");
        scope.Set("_lastInProcessDataChangeUtc", DateTime.MinValue);
        scope.Set("_s3SyncBusy", true);
        scope.Call("ScheduleCrossProcessDatabaseRefresh");
        scope.Set("_s3SyncBusy", false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(scope.Field<DispatcherTimer>("_crossProcessDataRefreshTimer").IsEnabled);

        // Genuine service writes during sync must remain pending.
        scope.Set("_s3SyncBusy", true);
        var version = scope.Field<LocalSyncChanges>("_localSyncChanges").CaptureVersion();
        scope.Call("HandleLocalDataChanged", LocalDataChangeKind.Bookmark);
        Assert.Equal(version + 1, scope.Field<LocalSyncChanges>("_localSyncChanges").CaptureVersion());
        scope.Call("CrossProcessDataRefreshTimer_Tick", null, EventArgs.Empty);
        Assert.Equal(version + 1, scope.Field<LocalSyncChanges>("_localSyncChanges").CaptureVersion());

        scope.Set("_s3SyncBusy", false);
        scope.Set("_lastInProcessDataChangeUtc", DateTime.UtcNow);
        scope.Call("ScheduleCrossProcessDatabaseRefresh");
        Dispatcher.UIThread.RunJobs();
        Assert.True(scope.Field<DispatcherTimer>("_crossProcessDataRefreshTimer").IsEnabled);
        Assert.False(scope.Field<bool>("_crossProcessRefreshNeedsSync"));
        scope.Field<DispatcherTimer>("_crossProcessDataRefreshTimer").Stop();

        scope.Set("_lastInProcessDataChangeUtc", DateTime.MinValue);
        scope.Call("ScheduleCrossProcessDatabaseRefresh");
        Dispatcher.UIThread.RunJobs();
        Assert.True(scope.Field<DispatcherTimer>("_crossProcessDataRefreshTimer").IsEnabled);
        Assert.True(scope.Field<bool>("_crossProcessRefreshNeedsSync"));
        scope.Field<DispatcherTimer>("_crossProcessDataRefreshTimer").Stop();
    });

    [Fact]
    public Task OnlyRoamingPreferencesQueueAndMinuteTickCannotSkipBatching() => Run(async () =>
    {
        var sync = new PortableSyncService();
        await using var scope = await TestWindow.Create(syncService: sync);
        var changes = scope.Field<LocalSyncChanges>("_localSyncChanges");
        var oldVersion = changes.CaptureVersion();
        scope.Get<Avalonia.Controls.TextBox>("CalibrePathBox").Text = "local-only";
        Assert.True(await scope.Call<Task<bool>>("FlushAppSettingsAsync"));
        Assert.Equal(oldVersion, changes.CaptureVersion());

        var profile = new S3SyncSettings { Provider = SyncProvider.WebDav, ProviderChosenByUser = true,
            WebDavEndpoint = "https://fixture.invalid", EncryptionKey = Guid.NewGuid().ToString("N"), Enabled = true };
        sync.StoredSettings = new("test-device", profile);
        scope.Set("_s3SyncStoredSettings", sync.StoredSettings);
        scope.Call("PopulateS3SyncControls", (object?)null);
        Assert.False(scope.Field<bool>("_s3SettingsDirty"));
        scope.Get<Avalonia.Controls.ToggleSwitch>("NetworkEnabledCheck").IsChecked = true;
        scope.Get<Avalonia.Controls.ToggleSwitch>("GridGalleryDisplayCheck").IsChecked = true;
        Assert.True(await scope.Call<Task<bool>>("FlushAppSettingsAsync"));
        Assert.True(changes.HasPendingChanges);
        Assert.InRange(scope.Field<DispatcherTimer>("_s3LocalChangeSyncTimer").Interval.TotalSeconds, 50, 60);
        await scope.Call<Task>("RunAutomaticS3SyncIfDueAsync");
        await scope.Call<Task>("RunPendingS3LocalChangeSyncAsync");
        Assert.Equal(0, sync.SyncCount);

        Assert.True(await scope.Call<Task<bool>>("RunS3SyncAsync", false, CancellationToken.None));
        Assert.Equal(1, sync.SyncCount);
        Assert.False(changes.HasPendingChanges);
        await scope.Call<Task>("RunLifecycleS3SyncAsync", true, CancellationToken.None);
        Assert.Equal(1, sync.SyncCount);
        scope.Get<Avalonia.Controls.ToggleSwitch>("GridGalleryDisplayCheck").IsChecked = false;
        scope.RequestQuit();
        await Until(() => !scope.Window.IsVisible);
        Assert.Equal(2, sync.SyncCount);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingReaderDuringSyncFlushesProgressAndQueuesOneFollowUp(bool pendingRemoteChange) => Run(async () =>
    {
        // Bootstrap the isolated international modules first. Production rejects
        // injecting an externally created library/sync service across regions.
        await using var scope = await TestWindow.Create(initialAccountRegion: AccountRegion.International);
        var sync = new PortableSyncService();
        scope.Set("_s3SyncService", sync);
        scope.Get<Avalonia.Controls.ToggleSwitch>("NetworkEnabledCheck").IsChecked = true;
        Assert.True(await scope.Call<Task<bool>>("FlushAppSettingsAsync"));
        sync.StoredSettings = new("test-device", new S3SyncSettings
        {
            Provider = SyncProvider.OfficialCloud,
            AccountRegion = AccountRegion.International,
            ProviderChosenByUser = true,
            EncryptionKey = Guid.NewGuid().ToString("N"),
            Enabled = true,
            AutomaticSyncEnabled = true
        });
        scope.Set("_s3SyncStoredSettings", sync.StoredSettings);
        scope.Set("_readerIsPdf", true);
        var changes = scope.Field<LocalSyncChanges>("_localSyncChanges");
        var firstPass = new TaskCompletionSource<S3SyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.PendingSync = firstPass.Task;
        var running = scope.Call<Task<bool>>("RunS3SyncAsync", true, CancellationToken.None);
        try
        {
            await Until(() => sync.SyncCount == 1);
            scope.Call("HandleLocalDataChanged", LocalDataChangeKind.ReadingProgress);
            Assert.True(changes.Delay(DateTimeOffset.UtcNow) > TimeSpan.FromSeconds(30));
            scope.Set("_pendingRemoteSyncAfterReader", pendingRemoteChange);
            await scope.Call<Task>("CloseReaderCoreAsync", false);

            Assert.Equal(TimeSpan.Zero, changes.Delay(DateTimeOffset.UtcNow));
            Assert.True(changes.HasPendingChanges);
            Assert.Equal(1, sync.SyncCount);
            Assert.False(scope.Field<bool>("_pendingRemoteSyncAfterReader"));
            Assert.Equal(pendingRemoteChange, scope.Field<bool>("_pendingRemoteSyncAfterCurrentSync"));
        }
        finally
        {
            sync.PendingSync = null;
            firstPass.SetResult(new S3SyncResult(1, 0, 0, 0, 0, false));
        }
        Assert.True(await running);
        if (!pendingRemoteChange)
        {
            var timer = scope.Field<DispatcherTimer>("_s3LocalChangeSyncTimer");
            Assert.True(timer.IsEnabled);
            Assert.True(timer.Interval <= TimeSpan.FromSeconds(1));
            await scope.Call<Task>("RunPendingS3LocalChangeSyncAsync");
        }
        await Until(() => !changes.HasPendingChanges && !scope.Field<bool>("_s3SyncBusy"));
        Assert.Equal(2, sync.SyncCount);
        Assert.False(scope.Field<DispatcherTimer>("_s3LocalChangeSyncTimer").IsEnabled);
    });

    [Fact]
    public Task RemotePushSyncBypassesRoutineCooldown_RunsWhileReading_AndCoalescesWhileBusy() => Run(async () =>
    {
        var sync = new PortableSyncService();
        await using var scope = await TestWindow.Create(syncService: sync);
        var profile = new S3SyncSettings
        {
            Provider = SyncProvider.WebDav,
            ProviderChosenByUser = true,
            WebDavEndpoint = "https://fixture.invalid",
            EncryptionKey = Guid.NewGuid().ToString("N"),
            Enabled = true,
            AutomaticSyncEnabled = true
        };
        sync.StoredSettings = new("test-device", profile);
        scope.Set("_s3SyncStoredSettings", sync.StoredSettings);
        scope.Get<Avalonia.Controls.ToggleSwitch>("NetworkEnabledCheck").IsChecked = true;
        Assert.True(await scope.Call<Task<bool>>("FlushAppSettingsAsync"));

        // First silent sync establishes the 2-minute routine automatic cooldown.
        Assert.True(await scope.Call<Task<bool>>("RunS3SyncAsync", true, CancellationToken.None));
        Assert.Equal(1, sync.SyncCount);
        Assert.True(scope.Field<LocalSyncChanges>("_localSyncChanges").Delay(DateTimeOffset.UtcNow) > TimeSpan.FromMinutes(1));

        // Server SSE remote push must bypass the 2-minute cooldown AND run even while a book is open.
        scope.Set("_readerIsPdf", true);
        await scope.Call<Task>("RunRemotePushS3SyncAsync", CancellationToken.None);
        Assert.Equal(2, sync.SyncCount);

        // While reading, page-turn progress defers until reader exit, while annotations schedule immediate sync.
        scope.Call("HandleLocalDataChanged", LocalDataChangeKind.ReadingProgress);
        Dispatcher.UIThread.RunJobs();
        Assert.True(scope.Field<LocalSyncChanges>("_localSyncChanges").HasPendingChanges);
        Assert.False(scope.Field<LocalSyncChanges>("_localSyncChanges").HasImmediateDataChanges);
        Assert.False(scope.Field<DispatcherTimer>("_s3LocalChangeSyncTimer").IsEnabled);

        scope.Call("HandleLocalDataChanged", LocalDataChangeKind.Annotation);
        Dispatcher.UIThread.RunJobs();
        Assert.True(scope.Field<LocalSyncChanges>("_localSyncChanges").HasImmediateDataChanges);
        Assert.True(scope.Field<DispatcherTimer>("_s3LocalChangeSyncTimer").IsEnabled);
        scope.Field<DispatcherTimer>("_s3LocalChangeSyncTimer").Stop();

        // An SSE signal arriving while a sync is already in flight must be coalesced, not dropped.
        scope.Set("_s3SyncBusy", true);
        scope.Call("OnOfficialCloudRemoteChange", new Libzora.Infrastructure.OfficialCloudChangeSignal(2, 1, "ios-device", "publish"));
        Dispatcher.UIThread.RunJobs();
        Assert.True(scope.Field<bool>("_pendingRemoteSyncAfterCurrentSync"));
        scope.Set("_s3SyncBusy", false);
        scope.Set("_readerIsPdf", false);
    });
}
