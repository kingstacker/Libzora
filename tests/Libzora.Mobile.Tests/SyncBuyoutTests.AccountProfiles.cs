using System.Reflection;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class SyncBuyoutTests
{
    [Theory]
    [InlineData("settings.sync.save", false, true, true)]
    [InlineData("settings.sync.save", false, false, false)]
    [InlineData("settings.sync.save", true, true, false)]
    [InlineData("settings.sync.test", false, false, true)]
    [InlineData("settings.sync.test", true, false, false)]
    [InlineData("settings.sync.readiness", false, true, false)]
    [InlineData("settings.sync.access", false, true, false)]
    public void FirstEnableOrConnectionTestNeedsExplicitLibraryConfirmation(string command, bool confirmed, bool enabled, bool expected)
    {
        Assert.Equal(expected, Libzora.iOSHead.IOSNativeRequestPolicy.RequiresLibrarySyncConfirmation(command, confirmed,
            new S3SyncSettings { Enabled = enabled }));
    }

    [Fact]
    public async Task AccountSwitchRetainsBothProfilesWithoutInheritingCredentials()
    {
        await Login();
        var firstUser = _server.User;
        var initial = await _sync.LoadSettingsAsync();
        await _sync.SaveSettingsAsync(initial.DeviceId, _settings with { SecretKey = "first-fictional-secret", AutomaticSyncEnabled = false });
        var first = await _sync.LoadSettingsAsync();
        Assert.True(first.LibrarySyncConfirmed);
        await _accounts.SignOutAsync();
        var signedOut = await _sync.LoadLocalConnectionProfileAsync(default);
        Assert.Empty(signedOut.Settings.SecretKey);
        Assert.Equal(Guid.Empty, signedOut.Settings.AccountUserId);
        Assert.False(signedOut.Settings.Enabled);
        Assert.True((await _sync.LocalBackupStateAsync(default)).HasKey);

        SetFixtureUser(new AccountUser(Guid.NewGuid(), "second_fictional_reader"));
        await Login();
        var second = await _sync.LoadSettingsAsync();
        Assert.Empty(second.Settings.SecretKey);
        Assert.False(second.Settings.ProviderChosenByUser || second.Settings.Enabled || second.LibrarySyncConfirmed);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(first.DeviceId, first.Settings));
        await _sync.SaveSettingsAsync(second.DeviceId, _settings with { SecretKey = "second-fictional-secret" });
        Assert.Equal("second-fictional-secret", (await _sync.LoadSettingsAsync()).Settings.SecretKey);
        await _accounts.SignOutAsync();

        SetFixtureUser(firstUser);
        await Login();
        var restored = await _sync.LoadSettingsAsync();
        Assert.True(restored.Suspended && restored.LibrarySyncConfirmed);
        Assert.Equal(first.Settings with { Enabled = false }, restored.Settings);
        await _sync.SaveConnectionUsingLocalKeyAsync(restored.DeviceId, restored.Settings with { Enabled = true }, default);
        Assert.True((await _sync.LoadSettingsAsync()).Settings.Enabled);
        var files = Directory.GetFiles(Path.Combine(AccountRegionPaths.ForRegion(_root, Region).Data, "sync-accounts"), "*.json");
        Assert.Equal(2, files.Length);
        Assert.All(files, file => Assert.DoesNotContain("fictional", Path.GetFileName(file)));
    }

    [Fact]
    public async Task RelaunchKeepsActivationButNewLoginRequiresManualResume()
    {
        await Login();
        var initial = await _sync.LoadSettingsAsync();
        await _sync.SaveSettingsAsync(initial.DeviceId, _settings);
        var saved = await _sync.LoadSettingsAsync();
        using (var restartedAccounts = new AccountService(_root, new Protector(), _http, _clock, dataRegion: Region))
        {
            var restartedSync = new S3SyncService(AccountRegionPaths.ForRegion(_root, Region), new Protector(), restartedAccounts,
                Region, new DeviceMembershipService(restartedAccounts) { RequireSyncBuyout = true }, SyncProviderRegistry.CreateDefault().Register(_store));
            Assert.Equal(saved.Settings, (await restartedSync.LoadSettingsAsync()).Settings);
        }
        _server.Offline = true;
        Assert.False(await _accounts.SignOutAsync());
        var signedOut = await _sync.LoadSettingsAsync();
        Assert.False(signedOut.Settings.Enabled);
        Assert.Equal(saved.Settings.EncryptionKey, signedOut.Settings.EncryptionKey);
        _server.Offline = false;
        await Login();
        var paused = await _sync.LoadSettingsAsync();
        Assert.True(paused.Suspended);
        Assert.Equal(saved.Settings with { Enabled = false }, paused.Settings);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => _sync.SyncAsync(saved.DeviceId, saved.Settings));
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public async Task LegacyProfileIsVisibleOnlyToItsOriginalOwnerAndIsNotOverwritten()
    {
        await Login();
        var account = await _accounts.GetStatusAsync();
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        var legacyStore = new S3SyncSettingsStore(paths, new Protector());
        var legacy = _settings with { AccountUserId = account.User!.Id, AccountServerUrl = account.ServerUrl, SecretKey = "legacy-fictional-secret" };
        var device = Guid.NewGuid().ToString("N");
        await legacyStore.SaveAsync(device, legacy);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();
        var ungated = new S3SyncService(paths, new Protector(), _accounts, Region,
            new DeviceMembershipService(_accounts), SyncProviderRegistry.CreateDefault().Register(_store));
        await ungated.SyncAsync(device, legacy);
        var legacyStatus = await ungated.GetStatusAsync(device, legacy);
        Assert.NotNull(legacyStatus.LastSyncAt);
        var originalBytes = await File.ReadAllBytesAsync(legacyStore.SettingsPath);
        var visible = await _sync.LoadSettingsAsync();
        Assert.True(visible.Suspended && visible.LibrarySyncConfirmed);
        Assert.Equal(legacy with { Enabled = false }, visible.Settings);
        Assert.Equal(legacyStatus.LastSyncAt, (await _sync.GetStatusAsync(device, visible.Settings)).LastSyncAt);
        await _accounts.SignOutAsync();
        SetFixtureUser(new AccountUser(Guid.NewGuid(), "different_fictional_reader"));
        await Login();
        var draft = await _sync.LoadSettingsAsync();
        Assert.Empty(draft.Settings.SecretKey);
        Assert.False(draft.LibrarySyncConfirmed);
        await _sync.SaveSettingsAsync(draft.DeviceId, _settings);
        var secondProfile = await _sync.LoadSettingsAsync();
        Assert.Null((await _sync.GetStatusAsync(secondProfile.DeviceId, secondProfile.Settings)).LastSyncAt);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(legacyStore.SettingsPath));
    }

    [Fact]
    public async Task UnboundLegacyCredentialsAreNotClaimedByTheFirstLogin()
    {
        var store = new S3SyncSettingsStore(AccountRegionPaths.ForRegion(_root, Region), new Protector());
        await store.SaveAsync(Guid.NewGuid().ToString("N"), _settings with { SecretKey = "unbound-fictional-value" });
        var bytes = await File.ReadAllBytesAsync(store.SettingsPath);
        await Login();
        var draft = await _sync.LoadSettingsAsync();
        Assert.Empty(draft.Settings.SecretKey);
        Assert.False(draft.LibrarySyncConfirmed || draft.Settings.Enabled || draft.Settings.ProviderChosenByUser);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(store.SettingsPath));
    }

    [Fact]
    public async Task AccountBaselinesRemainSeparateEvenForTheSameProviderIdentity()
    {
        await Login();
        var firstUser = _server.User;
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await new ReaderDataService(paths).InitializeAsync();
        var initial = await _sync.LoadSettingsAsync();
        await _sync.SaveSettingsAsync(initial.DeviceId, _settings);
        var first = await _sync.LoadSettingsAsync();
        await _sync.SyncAsync(first.DeviceId, first.Settings);
        var firstStatus = await _sync.GetStatusAsync(first.DeviceId, first.Settings);
        Assert.NotNull(firstStatus.LastSyncAt);
        await _accounts.SignOutAsync();
        SetFixtureUser(new AccountUser(Guid.NewGuid(), "baseline_fictional_reader"));
        await Login();
        var second = await _sync.LoadSettingsAsync();
        Assert.Null((await _sync.GetStatusAsync(first.DeviceId, first.Settings)).LastSyncAt);
        await _sync.SaveSettingsAsync(second.DeviceId, _settings);
        second = await _sync.LoadSettingsAsync();
        Assert.Null((await _sync.GetStatusAsync(second.DeviceId, second.Settings)).LastSyncAt);
        await _sync.SyncAsync(second.DeviceId, second.Settings);
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(paths.Data, "sync-account-state")).Length);
        await _accounts.SignOutAsync();
        SetFixtureUser(firstUser);
        await Login();
        first = await _sync.LoadSettingsAsync();
        Assert.Equal(firstStatus.LastSyncAt, (await _sync.GetStatusAsync(first.DeviceId, first.Settings)).LastSyncAt);
        await _sync.ResetLocalBaselineAsync(first.DeviceId);
        Assert.Null((await _sync.GetStatusAsync(first.DeviceId, first.Settings)).LastSyncAt);
    }

    [Fact]
    public async Task SignedOutKeyEditAndPortableRestoreLeaveTheLegacyOwnerUntouched()
    {
        await Login();
        var owner = await _accounts.GetStatusAsync();
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        var legacy = new S3SyncSettingsStore(paths, new Protector());
        var device = Guid.NewGuid().ToString("N");
        await legacy.SaveAsync(device, _settings with
        {
            AccountUserId = owner.User!.Id, AccountServerUrl = owner.ServerUrl,
            Endpoint = "https://legacy.example.invalid"
        });
        var original = await File.ReadAllBytesAsync(legacy.SettingsPath);
        await _accounts.SignOutAsync();
        var key = Guid.NewGuid().ToString("N");
        await _sync.SaveLocalBackupAsync((await _sync.LocalBackupStateAsync(default)).Generation, key, default);
        var backup = new AppBackupService(paths, new Protector(), Region);
        var archive = Path.Combine(_root.Root, "scoped.libzora");
        await backup.ExportAsync(archive);
        Assert.Null((await backup.ImportAsync(archive)).S3Settings);
        Assert.Equal(original, await File.ReadAllBytesAsync(legacy.SettingsPath));
        Assert.Equal(key, (await _sync.LoadSettingsAsync()).Settings.EncryptionKey);
        await Login();
        var restored = await _sync.LoadSettingsAsync();
        Assert.True(restored.Suspended);
        Assert.Equal(key, restored.Settings.EncryptionKey);
        Assert.Equal(key, (await _sync.LoadLocalConnectionProfileAsync(default)).Settings.EncryptionKey);
        var saved = await _sync.SaveConnectionUsingLocalKeyAsync(device, restored.Settings with { Enabled = true }, default);
        Assert.Equal(key, saved.EncryptionKey);
    }

    [Fact]
    public async Task ClearingTheBackupKeyCannotBeUndoneByResumingAnOldProfile()
    {
        await Login();
        var device = (await _sync.LoadSettingsAsync()).DeviceId;
        await _sync.SaveSettingsAsync(device, _settings);
        await _accounts.SignOutAsync();
        await _sync.SaveLocalBackupAsync((await _sync.LocalBackupStateAsync(default)).Generation, string.Empty, default);
        await Login();
        var paused = await _sync.LoadSettingsAsync();
        Assert.True(paused.Suspended);
        Assert.Empty(paused.Settings.EncryptionKey);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sync.SaveConnectionUsingLocalKeyAsync(device, paused.Settings with { Enabled = true }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _sync.TestConnectionUsingLocalKeyAsync(paused.Settings, default));
        Assert.False((await _sync.LocalBackupStateAsync(default)).HasKey);
        Assert.Equal(0, _store.Opens);
    }

    [Fact]
    public async Task MalformedProfileIsNeitherClaimedFromLegacyNorOverwritten()
    {
        await Login();
        var device = (await _sync.LoadSettingsAsync()).DeviceId;
        await _sync.SaveSettingsAsync(device, _settings);
        var paths = AccountRegionPaths.ForRegion(_root, Region);
        var profile = Assert.Single(Directory.GetFiles(Path.Combine(paths.Data, "sync-accounts"), "*.json"));
        await File.WriteAllTextAsync(profile, "{");
        Assert.False((await _sync.LoadSettingsAsync()).Settings.Enabled);
        await Assert.ThrowsAsync<InvalidDataException>(() => _sync.SaveSettingsAsync(device, _settings));
        Assert.Equal("{", await File.ReadAllTextAsync(profile));
    }

    [Fact]
    public async Task FailureToPersistLocalLogoutStillRevokesTheServerSession()
    {
        await Login();
        var sessionPath = Assert.Single(Directory.GetFiles(_root.Data, "account-session*.json"));
        File.Move(sessionPath, sessionPath + ".previous");
        Directory.CreateDirectory(sessionPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _accounts.SignOutAsync());
        Assert.True(_server.Revoked);
    }

    [Fact]
    public void ProfileIdentitySeparatesRegionsAndServers()
    {
        var user = Guid.NewGuid();
        static string Identity(AccountRegion region, string server, Guid id) => (string)typeof(S3SyncSettingsStore)
            .GetMethod("ProfileIdentity", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [region, server, id])!;
        var original = Identity(Region, "https://first.example.invalid", user);
        Assert.NotEqual(original, Identity(AccountRegion.China, "https://first.example.invalid", user));
        Assert.NotEqual(original, Identity(Region, "https://second.example.invalid", user));
        Assert.NotEqual(original, Identity(Region, "https://first.example.invalid", Guid.NewGuid()));
    }

    [Fact]
    public async Task LogoutCancelsTheSyncSessionBeforeWaitingForServerRevocation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new DelayedLogoutHandler(_server, entered, release));
        using var accounts = new AccountService(_root, new Protector(), http, _clock, dataRegion: Region);
        await accounts.SelectRegionAsync(Region);
        await accounts.SignInAsync(AccountRegions.DefaultServerUrl(Region), _server.User.Username, MembershipHttpHandler.Password);
        using var session = await new DeviceMembershipService(accounts) { RequireSyncBuyout = true }.TrackSyncAsync(SyncProvider.ICloud, default);
        var logout = accounts.SignOutAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(logout.IsCompleted);
            Assert.True(session.Token.IsCancellationRequested);
        }
        finally { release.TrySetResult(); }
        Assert.True(await logout);
    }

    private void SetFixtureUser(AccountUser user) => typeof(MembershipHttpHandler).GetProperty(nameof(MembershipHttpHandler.User))!.SetValue(_server, user);

    private sealed class DelayedLogoutHandler(MembershipHttpHandler inner, TaskCompletionSource entered, TaskCompletionSource release) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/logout", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return await _inner.SendAsync(request, token);
        }
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
}
