using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class MobileOnboardingUpgradeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LibzoraMobileUpgradeTests", Guid.NewGuid().ToString("N"));

    public MobileOnboardingUpgradeTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void FreshInstallAndUnfinishedConsentRemainUnacceptedAcrossLaunches()
    {
        var installation = new AppPaths(_root);
        var paths = AccountRegionPaths.ForRegion(installation, AccountRegion.International);
        paths.EnsureDirectories();
        var store = new MobilePreferencesStore(paths);
        store.Load();
        Assert.False(store.Current.OnboardingAccepted);
        store.UpdateAndSave(value => value with { OnboardingAccepted = false });
        var reloaded = new MobilePreferencesStore(paths);
        reloaded.Load();
        Assert.False(reloaded.Current.OnboardingAccepted);
        Assert.Equal(AccountRegion.International, AccountRegionPaths.ReadActiveRegion(installation));
    }

    [Theory]
    [InlineData("{\"ReaderFontScale\":1.4}", true)]
    [InlineData("{\"OnboardingAccepted\":true,\"ReaderFontScale\":1.4}", true)]
    [InlineData("{\"OnboardingAccepted\":false,\"ReaderFontScale\":1.4}", false)]
    public void ExistingPreferencesMigrateOnlyMissingWelcomeState(string json, bool accepted)
    {
        var paths = new AppPaths(_root);
        File.WriteAllText(Path.Combine(_root, "mobile-preferences.json"), json);
        var store = new MobilePreferencesStore(paths);
        store.Load();
        Assert.Equal(accepted, store.Current.OnboardingAccepted);
        Assert.Equal(1.4, store.Current.ReaderFontScale);
        var repeated = new MobilePreferencesStore(paths);
        repeated.Load();
        Assert.Equal(accepted, repeated.Current.OnboardingAccepted);
        Assert.Equal(1.4, repeated.Current.ReaderFontScale);
    }

    [Fact]
    public void CompletionSurvivesSchemaChangesRegionalSwitchAndStaleSave()
    {
        var installation = new AppPaths(_root);
        installation.EnsureDirectories();
        var store = new MobilePreferencesStore(installation);
        store.Load();
        store.UpdateAndSave(value => value with { OnboardingAccepted = true, ReaderFontScale = 1.4 });
        var international = AccountRegionPaths.ForRegion(installation, AccountRegion.International);
        international.EnsureDirectories();
        var other = new MobilePreferencesStore(international);
        other.Load();
        Assert.True(other.Current.OnboardingAccepted);
        Assert.Equal(new MobilePreferences().ReaderFontScale, other.Current.ReaderFontScale); // Do not copy regional reading preferences.
        other.UpdateAndSave(value => value with { OnboardingAccepted = false, PreferencesSchemaVersion = 0 });
        Assert.True(other.Current.OnboardingAccepted);
        File.Delete(Path.Combine(_root, "mobile-preferences.json")); // Only this synthetic fixture is modified.
        File.Delete(Path.Combine(international.Root, "mobile-preferences.json"));
        var reloaded = new MobilePreferencesStore(international);
        reloaded.Load();
        Assert.True(reloaded.Current.OnboardingAccepted);
    }

    [Fact]
    public void LegacyMobileRootAndUnselectedRegionRetainWelcomeAndReaderPreferences()
    {
        var oldRoot = Path.Combine(_root, "Kkindle");
        Directory.CreateDirectory(oldRoot);
        File.WriteAllText(Path.Combine(oldRoot, "mobile-preferences.json"), "{\"ReaderFontScale\":1.4,\"UiLanguage\":\"en-US\"}");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolved = InstallationDataCompatibility.ResolveRoot(Path.Combine(_root, "Libzora"), oldRoot);
            Assert.Equal(oldRoot, resolved);
            var installation = new AppPaths(resolved);
            Assert.Equal(AccountRegion.China, AccountRegionPaths.ReadActiveRegion(installation));
            var store = new MobilePreferencesStore(installation);
            store.Load();
            Assert.True(store.Current.OnboardingAccepted);
            Assert.Equal(1.4, store.Current.ReaderFontScale);
            Assert.Equal("en-US", store.Current.UiLanguage);
        }
        Assert.False(Directory.Exists(Path.Combine(_root, "Libzora")));
    }

    [Fact]
    public void FailedAcknowledgementDoesNotPersistAnInstallationCompletionMarker()
    {
        var paths = new AppPaths(_root);
        Directory.CreateDirectory(Path.Combine(_root, "mobile-preferences.json"));
        var store = new MobilePreferencesStore(paths);
        store.Load();
        var failure = Assert.ThrowsAny<Exception>(() => store.UpdateAndSave(value => value with { OnboardingAccepted = true }));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.False(store.Current.OnboardingAccepted);
        Assert.False(InstallationOnboardingState.IsCompleted(paths));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
