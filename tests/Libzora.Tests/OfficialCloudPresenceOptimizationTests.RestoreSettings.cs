using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.Common;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private static async Task<Dictionary<string, S3AppSettingStamp>> PublishedVersionsAsync(Fixture fixture)
    {
        var saved = await fixture.State();
        var published = await (Task<S3SyncState>)typeof(S3SyncService).GetMethod("LoadStateAsync", Hidden)!
            .Invoke(fixture.Engine, [fixture.Device, saved.StorageIdentity, CancellationToken.None])!;
        return published.LastUploadedSnapshot!.Settings!.AppFieldVersions!;
    }

    private async Task<string> PrepareSettingsRestoreAsync(Fixture fixture, CloudRestoreMode mode)
    {
        fixture.Store.TrackHistory = true;
        var book = Assert.Single(await fixture.Library.SearchAsync());
        await fixture.Library.RenameBookAsync(book.Id, "Newer title");
        await new AppSettingsStore(fixture.Paths).SaveAsync(new AppSettings
        {
            AutoBackupEnabled = false, AutoBackupRetention = 17, ShowSyncStatusIcon = false
        });
        Assert.False((await fixture.Sync()).IsPartial);
        var target = new S3SyncStoredSettings(fixture.Device, fixture.Settings);
        var history = await fixture.Engine.CloudVersionsAsync(target);
        var source = Assert.Single(history.Items);
        var archive = Path.Combine(_root, "restore-settings.libzora");
        await fixture.Engine.PrepareCloudRestoreAsync(target, source.Id, history.Cursor, history.Epoch,
            mode == CloudRestoreMode.AdoptLatest ? CloudRestoreMode.Replace : mode,
            mode == CloudRestoreMode.Selected ? book.Id : null, archive);
        if (mode != CloudRestoreMode.AdoptLatest) return archive;
        var latest = await fixture.Engine.CloudVersionsAsync(target);
        Assert.True(latest.NeedsLocalRestore);
        archive = Path.Combine(_root, "adopt-settings.libzora");
        await fixture.Engine.PrepareCloudRestoreAsync(target, Guid.Empty, latest.Cursor, latest.Epoch,
            CloudRestoreMode.AdoptLatest, null, archive);
        return archive;
    }

    [Theory]
    [InlineData(CloudRestoreMode.Replace)]
    [InlineData(CloudRestoreMode.AdoptLatest)]
    [InlineData(CloudRestoreMode.Merge)]
    [InlineData(CloudRestoreMode.Selected)]
    public async Task HistoryKeepsDeviceProfilesAndCarriesOnlyWinningPreferenceVersions(CloudRestoreMode mode)
    {
        var app = new AppSettingsStore(new AppPaths(_root));
        await app.SaveAsync(new AppSettings { AutoBackupEnabled = true, AutoBackupRetention = 8 });
        var fixture = await NewCloud();
        var original = await PublishedVersionsAsync(fixture);
        var protector = new TestHelpers.PlaintextSecretProtector();
        var sync = new S3SyncSettingsStore(fixture.Paths, protector);
        await sync.SaveAsync(fixture.Device, fixture.Settings with { Bucket = "dormant-personal-bucket" });
        var archive = await PrepareSettingsRestoreAsync(fixture, mode);
        var replace = mode is CloudRestoreMode.Replace or CloudRestoreMode.AdoptLatest;
        var expected = replace ? original : await PublishedVersionsAsync(fixture);

        // Local-only changes while the archive is waiting are not library edits.
        await app.SaveAsync((await app.LoadAsync()) with { NetworkEnabled = false, CalibrePath = "local-calibre" });
        await new AiSettingsStore(fixture.Paths, protector).SaveAsync(new AiConnectionSettings
        {
            Provider = "custom", BaseUrl = "https://model.example.invalid/v1", Model = "local-model",
            ApiKey = Guid.NewGuid().ToString("N")
        });
        await new KindleEmailSettingsStore(fixture.Paths, protector).SaveAsync(new KindleEmailSettings
        {
            SenderEmailAddress = "sender@example.invalid", SmtpHost = "smtp.example.invalid",
            SmtpPassword = Guid.NewGuid().ToString("N")
        });
        var profiles = new[] { "ai-settings.json", "kindle-email-settings.json", "s3-sync-settings.json" }
            .Select(name => Path.Combine(fixture.Paths.Data, name)).ToDictionary(path => path, File.ReadAllBytes);
        var backups = new AppBackupService(fixture.Paths, protector);
        var result = await fixture.Engine.ImportPreparedCloudRestoreAsync(backups, archive);
        Assert.Null(result.S3Settings);
        Assert.Equal("local-model", result.AiSettings.Model);
        Assert.Equal("smtp.example.invalid", result.KindleEmailSettings.SmtpHost);
        foreach (var (path, bytes) in profiles) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        var restored = await app.LoadAsync();
        Assert.False(restored.NetworkEnabled);
        Assert.Equal("local-calibre", restored.CalibrePath);
        Assert.Equal(replace, restored.AutoBackupEnabled);
        Assert.Equal(replace ? 8 : 17, restored.AutoBackupRetention);
        Assert.Equal(replace, restored.ShowSyncStatusIcon);

        // Recreate the service so only durable provenance can reach the next publication.
        var restarted = fixture with
        {
            Engine = new S3SyncService(fixture.Paths, protector,
                SyncProviderRegistry.CreateDefault().Register(new Factory(fixture.Store)), new AllowAllFeatures())
                { LocalFileChangeStamps = new LocalFileChangeStampSource() }
        };
        Assert.False((await restarted.Sync()).IsPartial);
        var versions = await PublishedVersionsAsync(restarted);
        foreach (var (name, stamp) in expected) Assert.Equal(stamp, versions[name]);
        if (mode == CloudRestoreMode.AdoptLatest)
        {
            await backups.ImportAsync(Assert.Single(Directory.GetFiles(fixture.Paths.Backups, "before-cloud-restore-*.libzora")));
            foreach (var (path, bytes) in profiles) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task HistoryPreferenceWriteFailureRollsBackLibrarySettingsTimestampAndMarker()
    {
        var fixture = await NewCloud();
        var protector = new TestHelpers.PlaintextSecretProtector();
        await new S3SyncSettingsStore(fixture.Paths, protector).SaveAsync(fixture.Device, fixture.Settings);
        var archive = await PrepareSettingsRestoreAsync(fixture, CloudRestoreMode.Replace);
        var before = await File.ReadAllBytesAsync(fixture.Paths.Settings);
        var timestamp = File.GetLastWriteTimeUtc(fixture.Paths.Settings);
        Directory.CreateDirectory(fixture.Paths.Settings + ".tmp");
        var error = await Record.ExceptionAsync(() => fixture.Engine.ImportPreparedCloudRestoreAsync(
            new AppBackupService(fixture.Paths, protector), archive));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.IsNotType<AppBackupRollbackException>(error);
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Paths.Settings));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(fixture.Paths.Settings));
        Assert.Equal("Newer title", Assert.Single(await fixture.Library.SearchAsync()).Title);
        Assert.False(File.Exists(Path.Combine(fixture.Paths.Data, AppBackupService.PendingSyncBaselineResetFileName)));
        Assert.Empty(Directory.GetDirectories(fixture.Paths.Data, ".libzora-rollback-*"));
    }

    [Fact]
    public async Task PreparedHistoryRejectsChangedConnectionWithSameAccountAndKey()
    {
        var fixture = await NewCloud();
        var protector = new TestHelpers.PlaintextSecretProtector();
        var store = new S3SyncSettingsStore(fixture.Paths, protector);
        await store.SaveAsync(fixture.Device, fixture.Settings);
        var archive = await PrepareSettingsRestoreAsync(fixture, CloudRestoreMode.Replace);
        await store.SaveAsync(fixture.Device, fixture.Settings with { OfficialCloudGeneration = 1 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Engine.ImportPreparedCloudRestoreAsync(
            new AppBackupService(fixture.Paths, protector), archive));
        Assert.Equal("Newer title", Assert.Single(await fixture.Library.SearchAsync()).Title);
        Assert.Equal(1, (await store.LoadAsync()).Settings.OfficialCloudGeneration);
        Assert.False(File.Exists(Path.Combine(fixture.Paths.Data, AppBackupService.PendingSyncBaselineResetFileName)));
    }

    [Fact]
    public async Task PreparedHistoryRejectsSameUserReloginOnUnscopedProfile()
    {
        using var handler = new MembershipHttpHandler();
        using var http = new HttpClient(handler);
        var paths = new AppPaths(_root);
        var protector = new TestHelpers.PlaintextSecretProtector();
        using var accounts = new AccountService(paths, protector, http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        var account = await accounts.GetStatusAsync();
        var store = new FullStore { SupportsRevisionedCleanup = true };
        var engine = new S3SyncService(paths, protector, accounts, account.Region, new AllowAllFeatures(),
            SyncProviderRegistry.CreateDefault().Register(new Factory(store))) { LocalFileChangeStamps = new LocalFileChangeStampSource() };
        var settings = new S3SyncSettings
        {
            Enabled = true, Provider = SyncProvider.OfficialCloud, AccountRegion = account.Region,
            AccountUserId = account.User!.Id, AccountServerUrl = account.ServerUrl,
            Prefix = "libzora", EncryptionKey = Guid.NewGuid().ToString("N")
        };
        var library = new SqliteBookLibraryService(paths, new BookMetadataService());
        await library.InitializeAsync();
        var reader = new ReaderDataService(paths);
        await reader.InitializeAsync();
        var fixture = new Fixture(paths, engine, store, library, reader, settings, Guid.NewGuid().ToString("N"));
        await new S3SyncSettingsStore(paths, protector).SaveAsync(fixture.Device, settings);
        await fixture.AddBook();
        Assert.False((await fixture.Sync()).IsPartial);
        var archive = await PrepareSettingsRestoreAsync(fixture, CloudRestoreMode.Replace);
        await accounts.SignOutAsync(revokeRemote: false);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, handler.User.Username, MembershipHttpHandler.Password);
        var relogged = await accounts.GetStatusAsync();
        Assert.Equal(account.User.Id, relogged.User!.Id);
        Assert.NotEqual(account.SessionGeneration, relogged.SessionGeneration);
        await Assert.ThrowsAsync<DeviceFeatureRequiredException>(() => engine.ImportPreparedCloudRestoreAsync(
            new AppBackupService(paths, protector), archive));
        Assert.Equal("Newer title", Assert.Single(await library.SearchAsync()).Title);
        Assert.Equal(17, (await new AppSettingsStore(paths).LoadAsync()).AutoBackupRetention);
        Assert.False(File.Exists(Path.Combine(paths.Data, AppBackupService.PendingSyncBaselineResetFileName)));
    }
}
