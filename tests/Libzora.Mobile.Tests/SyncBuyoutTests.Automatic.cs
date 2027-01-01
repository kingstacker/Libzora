using System.Reflection;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class SyncBuyoutTests
{
    [Fact]
    public Task ImportedBookUploadsAutomaticallyEvenImmediatelyAfterARecentSync() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            var stored = await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();
            await modules.Library.Books.InitializeAsync();
            await shell.EnsureReaderDataAsync();
            await shell.Sync.RunAsync(stored, null, (_, _) => Task.FromResult(false), default);
            Assert.Equal(1, _store.Opens);
            var uploads = _store.Uploads;

            var path = Path.Combine(_root.Root, "recent-import.txt");
            await File.WriteAllTextAsync(path, "A recently imported book with durable content.");
            await modules.Library.Books.ImportAsync([path]);
            await DrainAutomaticAsync();

            Assert.Equal(2, _store.Opens);
            Assert.True(_store.Uploads > uploads);
            Assert.Single(await modules.Library.Books.SearchAsync());
            return true;
        }, default);

    [Fact]
    public Task ImportAndMaterialChangesDuringAnAutomaticPassAreFlushedByAFollowUp() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            await SaveAutomaticConnectionAsync(modules);
            _store.HoldUpload = new(TaskCreationOptions.RunContinuationsAsynchronously);
            shell.RequestAutoSync(TimeSpan.Zero);
            await _store.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var path = Path.Combine(_root.Root, "during-sync.txt");
            await File.WriteAllTextAsync(path, "Imported while the existing cloud transfer is running.");
            await modules.Library.Books.ImportAsync([path]);
            await modules.Reader.Data.ResetReadingDataAsync();
            _store.HoldUpload.TrySetResult();
            await DrainAutomaticAsync();

            Assert.Equal(2, _store.Opens);
            Assert.Single(await modules.Library.Books.SearchAsync());
            // A later lifecycle request cannot duplicate the final coalesced pass.
            shell.OnAppResumed();
            await DrainAutomaticAsync();
            Assert.Equal(2, _store.Opens);
            return true;
        }, default);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DisabledSyncOrAutomaticSwitchLeavesImportedBooksLocal(bool disableProvider) =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            _ = new MobileShell(modules, services, preferences);
            var stored = await SaveAutomaticConnectionAsync(modules);
            await modules.Sync.Service.SaveSettingsAsync(stored.DeviceId, stored.Settings with
            {
                Enabled = !disableProvider, AutomaticSyncEnabled = disableProvider
            });
            _store.Finish.TrySetResult();
            var path = Path.Combine(_root.Root, "local-import.txt");
            await File.WriteAllTextAsync(path, "This import must remain local while automatic sync is disabled.");
            await modules.Library.Books.ImportAsync([path]);
            await DrainAutomaticAsync();
            Assert.Equal(0, _store.Opens);
            Assert.Single(await modules.Library.Books.SearchAsync());
            return true;
        }, default);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DisablingSyncDuringTheImportDebouncePreventsQueuedTransfers(bool disableProvider) =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            _ = new MobileShell(modules, services, preferences);
            var stored = await SaveAutomaticConnectionAsync(modules);
            var path = Path.Combine(_root.Root, "disable-queued.txt");
            await File.WriteAllTextAsync(path, "Disable the saved connection after this import schedules a pass.");
            await modules.Library.Books.ImportAsync([path]);
            await modules.Sync.Service.SaveSettingsAsync(stored.DeviceId, stored.Settings with
            {
                Enabled = !disableProvider, AutomaticSyncEnabled = disableProvider
            });
            await DrainAutomaticAsync();
            Assert.Equal(0, _store.Opens);
            Assert.Single(await modules.Library.Books.SearchAsync());
            return true;
        }, default);

    [Fact]
    public Task DisablingTheNetworkCancelsTheDebouncedImportBeforeTransfer() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            _ = new MobileShell(modules, services, preferences);
            await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();
            var path = Path.Combine(_root.Root, "cancel-import.txt");
            await File.WriteAllTextAsync(path, "A canceled request must not adopt a newer permit.");
            await modules.Library.Books.ImportAsync([path]);
            services.NetworkAccess!.SetAllowed(false);
            services.NetworkAccess.SetAllowed(true);
            await DrainAutomaticAsync();
            Assert.Equal(0, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task AccountSwitchDropsDebouncedLocalChangeNotifications() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();
            var before = await modules.Accounts.Service.GetStatusAsync(validateSession: false);
            var path = Path.Combine(_root.Root, "account-import.txt");
            await File.WriteAllTextAsync(path, "The queued import belongs to the previous account scope.");
            await modules.Library.Books.ImportAsync([path]);
            // Exercise the actual status event handler without any account network
            // calls. A login change cancels the queue even on a free test host.
            typeof(MobileShell).GetMethod("OnAutomaticSyncAccountChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell, [null, before with { SessionGeneration = before.SessionGeneration + 1 }]);
            await DrainAutomaticAsync();
            Assert.Equal(0, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task BackgroundPendingSyncFlushesDirtyWritesAndSkipsWhenClean() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();

            // Clean state must stay quiet on backgrounding.
            shell.RequestBackgroundPendingSync();
            await DrainAutomaticAsync();
            Assert.Equal(0, _store.Opens);

            // Pending local writes flush immediately on backgrounding.
            typeof(MobileSync).GetMethod("MarkReaderChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell.Sync, null);
            shell.RequestBackgroundPendingSync();
            await DrainAutomaticAsync();
            Assert.Equal(1, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task ReadingProgressDefersUntilExitWhileAnnotationsSyncImmediately() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();

            var handler = typeof(MobileShell).GetMethod("OnLocalSyncDataChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
            handler.Invoke(shell, [null, new LocalDataChangedEventArgs(LocalDataChangeKind.ReadingProgress)]);
            handler.Invoke(shell, [null, new LocalDataChangedEventArgs(LocalDataChangeKind.ReadingStats)]);
            await DrainAutomaticAsync();
            var hasPending = (bool)typeof(MobileSync).GetProperty("HasPendingChanges", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(shell.Sync)!;
            Assert.True(hasPending);
            Assert.Equal(0, _store.Opens);

            // Reader exit flushes the deferred progress immediately.
            shell.RequestReaderExitSync();
            await DrainAutomaticAsync();
            Assert.Equal(1, _store.Opens);

            // Annotations still trigger immediate automatic sync.
            handler.Invoke(shell, [null, new LocalDataChangedEventArgs(LocalDataChangeKind.Annotation)]);
            await DrainAutomaticAsync();
            Assert.Equal(2, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task SuccessfulSyncWhileReadingDoesNotSuppressImmediateExitFlush() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            var stored = await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();
            var active = Guid.NewGuid();
            shell.Sync.ActiveReadingBookFileIdProvider = () => active;
            typeof(MobileShell).GetMethod("OnLocalSyncDataChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell, [null, new LocalDataChangedEventArgs(LocalDataChangeKind.ReadingProgress)]);
            await shell.Sync.RunAsync(stored, null, (_, _) => Task.FromResult(false), default);
            Assert.Equal(1, _store.Opens);
            shell.Sync.ActiveReadingBookFileIdProvider = () => null;
            shell.RequestReaderExitSync();
            await DrainAutomaticAsync();
            Assert.Equal(2, _store.Opens);
            shell.RequestReaderExitSync();
            await DrainAutomaticAsync();
            Assert.Equal(2, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task QueuedRoutineWakeCoalescesAfterSuccessButRemoteAndNewWritesStillRun() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            var stored = await SaveAutomaticConnectionAsync(modules);
            _store.Finish.TrySetResult();
            var queuedRound = (long)typeof(MobileSync).GetProperty("CompletedRounds", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(shell.Sync)!;
            await shell.Sync.RunAsync(stored, null, (_, _) => Task.FromResult(false), default);
            // Remove the old two-second retry throttle from this assertion: the
            // notification-time round, not a timing accident, must coalesce it.
            typeof(MobileSync).GetField("_lastAttemptAt", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell.Sync, DateTimeOffset.UtcNow.AddMinutes(-1));
            using var operation = MobileDataCoordinator.TryBeginOperation()!;
            var ordinary = (MobileSync.AutomaticRequest)typeof(MobileSync)
                .GetMethod("CaptureRequest", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell.Sync, [TimeSpan.Zero, false, false, queuedRound])!;
            Assert.False((await shell.Sync.RunAutomaticAsync(stored, ordinary, default, operation)).Started);
            Assert.True((await shell.Sync.RunAutomaticAsync(stored, ordinary with { RemotePush = true }, default, operation)).Started);
            typeof(MobileSync).GetMethod("MarkReaderChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell.Sync, null);
            Assert.True((await shell.Sync.RunAutomaticAsync(stored, ordinary, default, operation)).Started);
            Assert.Equal(3, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task ReconnectAndLocalWriteDuringTransferKeepUrgentFollowUpDeadline() =>
        _session.Session.Dispatch(async () =>
        {
            var (services, preferences) = AutomaticHost();
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, preferences);
            await SaveAutomaticConnectionAsync(modules);
            _store.HoldUpload = new(TaskCreationOptions.RunContinuationsAsynchronously);
            shell.RequestAutoSync(TimeSpan.Zero);
            await _store.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            typeof(MobileShell).GetMethod("OnOfficialCloudRemoteChange", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell, [new OfficialCloudChangeSignal(0, 0, null, "reconnect")]);
            var dueField = typeof(MobileShell).GetField("_automaticDueAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var remoteDue = (DateTimeOffset)dueField.GetValue(shell)!;
            typeof(MobileShell).GetMethod("OnLocalSyncDataChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell, [null, new LocalDataChangedEventArgs(LocalDataChangeKind.Annotation)]);
            Assert.True((DateTimeOffset)dueField.GetValue(shell)! <= remoteDue);
            _store.HoldUpload.TrySetResult(); await DrainAutomaticAsync();
            Assert.Equal(2, _store.Opens);
            return true;
        }, default);

    private (MobileServices Services, MobilePreferencesStore Preferences) AutomaticHost()
    {
        var services = _host with { UsesNativeRoot = true, NetworkAccess = new MobileNetworkAccess(true) };
        var preferences = new MobilePreferencesStore(_root);
        preferences.Load();
        preferences.UpdateAndSave(value => value with { OnboardingAccepted = true });
        return (services, preferences);
    }

    private async Task<S3SyncStoredSettings> SaveAutomaticConnectionAsync(Libzora.ApplicationServices.ApplicationModules modules)
    {
        await modules.Library.Books.InitializeAsync();
        await modules.Reader.Data.InitializeAsync();
        var stored = await modules.Sync.Service.LoadSettingsAsync();
        await modules.Sync.Service.SaveSettingsAsync(stored.DeviceId, _settings);
        return await modules.Sync.Service.LoadSettingsAsync();
    }

    private static async Task DrainAutomaticAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var lease = await MobileDataCoordinator.BeginRestoreAsync(timeout.Token);
        Assert.NotNull(lease);
    }
}
