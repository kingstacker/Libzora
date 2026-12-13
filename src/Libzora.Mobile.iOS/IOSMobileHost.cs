using Foundation;
using Libzora.ApplicationServices;
using Libzora.Infrastructure;
using Libzora.Mobile;
using Libzora.Platform.Common;

namespace Libzora.iOSHead;

/// <summary>Chooses the iOS implementations of the Core platform contracts.</summary>
internal static class IOSMobileHost
{
    private const string LegacyNetworkKey = "libzora.network.choice.v1";
    private static readonly TaskCompletionSource Onboarding = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static Task WaitForOnboardingAsync() => Onboarding.Task;
    internal static void OnboardingAccepted() => Onboarding.TrySetResult();

    internal static void ResumeAutomaticServices(MobileNetworkAccess access)
    {
        NSUserDefaults.StandardUserDefaults.RemoveObject(LegacyNetworkKey);
        access.SetAllowed(true);
    }

    internal static string CacheDirectory => NSFileManager.DefaultManager
            .GetUrls(NSSearchPathDirectory.CachesDirectory, NSSearchPathDomain.User)
            .FirstOrDefault()?.Path
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches");

    public static MobileServices Create(IMobileTabBar? tabBar = null)
    {
        // Keep the library in the app's private, backed-up data container, and store
        // disposable synthesized TTS audio caches under Library/Caches per iOS policy.
        var dataHome = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = InstallationDataCompatibility.ResolveRoot(
            Path.Combine(dataHome, "Libzora"), Path.Combine(dataHome, "Kkindle"));
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var ttsCacheDirectory = Path.Combine(CacheDirectory, "Libzora", "tts");
#if DEBUG
        IOSFishAudioSettings.ImportPreviewCredential();
#endif

        return new MobileServices(
            paths,
            new IOSSecretProtector(Path.Combine(root, "keys")),
            new BookMetadataService(),
            // Calibre is an external process; conversion is unavailable on iOS
            // until replaced by an in-process converter.
            new UnavailableBookFormatConverter(),
            new IOSFileImportSource(),
            // Purchase availability and access enforcement are independent.
            RequireSyncBuyout: true,
            CreateTtsEngine: IOSFishAudioSettings.CreateEngine,
            CreateTtsPlayer: () => new IOSTtsAudioPlayer(),
            TabBar: tabBar,
            BackgroundWork: new IOSBackgroundWork(),
            FileShare: new IOSFileShare(),
            PreferredLanguages: () => NSLocale.PreferredLanguages,
            SyncProviders: CreateSyncProviders(),
            IsSystemLowPowerMode: () => NSProcessInfo.ProcessInfo.LowPowerModeEnabled,
            TtsCacheDirectory: ttsCacheDirectory)
        {
#if LIBZORA_SWIFT_UI
            UsesNativeRoot = true,
            ResolveNativeTtsSettings = IOSFishAudioSettings.EffectiveSettings,
            NetworkAccess = new MobileNetworkAccess(IOSNativeRequestPolicy.AllowAutomaticServices(
                NSUserDefaults.StandardUserDefaults.StringForKey(LegacyNetworkKey)))
#endif
        };
    }

    private static SyncProviderRegistry CreateSyncProviders()
    {
        var providers = SyncProviderRegistry.CreateDefault();
#if LIBZORA_ICLOUD
        providers.Register(new ICloudSyncProviderFactory(new AppleICloudSyncFileSystem()));
#endif
        return providers;
    }
}
