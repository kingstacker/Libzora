using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.iOSHead;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Libzora.Mobile.Localization;
using Libzora.Mobile.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed partial class SyncBuyoutTests : IDisposable
{
    private const AccountRegion Region = AccountRegion.International;
    private readonly AppPaths _root = new(Directory.CreateTempSubdirectory().FullName);
    private readonly MembershipHttpHandler _server = new();
    private readonly TrialClock _clock;
    private readonly HttpClient _http;
    private readonly AccountService _accounts;
    private readonly DeviceMembershipService _access;
    private readonly Probe _store = new();
    private readonly S3SyncService _sync;
    private readonly MobileServices _host;
    private readonly S3SyncSettings _settings = new()
    {
        Provider = SyncProvider.ICloud, AccountRegion = Region, ProviderChosenByUser = true,
        Prefix = "fixture", EncryptionKey = Guid.NewGuid().ToString("N"), Enabled = true
    };

    private readonly MobileUiSession _session;

    public SyncBuyoutTests(MobileUiSession session)
    {
        _session = session;
        _root.EnsureDirectories();
        var protector = new Protector();
        _http = new HttpClient(_server);
        _clock = new TrialClock(_server);
        _accounts = new AccountService(_root, protector, _http, _clock, dataRegion: Region);
        _access = new DeviceMembershipService(_accounts) { RequireSyncBuyout = true };
        var registry = SyncProviderRegistry.CreateDefault().Register(_store);
        _sync = new S3SyncService(AccountRegionPaths.ForRegion(_root, Region), protector, _accounts, Region, _access, registry);
        _host = new MobileServices(_root, protector, new BookMetadataService(),
            new UnavailableBookFormatConverter(), new NoFileImportSource(), SyncProviders: registry);
    }

    private async Task Login()
    {
        await _accounts.SelectRegionAsync(Region);
        await _accounts.SignInAsync(AccountRegions.DefaultServerUrl(Region), _server.User.Username, MembershipHttpHandler.Password);
    }

    [Theory]
    [InlineData(AccountRegion.China, true, false, false)]
    [InlineData(AccountRegion.International, false, false, false)]
    [InlineData(AccountRegion.International, true, false, true)]
    [InlineData(AccountRegion.International, true, true, true)]
    public async Task NativeOfficialCloudIsExplicitAndRegionScoped(AccountRegion region, bool configured,
        bool sandbox, bool registered)
    {
        await _accounts.SelectRegionAsync(region);
        var host = _host with
        {
            UsesNativeRoot = true, RequireSyncBuyout = true,
            OfficialCloudCacheRoot = configured ? Path.Combine(_root.Root, "cache") : null,
            UseOfficialCloudSandbox = sandbox
        };
        using var modules = MobileComposition.Create(host);
        var entries = modules.Sync.Service.AvailableProviders;
        Assert.Equal(registered, entries.Any(p => p.Provider == SyncProvider.OfficialCloud && p.Id == "official-cloud"));
        Assert.DoesNotContain(entries, p => p.Provider == SyncProvider.AccountServer || p.Id == "official-cloud-qa");
        Assert.Contains(entries, p => p.Provider == SyncProvider.ICloud);
        Assert.Contains(entries, p => p.Provider == SyncProvider.S3);
        Assert.Contains(entries, p => p.Provider == SyncProvider.WebDav);
        if (registered)
        {
            var account = await modules.Accounts.Service.GetStatusAsync();
            Assert.Equal(sandbox ? OfficialCloudQaProviderFactory.SandboxEndpoint
                : AccountServerEndpoints.InternationalDefaultServerUrl, account.ServerUrl);
            Assert.False(account.IsLoggedIn);
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
                modules.Accounts.Membership.TrackSyncAsync(SyncProvider.OfficialCloud, default));
        }
        Assert.Empty(_server.RequestedActions);
    }

    [Fact]
    public async Task PermanentRightsUnlockAllThreeProvidersButLegacyTimedPlansDoNot()
    {
        await Login();
        await _access.EnsureFeatureAsync(DeviceFeature.ICloud);
        await _access.EnsureFeatureAsync(DeviceFeature.CustomS3);
        await _access.EnsureFeatureAsync(DeviceFeature.CustomWebDav);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.CustomProvider));
        _server.LifetimeFeatures = false;
        _server.ProExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
        foreach (var tier in new[] { "trial", "pro" })
        {
            _server.TransformStatus = s => s with { Membership = s.Membership with { Tier = tier } };
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.CustomS3));
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.CustomWebDav));
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.ICloud));
        }
        _server.ProExpiresAt = DateTimeOffset.UtcNow.AddDays(-1);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.CustomS3));
        Assert.DoesNotContain("trial", _server.RequestedActions);
    }

    [Fact]
    public async Task DowngradeToLegacyLimitedPlanImmediatelyCancelsAQueuedRun()
    {
        await Login();
        using var queued = await _access.TrackSyncAsync(SyncProvider.WebDav, default);
        _server.LifetimeFeatures = false;
        _server.ProExpiresAt = DateTimeOffset.UtcNow.AddHours(2);
        var status = await _access.RefreshAsync();
        Assert.True(status.CanUseFeatures);
        Assert.True(queued.Token.IsCancellationRequested);
    }

    private async Task<AccountMembership> ClaimTrial()
    {
        _server.LifetimeFeatures = false;
        _server.TrialAvailable = true;
        await Login();
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.ICloud));
        Assert.DoesNotContain("trial", _server.RequestedActions);
        return await _access.ClaimTrialAsync(); // explicit fixture action, never initiated by sync
    }

    [Fact]
    public async Task SevenDayTrialHasAllSyncFeaturesAndExpiresWithoutLosingTheProfile()
    {
        var trial = await ClaimTrial();
        Assert.Equal(_server.Now.AddDays(7), trial.EntitlementExpiresAt);
        foreach (var feature in new[] { DeviceFeature.ICloud, DeviceFeature.CustomS3, DeviceFeature.CustomWebDav })
            await _access.EnsureFeatureAsync(feature);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.CustomProvider));
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();
        var device = (await _sync.LoadSettingsAsync()).DeviceId;
        await _sync.SaveSettingsAsync(device, _settings);
        var saved = (await _sync.LoadSettingsAsync()).Settings;
        await _sync.CheckProviderReadinessAsync(saved);
        await _sync.SyncAsync(device, saved);
        Assert.Equal(1, _store.Probes);
        Assert.True(_store.Uploads > 0);
        var opened = _store.Opens;
        _clock.Advance(TimeSpan.FromDays(7));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(device, saved));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.CheckProviderReadinessAsync(saved));
        Assert.Equal(opened, _store.Opens);
        Assert.Equal(1, _store.Probes);
        Assert.Equal(saved, (await _sync.LoadSettingsAsync()).Settings);
        await _sync.SaveLocalBackupAsync((await _sync.LocalBackupStateAsync(default)).Generation, null, default);
        Assert.Equal(saved.EncryptionKey, (await _sync.LoadSettingsAsync()).Settings.EncryptionKey);
        Assert.Single(_server.RequestedActions, action => action == "trial");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierOfFeatureAndClaimDeadlineStopsRunningAndQueuedWork(bool shortened)
    {
        var trial = await ClaimTrial();
        var deadline = shortened ? _server.Now.AddHours(1) : trial.EntitlementExpiresAt!.Value;
        // Keep the server reply unchanged even at expiry; the local guard must enforce it.
        _server.TransformStatus = status => status with { Membership = trial with { EntitlementExpiresAt = deadline } };
        var running = _sync.TestConnectionAsync(_settings);
        await _store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = _sync.TestConnectionAsync(_settings);
        await _access.RefreshAsync(); // a fresh decision also binds a waiting session
        _clock.Advance(deadline - _server.Now - TimeSpan.FromTicks(1));
        Assert.False(running.IsCompleted);
        Assert.False(queued.IsCompleted);
        _clock.Advance(TimeSpan.FromTicks(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _store.Opens);
        Assert.False(SyncBuyoutSession.IncludesSync(trial with { EntitlementExpiresAt = deadline }, deadline));
    }

    [Fact]
    public async Task UnverifiedClaimsAndOtherIdentitiesNeverUnlockSync()
    {
        var trial = await ClaimTrial();
        foreach (var rejected in new[]
        {
            trial with { Tier = "pro" }, trial with { TrialClaimed = false }, trial with { TrialAvailable = true },
            trial with { TrialClaimedAt = null }, trial with { TrialExpiresAt = null }, trial with { EntitlementExpiresAt = null },
            trial with { TrialExpiresAt = _server.Now.AddDays(8) }, trial with { EntitlementExpiresAt = _server.Now.AddDays(8) },
            trial with { TrialClaimedAt = _server.Now.AddDays(1), TrialExpiresAt = _server.Now.AddDays(8) },
            trial with { ProExpiresAt = _server.Now.AddDays(1) }, trial with { AppleStoreKitLifetime = true },
            trial with { ManualLifetime = true }, trial with { HasLifetimeFeatures = false }
        }) Assert.False(SyncBuyoutSession.IncludesSync(rejected, _server.Now));
        foreach (var wrong in new[] { trial with { AccountId = Guid.NewGuid() }, trial with { Region = AccountRegion.China } })
        {
            _server.TransformStatus = status => status with { Membership = wrong };
            await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.TestConnectionAsync(_settings));
        }
        _server.TransformStatus = null;
        _server.Devices[0] = _server.Devices[0] with { State = "blocked" };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(_settings));
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public async Task VerifiedPurchaseBeforeExpiryRetainsAccessPastOldDeadline()
    {
        await ClaimTrial();
        using var scope = await _access.TrackSyncAsync(SyncProvider.ICloud, default);
        Assert.Equal(_server.TrialExpiresAt, await scope.AuthorizeAsync());
        _server.LifetimeFeatures = true;
        await _access.RefreshAsync();
        _clock.Advance(TimeSpan.FromDays(7));
        Assert.False(scope.Token.IsCancellationRequested);
        Assert.Null(await scope.AuthorizeAsync());
    }

    [Fact]
    public async Task RefundPausesAllOperationsWithoutClearingSettingsOrLocalFiles()
    {
        await Login();
        var device = (await _sync.LoadSettingsAsync()).DeviceId;
        await _sync.SaveSettingsAsync(device, _settings);
        var before = (await _sync.LoadSettingsAsync()).Settings;
        var cache = Path.Combine(AccountRegionPaths.ForRegion(_root, Region).Data, "local.txt");
        await File.WriteAllTextAsync(cache, "local");
        _server.LifetimeFeatures = false;
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(_settings));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(device, before));
        var file = new BookFile { RelativePath = "library/fictional.epub", Sha256 = new string('a', 64) };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.EnsureBookFileDownloadedAsync(device, before, file));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(device, _settings with { Prefix = "changed" }));
        Assert.Equal(0, _store.Opens);
        Assert.Equal(before, (await _sync.LoadSettingsAsync()).Settings);
        Assert.Equal("local", await File.ReadAllTextAsync(cache));
        await _sync.SaveSettingsAsync(device, before with { Enabled = false });
        Assert.False((await _sync.LoadSettingsAsync()).Settings.Enabled);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("refund")]
    [InlineData("region")]
    public async Task AuthorityLossCancelsRunningAndQueuedWork(string change)
    {
        await Login();
        var running = _sync.TestConnectionAsync(_settings);
        await _store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = _sync.TestConnectionAsync(_settings);
        Assert.Equal(1, _server.DeviceStatusChecks);
        if (change == "refund")
        {
            _server.LifetimeFeatures = false;
            await new DeviceMembershipService(_accounts).RefreshAsync();
        }
        else if (change == "logout") await _accounts.SignOutAsync();
        else await _accounts.SelectRegionAsync(AccountRegion.China);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _store.Opens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedRefundAppliesBeforeNextDeviceRefreshEvenOffline(bool manualLifetime)
    {
        await Login();
        var account = await _accounts.GetStatusAsync();
        var scope = new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, account.SessionGeneration);
        _server.StoreKitReply = (request, member) =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new StoreKitConfiguration(true, "test.sync", scope.AccountId)) };
            var remaining = member with
            {
                Tier = manualLifetime ? "lifetime" : "free", HasLifetimeFeatures = manualLifetime,
                AppleStoreKitLifetime = false, ManualLifetime = manualLifetime
            };
            _server.Offline = true;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(remaining) };
        };
        var running = _sync.TestConnectionAsync(_settings);
        await _store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = _sync.TestConnectionAsync(_settings);
        await _accounts.VerifyStoreKitTransactionAsync(scope, "test.sync", "123");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _access.RefreshAsync());
        if (manualLifetime)
        {
            _store.Finish.SetResult();
            await running; // explicit lifetime is still valid; queued work must recheck
            await Assert.ThrowsAsync<InvalidOperationException>(() => queued);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(1, _store.Opens);
    }

    [Fact]
    public async Task QueuedTransferGetsFreshServerDecisionBeforeTouchingProvider()
    {
        await Login();
        var first = _sync.TestConnectionAsync(_settings);
        await _store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = _sync.TestConnectionAsync(_settings);
        _server.LifetimeFeatures = false;
        _store.Finish.SetResult();
        await first;
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => second);
        Assert.Equal(2, _server.DeviceStatusChecks);
        Assert.Equal(1, _store.Opens);
    }

    [Fact]
    public async Task ExistingGrantCannotSurviveDeviceCheckOutageOrAnotherEndpoint()
    {
        await Login();
        await _access.EnsureFeatureAsync(DeviceFeature.ICloud);
        _server.Offline = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.TestConnectionAsync(_settings));
        _server.Offline = false;
        await _accounts.SignOutAsync();
        await _accounts.SignInAsync("https://other.example.invalid", _server.User.Username, MembershipHttpHandler.Password);
        var before = _server.DeviceStatusChecks;
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(_settings));
        Assert.Equal(before, _server.DeviceStatusChecks);
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public void BuyoutMessagesUseTheMobileCatalog()
    {
        foreach (var source in new[] { SyncBuyoutSession.Requirement, SyncBuyoutSession.Unavailable, SyncBuyoutSession.SignIn, SyncBuyoutSession.WrongAccount, SyncBuyoutSession.Unbound })
        {
            var english = MobileUiTextCatalog.Translate(source, "en-US");
            Assert.False(string.IsNullOrEmpty(english));
            Assert.NotEqual(english, MobileUiTextCatalog.Translate(source, "zh-Hant"));
        }
    }

    [Fact]
    public async Task InvalidDeviceOrWrongAccountCannotUseLifetime()
    {
        await Login();
        _server.TransformStatus = s => s with { Membership = s.Membership with { AccountId = Guid.NewGuid() } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.TestConnectionAsync(_settings));
        _server.TransformStatus = null;
        _server.Devices[0] = _server.Devices[0] with { State = "blocked" };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(_settings));
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public Task LegacyPauseOnlyStopsUnattendedReaderDownloads() =>
        _session.Session.Dispatch(async () =>
        {
            var services = _host with { UsesNativeRoot = true, NetworkAccess = new MobileNetworkAccess(false) };
            using var modules = MobileComposition.Create(services);
            var preferences = new MobilePreferencesStore(modules.Paths);
            preferences.Load();
            preferences.UpdateAndSave(value => value with { OnboardingAccepted = true });
            var shell = new MobileShell(modules, services, preferences);
            var device = (await modules.Sync.Service.LoadSettingsAsync()).DeviceId;
            await modules.Sync.Service.SaveSettingsAsync(device, _settings with { AutomaticSyncEnabled = false });
            var book = new Book { Id = Guid.NewGuid(), Title = "fixture" };
            var file = new BookFile { RelativePath = "library/fixture.epub", Sha256 = new string('a', 64) };
            var download = typeof(ReaderPage).GetMethod("TryDownloadAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Task<string?> Open(bool requested) => (Task<string?>)download.Invoke(
                new ReaderPage(book, modules, shell) { UserRequestedDownload = requested }, [file])!;

            var before = _store.Opens;
            Assert.Null(await Open(false));
            Assert.Equal(before, _store.Opens);
            // The fake store has no object body: a manual attempt must reach it
            // without granting permission to any subsequent automatic restore.
            await Assert.ThrowsAsync<SyncObjectNotFoundException>(() => Open(true));
            Assert.Equal(before + 1, _store.Opens);
            Assert.True(services.NetworkPermit.IsCancellationRequested);
            Assert.Null(await Open(false));
            Assert.Equal(before + 1, _store.Opens);
            return true;
        }, default);

    [Fact]
    public Task NativeDuplicateRequestsCollapseAndReaderExitRequiresNewData() =>
        _session.Session.Dispatch(async () =>
        {
            var services = _host with { UsesNativeRoot = true, NetworkAccess = new MobileNetworkAccess(true) };
            using var modules = MobileComposition.Create(services);
            var preferences = new MobilePreferencesStore(modules.Paths);
            preferences.Load();
            preferences.UpdateAndSave(value => value with { OnboardingAccepted = true });
            var shell = new MobileShell(modules, services, preferences);
            var sync = modules.Sync.Service;
            var device = (await sync.LoadSettingsAsync()).DeviceId;
            await sync.SaveSettingsAsync(device, _settings);
            _store.Finish.TrySetResult();
            shell.RequestReaderExitSync();
            await DrainAsync();
            Assert.Equal(0, _store.Opens);

            shell.RequestAutoSync(TimeSpan.Zero);
            shell.RequestAutoSync(TimeSpan.Zero);
            shell.OnAppResumed();
            await DrainAsync();
            Assert.Equal(1, _store.Opens);
            Assert.NotEqual(DateTimeOffset.MinValue, shell.Sync.LastRunAt);
            shell.RequestReaderExitSync();
            await DrainAsync();
            Assert.Equal(1, _store.Opens);

            await modules.Reader.Data.ResetReadingDataAsync();
            shell.RequestReaderExitSync();
            shell.RequestReaderExitSync();
            await DrainAsync();
            Assert.Equal(2, _store.Opens);
            shell.RequestReaderExitSync();
            await DrainAsync();
            Assert.Equal(2, _store.Opens);

            await shell.Sync.RunAsync(await sync.LoadSettingsAsync(), null, (_, _) => Task.FromResult(false), default);
            Assert.Equal(3, _store.Opens);
            return true;

            static async Task DrainAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var lease = await MobileDataCoordinator.BeginRestoreAsync(timeout.Token);
                Assert.NotNull(lease);
            }
        }, default);

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, true, "allowed")]
    [InlineData(true, true, "offline")]
    public Task NativeLifecycleStaysLocalUntilConsentAndExplicitAutoSync(bool configured, bool automatic, string? legacy) =>
        _session.Session.Dispatch(async () =>
        {
            var access = new MobileNetworkAccess(IOSNativeRequestPolicy.AllowAutomaticServices(legacy));
            var services = _host with { UsesNativeRoot = true, NetworkAccess = access };
            using var modules = MobileComposition.Create(services);
            var preferences = new MobilePreferencesStore(modules.Paths);
            preferences.Load();
            var shell = new MobileShell(modules, services, preferences);
            var sync = modules.Sync.Service;
            if (configured)
            {
                var device = (await sync.LoadSettingsAsync()).DeviceId;
                await sync.SaveSettingsAsync(device, _settings with { AutomaticSyncEnabled = automatic });
            }
            // An interrupted setup may already have configured a provider, but
            // neither activation nor a reader pause should contact it yet.
            _store.Finish.TrySetResult();
            var before = _store.Opens;
            shell.StartNativeServices();
            shell.OnAppPaused();
            shell.OnAppResumed();
            await shell.CheckDevicesIfDueAsync();
            shell.RequestAutoSync(MobileShell.AutoSyncGap.AfterReading);
            await DrainAsync();
            Assert.Equal(before, _store.Opens);

            await MobileSync.RunInBackgroundAsync(services, default);
            Assert.Equal(before, _store.Opens);
            preferences.UpdateAndSave(value => value with { OnboardingAccepted = true });
            shell.StartNativeServices();
            await DrainAsync();
            if (legacy == "offline")
            {
                shell.OnAppResumed();
                await shell.CheckDevicesIfDueAsync();
                await MobileSync.RunInBackgroundAsync(services, default);
                await DrainAsync();
                Assert.Equal(before, _store.Opens);
                access.SetAllowed(true);
                shell.StartNativeServices();
                await DrainAsync();
            }
            // The native shelf initializes local storage independently of sync.
            await modules.Library.Books.InitializeAsync();
            Assert.Empty(await modules.Library.Books.SearchAsync());

            Assert.Equal(configured && automatic, _store.Opens > before);
            var afterStart = _store.Opens;
            shell.OnAppPaused();
            shell.OnAppResumed();
            await DrainAsync();
            if (!automatic) Assert.Equal(afterStart, _store.Opens);
            var oldGeneration = services.NetworkPermit;
            Assert.False(oldGeneration.IsCancellationRequested);
            var opens = _store.Opens;
            access.SetAllowed(false);
            Assert.True(oldGeneration.IsCancellationRequested);
            shell.OnAppResumed();
            shell.RequestAutoSync(TimeSpan.Zero);
            await MobileSync.RunInBackgroundAsync(services, default);
            await DrainAsync();
            Assert.Equal(opens, _store.Opens);
            access.SetAllowed(true);
            Assert.True(oldGeneration.IsCancellationRequested);
            Assert.False(services.NetworkPermit.IsCancellationRequested);
            // Even an unavailable provider cannot block the local library.
            Assert.Empty(await modules.Library.Books.SearchAsync());
            return true;

            static async Task DrainAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var lease = await MobileDataCoordinator.BeginRestoreAsync(timeout.Token);
                Assert.NotNull(lease);
            }
        }, default);

    [Fact]
    public async Task NonIosHostStaysFreeAndIosSuspendsUnboundAutomaticAndManualRuns()
    {
        await _accounts.SelectRegionAsync(Region);
        using (var free = MobileComposition.Create(_host))
        {
            Assert.False(free.Accounts.Membership.RequireSyncBuyout);
            var device = (await free.Sync.Service.LoadSettingsAsync()).DeviceId;
            await free.Sync.Service.SaveSettingsAsync(device, _settings);
        }
        var gated = _host with { RequireSyncBuyout = true };
        using var modules = MobileComposition.Create(gated);
        var saved = await modules.Sync.Service.LoadSettingsAsync();
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => new MobileSync(modules)
            .RunAsync(saved, null, (_, _) => Task.FromResult(false), default));
        await MobileSync.RunInBackgroundAsync(gated, default);
        Assert.Equal(0, _store.Opens);
        Assert.False(saved.Settings.Enabled);
        Assert.True(saved.Suspended);
        Assert.Equal(_settings.EncryptionKey, saved.Settings.EncryptionKey);
        using (var free = MobileComposition.Create(_host))
            Assert.True((await free.Sync.Service.LoadSettingsAsync()).Settings.Enabled);
        await _accounts.SelectRegionAsync(AccountRegion.China);
        var denied = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.ICloud));
        Assert.Equal(SyncBuyoutSession.Unavailable, denied.Message);
        Assert.Empty(_server.RequestedActions);
    }

    [Theory]
    [InlineData(SyncProvider.ICloud)]
    [InlineData(SyncProvider.S3)]
    [InlineData(SyncProvider.WebDav)]
    public async Task DisabledDraftIsNotAProviderSetupBypass(SyncProvider provider)
    {
        var saved = await _sync.LoadSettingsAsync();
        var draft = _settings with { Provider = provider, Enabled = false };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(saved.DeviceId, draft));
        await Login();
        _server.LifetimeFeatures = false;
        foreach (var expiry in new DateTimeOffset?[] { null, DateTimeOffset.UtcNow.AddDays(2) })
        {
            _server.ProExpiresAt = expiry;
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(saved.DeviceId, draft));
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(saved.DeviceId, draft with { Enabled = true }));
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.CheckProviderReadinessAsync(draft));
            Assert.Equal(saved, await _sync.LoadSettingsAsync());
        }
        Assert.Equal(0, _store.Opens);
        Assert.Equal(0, _store.Probes);
        _server.ProExpiresAt = null;
        _server.LifetimeFeatures = true;
        await _sync.SaveSettingsAsync(saved.DeviceId, draft);
        var configured = (await _sync.LoadSettingsAsync()).Settings;
        Assert.False(configured.Enabled);
        Assert.Equal(_server.User.Id, configured.AccountUserId);
        Assert.Equal(draft.Provider, configured.Provider);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("apple")]
    [InlineData("legacy")]
    public async Task VerifiedPermanentGrantReachesRealRunAndLocalPauseRemainsAvailable(string source)
    {
        await Login();
        _server.UseMinimalMembershipContract = source == "legacy";
        _server.TransformStatus = s => s with { Membership = s.Membership with
            { ManualLifetime = source == "manual", AppleStoreKitLifetime = source == "apple" } };
        var saved = await _sync.LoadSettingsAsync();
        await _sync.SaveSettingsAsync(saved.DeviceId, _settings);
        var bound = (await _sync.LoadSettingsAsync()).Settings;
        Assert.Equal(_server.User.Id, bound.AccountUserId);
        await _sync.CheckProviderReadinessAsync(bound);
        Assert.Equal(1, _store.Probes);
        _store.Finish.TrySetResult();
        await _sync.TestConnectionAsync(bound);
        Assert.Equal(1, _store.Opens);
        await _accounts.SignOutAsync();
        var paused = await _sync.LoadSettingsAsync();
        Assert.False(paused.Settings.Enabled);
        Assert.Equal(Guid.Empty, paused.Settings.AccountUserId);
        Assert.Empty(paused.Settings.AccountServerUrl);
        Assert.Equal(bound.EncryptionKey, paused.Settings.EncryptionKey);
        await _sync.SaveSettingsAsync(saved.DeviceId, paused.Settings);
        Assert.Equal(paused.Settings, (await _sync.LoadSettingsAsync()).Settings);
        await Login();
        var restored = await _sync.LoadSettingsAsync();
        Assert.True(restored.Suspended);
        Assert.Equal(bound with { Enabled = false }, restored.Settings);
    }

    [Fact]
    public async Task OnlyFreshRightsMayUploadAndSignedOutAutoResumeSkipsTheStore()
    {
        await Login();
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();
        var device = (await _sync.LoadSettingsAsync()).DeviceId;
        await _sync.SaveSettingsAsync(device, _settings);
        var saved = (await _sync.LoadSettingsAsync()).Settings;
        await _sync.SyncAsync(device, saved);
        Assert.True(_store.Uploads > 0);
        var uploads = _store.Uploads;
        var opened = _store.Opens;
        _server.Offline = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.SyncAsync(device, saved));
        _server.Offline = false;
        _server.LifetimeFeatures = false;
        _server.ProExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(device, saved));
        await _accounts.SignOutAsync();
        await MobileSync.RunInBackgroundAsync(_host with { RequireSyncBuyout = true }, default);
        Assert.Equal(opened, _store.Opens);
        Assert.Equal(uploads, _store.Uploads);
        Assert.Equal(saved.EncryptionKey, (await _sync.LoadSettingsAsync()).Settings.EncryptionKey);
    }

    [Fact]
    public async Task OfflineBackupKeyOnlyIsLocalButProviderOrAutomaticChangesAreNot()
    {
        var saved = await _sync.LoadSettingsAsync();
        var local = saved.Settings with { EncryptionKey = _settings.EncryptionKey };
        await _sync.SaveSettingsAsync(saved.DeviceId, local);
        Assert.Equal(local, (await _sync.LoadSettingsAsync()).Settings);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
            _sync.SaveSettingsAsync(saved.DeviceId, local with { AutomaticSyncEnabled = !local.AutomaticSyncEnabled }));
        Assert.Empty(_server.RequestedActions);
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public async Task LocalBackupBridgeNeverUsesAnAccountOrProviderRequest()
    {
        var initial = await _sync.LocalBackupStateAsync(default);
        Assert.False(initial.HasKey || initial.Enabled);
        await _sync.SaveLocalBackupAsync(initial.Generation, _settings.EncryptionKey, default);
        Assert.True((await _sync.LocalBackupStateAsync(default)).HasKey);
        Assert.True((await _sync.LoadSettingsAsync()).Settings.EncryptionKey == _settings.EncryptionKey);
        Assert.Empty(_server.RequestedActions);
        await Login();
        var saved = await _sync.LoadSettingsAsync();
        await _sync.SaveSettingsAsync(saved.DeviceId, _settings);
        var before = (await _sync.LoadSettingsAsync()).Settings;
        var count = _server.RequestedActions.Count;
        _server.Offline = true;
        var active = await _sync.LocalBackupStateAsync(default);
        Assert.True(active.Enabled);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
            _sync.SaveLocalBackupAsync(active.Generation, string.Empty, default));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() =>
            _sync.SaveLocalBackupAsync(active.Generation + 1, null, default));
        await _sync.SaveLocalBackupAsync(active.Generation, null, default);
        Assert.True((await _sync.LoadSettingsAsync()).Settings == before with { Enabled = false });
        Assert.Equal(count, _server.RequestedActions.Count);
        Assert.Equal(0, _store.Opens);
        Assert.Equal(0, _store.Probes);
    }

    [Fact]
    public async Task IOSConnectionCannotSaveOrProbeUsingAKeyFromItsDraft()
    {
        await Login();
        var initial = await _sync.LoadLocalConnectionProfileAsync(default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sync.SaveConnectionUsingLocalKeyAsync(initial.DeviceId, _settings, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sync.TestConnectionUsingLocalKeyAsync(_settings, default));
        Assert.Equal(0, _store.Opens);
        Assert.False((await _sync.LocalBackupStateAsync(default)).HasKey);
    }

    [Fact]
    public async Task IOSConnectionSaveKeepsTheCurrentBackupKeyInsteadOfAStaleDraft()
    {
        await Login();
        var backup = await _sync.LocalBackupStateAsync(default);
        var oldKey = _settings.EncryptionKey;
        await _sync.SaveLocalBackupAsync(backup.Generation, oldKey, default);
        var initial = await _sync.LoadLocalConnectionProfileAsync(default);
        var replacement = Guid.NewGuid().ToString("N");
        await _sync.SaveLocalBackupAsync(backup.Generation, replacement, default);

        var fromCloudPage = _settings with { EncryptionKey = oldKey };
        var saved = await _sync.SaveConnectionUsingLocalKeyAsync(initial.DeviceId, fromCloudPage, default);
        Assert.True(saved.Enabled && saved.EncryptionKey == replacement);
        Assert.True((await _sync.LoadLocalConnectionProfileAsync(default)).Settings.EncryptionKey == replacement);
        await _sync.SaveLocalBackupAsync(backup.Generation, null, default);
        var disabled = await _sync.LoadLocalConnectionProfileAsync(default);
        Assert.False(disabled.Settings.Enabled);
        Assert.True(disabled.Settings.EncryptionKey == replacement);
    }

    [Fact]
    public async Task ChangingLocalKeyAfterPriorSyncAllowsSwitchingTargetWhileBlockingSameTargetKeyMix()
    {
        await Login();
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();
        var backup = await _sync.LocalBackupStateAsync(default);
        var oldKey = _settings.EncryptionKey;
        await _sync.SaveLocalBackupAsync(backup.Generation, oldKey, default);
        var initial = await _sync.LoadLocalConnectionProfileAsync(default);
        var saved = await _sync.SaveConnectionUsingLocalKeyAsync(initial.DeviceId, _settings, default);
        Assert.True(saved.Enabled);

        // Perform a real sync so the original remote directory has an uploaded snapshot.
        await _sync.SyncAsync(initial.DeviceId, saved);

        // Disable sync, then change the local backup/sync key. This must not be deadlocked
        // by the dormant target's prior snapshot.
        await _sync.SaveLocalBackupAsync(backup.Generation, null, default);
        var replacement = Guid.NewGuid().ToString("N");
        await _sync.SaveLocalBackupAsync(backup.Generation, replacement, default);
        Assert.Equal(replacement, (await _sync.LoadLocalConnectionProfileAsync(default)).Settings.EncryptionKey);

        // Re-enabling the SAME remote directory with the replacement key must still be blocked.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sync.SaveConnectionUsingLocalKeyAsync(initial.DeviceId, _settings, default));

        // Restoring the original key still allows re-enabling the original remote directory.
        await _sync.SaveLocalBackupAsync(backup.Generation, oldKey, default);
        var resumed = await _sync.SaveConnectionUsingLocalKeyAsync(initial.DeviceId, _settings, default);
        Assert.True(resumed.Enabled);
        Assert.Equal(oldKey, resumed.EncryptionKey);

        // Disabling again, changing the key, and switching to a NEW target/prefix must succeed.
        await _sync.SaveLocalBackupAsync(backup.Generation, null, default);
        await _sync.SaveLocalBackupAsync(backup.Generation, replacement, default);
        var switched = await _sync.SaveConnectionUsingLocalKeyAsync(
            initial.DeviceId,
            _settings with { Prefix = "libzora-switched" },
            default);
        Assert.True(switched.Enabled);
        Assert.Equal("libzora-switched", switched.Prefix);
        Assert.Equal(replacement, switched.EncryptionKey);
    }

    [Fact]
    public async Task ReloadedProviderOptionsAndProtectedValuesCompareByContent()
    {
        await Login();
        var device = (await _sync.LoadSettingsAsync()).DeviceId;
        await _sync.SaveSettingsAsync(device, _settings with
        {
            ProviderOptions = new Dictionary<string, string> { ["option"] = "before" },
            ProviderSecrets = new Dictionary<string, string> { ["value"] = Guid.NewGuid().ToString() }
        });
        var saved = (await _sync.LoadSettingsAsync()).Settings;
        await _accounts.SignOutAsync();
        var disabled = saved with { Enabled = false };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(device, disabled with
            { ProviderOptions = new Dictionary<string, string> { ["option"] = "after" } }));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(device, disabled with
            { ProviderSecrets = null }));
        // Signed-out callers cannot edit or reuse a former account's profile.
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SaveSettingsAsync(device, disabled));
        Assert.Null((await _sync.LoadSettingsAsync()).Settings.ProviderSecrets);
        await Login();
        var restored = await _sync.LoadSettingsAsync();
        Assert.True(restored.Suspended);
        Assert.True(restored.Settings.ProviderSecrets?["value"] == saved.ProviderSecrets?["value"]);
        await _sync.SaveSettingsAsync(device, restored.Settings);
        Assert.False((await _sync.LoadSettingsAsync()).Suspended);
    }

    [Fact]
    public async Task StaleIdentityRegionAndProviderMustNotReuseASavedGrant()
    {
        await Login();
        var saved = await _sync.LoadSettingsAsync();
        using var session = await _access.TrackSyncAsync(SyncProvider.ICloud, default);
        var account = await _accounts.GetStatusAsync();
        var scope = new AccountChangeScope(_server.User.Id, Region, account.ServerUrl, account.SessionGeneration);
        session.RequireScope(scope);
        Assert.Throws<DeviceFeatureRequiredException>(() => session.RequireScope(scope with { SessionGeneration = account.SessionGeneration + 1 }));
        await _sync.SaveSettingsAsync(saved.DeviceId, _settings);
        var bound = (await _sync.LoadSettingsAsync()).Settings;
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(bound with { AccountRegion = AccountRegion.China }));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.CheckProviderReadinessAsync(bound with { AccountUserId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(saved.DeviceId, _settings));
        await _sync.SaveSettingsAsync(saved.DeviceId, bound with { Prefix = "new-target" });
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(saved.DeviceId, bound));
        Assert.Equal(0, _store.Probes);
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public async Task ContradictoryLifetimeResponsesNeverUnlockProvider()
    {
        await Login();
        _server.UseMinimalMembershipContract = false;
        _server.TransformStatus = s => s with { Membership = s.Membership with { EntitlementExpiresAt = DateTimeOffset.UtcNow.AddDays(1) } };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(_settings));
        _server.LifetimeFeatures = false;
        _server.TransformStatus = s => s with { Membership = s.Membership with { Tier = "lifetime" } };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.TestConnectionAsync(_settings));
        Assert.Equal(0, _store.Opens);
    }

    public void Dispose()
    {
        _accounts.Dispose();
        _http.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root.Root, true);
    }

    private sealed class TrialClock(MembershipHttpHandler server) : TimeProvider
    {
        private readonly List<Deadline> _timers = [];
        public override DateTimeOffset GetUtcNow() => server.Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Deadline(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
        public void Advance(TimeSpan delta)
        {
            server.Now += delta;
            foreach (var timer in _timers.ToArray()) timer.Tick();
        }
        private sealed class Deadline(TrialClock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? _due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
                return true;
            }
            public void Tick()
            {
                if (_due <= clock.GetUtcNow()) { _due = null; callback(state); }
            }
            public void Dispose() => _due = null;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Protector : ISecretProtector
    {
        // Production protectors return independent buffers. The device store wipes
        // plaintext before saving the protected bytes, including in restart tests.
        public byte[] Protect(byte[] data) => data.ToArray();
        public byte[] Unprotect(byte[] data) => data.ToArray();
    }

    private sealed class Probe : ISyncProviderFactory, ISyncProviderReadiness, ISyncObjectStore
    {
        public int Probes { get; private set; }
        public Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken token)
        {
            Probes++;
            return Task.FromResult(new SyncProviderReadiness(SyncProviderReadinessState.Ready));
        }
        public int Opens { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.ICloud, "icloud", "iCloud", new SyncProviderCapabilities());
        public ISyncObjectStore Create(S3SyncSettings settings) { Opens++; return this; }
        public string BuildStorageIdentity(S3SyncSettings settings) => "mock";
        public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) => left.Prefix == right.Prefix;
        public Task TestWriteAsync(string prefix, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return Finish.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<SyncObjectMetadata>>([]);
        public Task<bool> ExistsAsync(string key, CancellationToken token) => Task.FromResult(false);
        public Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0) => throw new NotSupportedException();
        public int Uploads { get; private set; }
        public TaskCompletionSource UploadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? HoldUpload { get; set; }
        public async Task PutAsync(string key, Stream data, string contentType, CancellationToken token, string? knownSha256 = null)
        {
            token.ThrowIfCancellationRequested();
            UploadStarted.TrySetResult();
            if (HoldUpload is { } hold) await hold.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            Uploads++;
        }
        public Task DeleteAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
