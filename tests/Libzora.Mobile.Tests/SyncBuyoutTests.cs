using System.Net;
using System.Net.Http.Json;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Libzora.Mobile.Localization;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class SyncBuyoutTests : IDisposable
{
    private const AccountRegion Region = AccountRegion.International;
    private readonly AppPaths _root = new(Directory.CreateTempSubdirectory().FullName);
    private readonly MembershipHttpHandler _server = new();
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
        _accounts = new AccountService(_root, protector, _http, dataRegion: Region);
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

    [Fact]
    public async Task LegacyLifetimeAndLimitedGrantsHaveDifferentProviderScope()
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
            await _access.EnsureFeatureAsync(DeviceFeature.CustomS3);
            await _access.EnsureFeatureAsync(DeviceFeature.CustomWebDav);
            await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.ICloud));
        }
        _server.ProExpiresAt = DateTimeOffset.UtcNow.AddDays(-1);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.CustomS3));
        Assert.DoesNotContain("trial", _server.RequestedActions);
    }

    [Fact]
    public async Task TemporaryEntitlementTimesOutEvenWithoutAnotherRefresh()
    {
        await Login();
        using var queued = await _access.TrackSyncAsync(SyncProvider.WebDav, default);
        _server.LifetimeFeatures = false;
        _server.ProExpiresAt = DateTimeOffset.UtcNow.AddSeconds(2);
        var status = await _access.RefreshAsync();
        Assert.True(status.CanUseFeatures);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Task.Delay(Timeout.Infinite, queued.Token).WaitAsync(TimeSpan.FromSeconds(10)));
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
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(device, _settings));
        var file = new BookFile { RelativePath = "library/fictional.epub", Sha256 = new string('a', 64) };
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.EnsureBookFileDownloadedAsync(device, _settings, file));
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
        foreach (var source in new[] { SyncBuyoutSession.Requirement, SyncBuyoutSession.Unavailable, SyncBuyoutSession.SignIn })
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task NativeLifecycleStaysLocalUntilConsentAndExplicitAutoSync(bool configured, bool automatic) =>
        _session.Session.Dispatch(async () =>
        {
            var access = new MobileNetworkAccess(false);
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

            // Offline is a complete decision, not an invitation to auto-sync
            // after accepting the legal agreement or on foreground activity.
            preferences.UpdateAndSave(value => value with { OnboardingAccepted = true });
            shell.StartNativeServices();
            shell.OnAppResumed();
            await shell.CheckDevicesIfDueAsync();
            await MobileSync.RunInBackgroundAsync(services, default);
            await DrainAsync();
            Assert.Equal(before, _store.Opens);
            // The native shelf initializes local storage independently of sync.
            await modules.Library.Books.InitializeAsync();
            Assert.Empty(await modules.Library.Books.SearchAsync());

            access.SetAllowed(true);
            shell.StartNativeServices();
            await DrainAsync();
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
    public async Task DefaultBuildRemainsFreeButOptInBackgroundAndManualRunsRequireLogin()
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
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => MobileSync.RunInBackgroundAsync(gated, default));
        Assert.Equal(0, _store.Opens);
        Assert.True((await modules.Sync.Service.LoadSettingsAsync()).Settings.Enabled);
        await _accounts.SelectRegionAsync(AccountRegion.China);
        var denied = await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _access.EnsureFeatureAsync(DeviceFeature.ICloud));
        Assert.Equal(SyncBuyoutSession.Unavailable, denied.Message);
        Assert.Empty(_server.RequestedActions);
    }

    public void Dispose()
    {
        _accounts.Dispose();
        _http.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root.Root, true);
    }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }

    private sealed class Probe : ISyncProviderFactory, ISyncObjectStore
    {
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
        public Task PutAsync(string key, Stream data, string contentType, CancellationToken token, string? knownSha256 = null) => throw new NotSupportedException();
        public Task DeleteAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
