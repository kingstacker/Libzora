using System.IO.Compression;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Libzora.Tests;

public sealed class UpgradeDataCompatibilityTests : IDisposable
{
    private readonly string _root = TestHelpers.CreateTempDirectory();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnselectedLegacyInstallationRetainsBooksMetadataFilesAndWelcome(bool oldBrand)
    {
        var oldRoot = Path.Combine(_root, oldBrand ? "Kkindle" : "Libzora");
        Directory.CreateDirectory(Path.Combine(oldRoot, "data"));
        if (oldBrand) File.WriteAllBytes(Path.Combine(oldRoot, "data", "kkindle.db"), []);
        var original = new AppPaths(oldRoot);
        var library = new SqliteBookLibraryService(original, new BookMetadataService());
        await library.InitializeAsync();
        var book = await ImportBook(library);
        await new AppSettingsStore(original).SaveAsync(new AppSettings
        {
            OnboardingCompleted = true, UiLanguage = "en-US", LibraryViewMode = "List"
        });
        var body = await File.ReadAllBytesAsync(Path.Combine(original.Data, book.Files[0].RelativePath));
        var settingsBefore = await File.ReadAllBytesAsync(original.Settings);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolved = InstallationDataCompatibility.ResolveRoot(Path.Combine(_root, "Libzora"), Path.Combine(_root, "Kkindle"));
            var installation = new AppPaths(resolved);
            var region = AccountRegionPaths.ReadActiveRegion(installation);
            Assert.Equal(AccountRegion.China, region);
            var paths = AccountRegionPaths.ForRegion(installation, region);
            Assert.Equal(original.Database, paths.Database);
            Assert.Equal(oldBrand ? "kkindle.db" : "libzora.db", Path.GetFileName(paths.Database));
            var restored = Assert.Single(await new SqliteBookLibraryService(paths, new BookMetadataService()).SearchAsync());
            Assert.Equal(book.Id, restored.Id);
            Assert.Equal("Upgrade fixture", restored.Title);
            Assert.Equal("Fixture author", restored.Authors);
            Assert.Equal(book.Files[0].Sha256, restored.Files[0].Sha256);
            Assert.Equal(body, await File.ReadAllBytesAsync(Path.Combine(paths.Data, restored.Files[0].RelativePath)));
            var store = new AppSettingsStore(paths);
            Assert.True(store.LoadSynchronously().OnboardingCompleted);
            var preferences = await store.LoadAsync();
            Assert.True(preferences.OnboardingCompleted);
            Assert.Equal("List", preferences.LibraryViewMode);
            Assert.Equal("en-US", preferences.UiLanguage);
            using var accounts = new AccountService(installation, new TestHelpers.PlaintextSecretProtector());
            Assert.Equal(region, (await accounts.GetStatusAsync()).Region);
            Assert.False(File.Exists(Path.Combine(installation.Data, "account-session.json")));
        }
        Assert.Equal(settingsBefore, await File.ReadAllBytesAsync(original.Settings));
        Assert.False(Directory.Exists(Path.Combine(oldRoot, "regions", "international")));
    }

    [Theory]
    [InlineData(AccountRegion.China)]
    [InlineData(AccountRegion.International)]
    public async Task ExplicitRegionAlwaysWinsEvenWhenBothLibrariesExist(AccountRegion selected)
    {
        var installation = new AppPaths(Path.Combine(_root, "installation"));
        var china = new SqliteBookLibraryService(installation, new BookMetadataService());
        await china.InitializeAsync();
        await ImportBook(china);
        var international = AccountRegionPaths.ForRegion(installation, AccountRegion.International);
        var global = new SqliteBookLibraryService(international, new BookMetadataService());
        await global.InitializeAsync();
        var session = Path.Combine(installation.Data, "account-session.json");
        var json = JsonSerializer.Serialize(new { activeRegion = selected, connections = Array.Empty<object>() });
        await File.WriteAllTextAsync(session, json);
        Assert.Equal(selected, AccountRegionPaths.ReadActiveRegion(installation));
        using var accounts = new AccountService(installation, new TestHelpers.PlaintextSecretProtector());
        Assert.Equal(selected, (await accounts.GetStatusAsync()).Region);
        Assert.Equal(1, await china.GetBookCountAsync());
        Assert.Equal(0, await global.GetBookCountAsync());
        Assert.Equal(json, await File.ReadAllTextAsync(session));
    }

    [Fact]
    public async Task FreshInstallationAndRepeatedUnfinishedConsentStillShowWelcome()
    {
        var installation = new AppPaths(Path.Combine(_root, "fresh"));
        Assert.Equal(AccountRegion.International, AccountRegionPaths.ReadActiveRegion(installation));
        var paths = AccountRegionPaths.ForRegion(installation, AccountRegion.International);
        var store = new AppSettingsStore(paths);
        Assert.False(store.LoadSynchronously().OnboardingCompleted);
        await new SqliteBookLibraryService(paths, new BookMetadataService()).InitializeAsync();
        await store.SaveAsync(new AppSettings { OnboardingCompleted = false });
        Assert.False((await new AppSettingsStore(paths).LoadAsync()).OnboardingCompleted);
        Assert.Equal(AccountRegion.International, AccountRegionPaths.ReadActiveRegion(installation));
    }

    [Fact]
    public async Task PreWelcomeSettingsAndRegionalSwitchRetainInstallationCompletionOnly()
    {
        var installation = new AppPaths(Path.Combine(_root, "existing"));
        installation.EnsureDirectories();
        const string oldSettings = "{\"UiLanguage\":\"en-US\",\"LibraryViewMode\":\"List\"}";
        await File.WriteAllTextAsync(installation.Settings, oldSettings);
        var legacyStore = new AppSettingsStore(installation);
        Assert.True(legacyStore.LoadSynchronously().OnboardingCompleted);
        Assert.True((await legacyStore.LoadAsync()).OnboardingCompleted);
        Assert.Equal(oldSettings, await File.ReadAllTextAsync(installation.Settings));
        var international = AccountRegionPaths.ForRegion(installation, AccountRegion.International);
        var regionalStore = new AppSettingsStore(international);
        Assert.True(regionalStore.LoadSynchronously().OnboardingCompleted);
        Assert.Equal("Grid", regionalStore.LoadSynchronously().LibraryViewMode);
        await regionalStore.SaveAsync(new AppSettings { OnboardingCompleted = true });
        File.Delete(installation.Settings); // Constructed fixture only: completion must survive settings loss.
        File.Delete(international.Settings);
        Assert.True((await new AppSettingsStore(international).LoadAsync()).OnboardingCompleted);
        await regionalStore.SaveAsync(new AppSettings { OnboardingCompleted = false });
        Assert.True((await regionalStore.LoadAsync()).OnboardingCompleted);
    }

    [Fact]
    public async Task LegacyDatabaseWalAndRelocationRemainStartableWithoutRenamingOrOverwriting()
    {
        var source = Path.Combine(_root, "Kkindle");
        Directory.CreateDirectory(Path.Combine(source, "data"));
        var database = Path.Combine(source, "data", "kkindle.db");
        File.WriteAllBytes(database, []);
        var paths = new AppPaths(source);
        var library = new SqliteBookLibraryService(paths, new BookMetadataService());
        await library.InitializeAsync();
        await using var writer = new SqliteConnection($"Data Source={database};Pooling=False");
        await writer.OpenAsync();
        using (var command = writer.CreateCommand())
        {
            command.CommandText = "PRAGMA wal_autocheckpoint=0;";
            await command.ExecuteNonQueryAsync();
        }
        var book = await ImportBook(library);
        await new AppSettingsStore(paths).SaveAsync(new AppSettings { OnboardingCompleted = true });
        Assert.True(File.Exists(database + "-wal"));
        var upgraded = new AppPaths(InstallationDataCompatibility.ResolveRoot(Path.Combine(_root, "Libzora"), source));
        Assert.Equal(book.Id, Assert.Single(await new SqliteBookLibraryService(upgraded, new BookMetadataService()).SearchAsync()).Id);
        Assert.False(File.Exists(Path.Combine(source, "data", "libzora.db")));

        var config = Path.Combine(_root, "configuration");
        var target = Path.Combine(_root, "relocated");
        var result = await new AppDataMigrationService(upgraded, config).MigrateAsync(target);
        Assert.Equal(1, result.BookCount);
        var relocated = new AppPaths(AppRootConfiguration.ResolveRoot(config));
        Assert.Equal("kkindle.db", Path.GetFileName(relocated.Database));
        Assert.Equal(book.Id, Assert.Single(await new SqliteBookLibraryService(relocated, new BookMetadataService()).SearchAsync()).Id);
        Assert.True(new AppSettingsStore(relocated).LoadSynchronously().OnboardingCompleted);
        Assert.True(File.Exists(database));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AppDataMigrationService(relocated, config).MigrateAsync(target));
        Assert.Equal(book.Id, Assert.Single(await new SqliteBookLibraryService(relocated, new BookMetadataService()).SearchAsync()).Id);
    }

    [Fact]
    public void ExistingCurrentRootsAndDatabasesNeverGetReplacedByOldBrandData()
    {
        var current = Path.Combine(_root, "Libzora");
        var legacy = Path.Combine(_root, "Kkindle");
        Directory.CreateDirectory(Path.Combine(legacy, "data"));
        File.WriteAllText(Path.Combine(legacy, "data", "kkindle.db"), "old fixture");
        Directory.CreateDirectory(Path.Combine(current, "regions", "international", "data"));
        File.WriteAllText(Path.Combine(current, "regions", "international", "data", "libzora.db"), "new fixture");
        Assert.Equal(current, InstallationDataCompatibility.ResolveRoot(current, legacy));
        File.WriteAllText(Path.Combine(legacy, "data", "libzora.db"), "current fixture");
        Assert.Equal("libzora.db", Path.GetFileName(new AppPaths(legacy).Database));
        Assert.Equal("old fixture", File.ReadAllText(Path.Combine(legacy, "data", "kkindle.db")));
    }

    [Fact]
    public void BundleReplacementGuardRecognizesNestedAndSymlinkedDataButNotNeighboringLibraries()
    {
        var bundle = Path.Combine(_root, "Libzora.app");
        var nested = Path.Combine(bundle, "Contents", "library");
        var outside = Path.Combine(_root, "Libzora.app-library");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(outside);
        Assert.True(InstallationDataCompatibility.IsWithinDirectory(bundle, bundle));
        Assert.True(InstallationDataCompatibility.IsWithinDirectory(nested, bundle));
        Assert.False(InstallationDataCompatibility.IsWithinDirectory(outside, bundle));
        if (!OperatingSystem.IsWindows())
        {
            var linked = Path.Combine(_root, "linked-library");
            Directory.CreateSymbolicLink(linked, nested);
            Assert.True(InstallationDataCompatibility.IsWithinDirectory(linked, bundle));
            Assert.True(InstallationDataCompatibility.IsWithinDirectory(Path.Combine(linked, "data"), bundle));
        }
    }

    private async Task<Book> ImportBook(SqliteBookLibraryService library)
    {
        var path = Path.Combine(_root, "fixture.epub");
        using (var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
        {
            TestHelpers.AddZipEntry(archive, "mimetype", "application/epub+zip");
            TestHelpers.AddZipEntry(archive, "META-INF/container.xml", """
                <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="book.opf"/></rootfiles></container>
                """);
            TestHelpers.AddZipEntry(archive, "book.opf", """
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>Upgrade fixture</dc:title><dc:creator>Fixture author</dc:creator></metadata><manifest><item id="body" href="body.xhtml" media-type="application/xhtml+xml"/></manifest><spine><itemref idref="body"/></spine></package>
                """);
            TestHelpers.AddZipEntry(archive, "body.xhtml", "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body><p>Synthetic upgrade fixture.</p></body></html>");
        }
        var imported = await library.ImportAsync([path]);
        Assert.True(Assert.Single(imported.Items).Succeeded);
        return Assert.Single(await library.SearchAsync());
    }

    public void Dispose() => TestHelpers.TryDelete(_root);
}
