using Foundation;
using Libzora.ApplicationServices;
using Libzora.Infrastructure;
using Libzora.Core;
using Libzora.Mobile;
using Libzora.Platform.Common;

namespace Libzora.iOSHead;

/// <summary>Chooses the iOS implementations of the Core platform contracts.</summary>
internal static class IOSMobileHost
{
    private static string LegacyNetworkKey => AccountServerEndpoints.IsFullBetaBuild
        ? "libzora.qa17.network.choice.v1" : "libzora.network.choice.v1";
    private static string DataFolder => AccountServerEndpoints.IsFullBetaBuild ? "LibzoraStoreKitQA17" : "Libzora";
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
#if DEBUG && LIBZORA_OFFICIAL_CLOUD_SANDBOX
        if (NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.sync25r2isolated")
            throw new InvalidOperationException("An isolated Debug app is required for official cloud QA.");
#endif
#if LIBZORA_FULL_BETA
        if (!AccountServerEndpoints.IsFullBetaBuild || AccountServerEndpoints.IsProductionBuild
            || NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora"
            || NSBundle.MainBundle.ObjectForInfoDictionary("LibzoraAccountDeployment")?.ToString() != "full-beta"
            || ICloudSyncContainer.Identifier != "iCloud.com.kingstacker.libzora.beta")
            throw new InvalidOperationException("Full Beta distribution policy mismatch.");
#else
        if (AccountServerEndpoints.IsFullBetaBuild)
            throw new InvalidOperationException("A Beta account assembly cannot be used in another application channel.");
        var deployment = NSBundle.MainBundle.ObjectForInfoDictionary("LibzoraAccountDeployment")?.ToString();
        if (deployment == "full-beta" || AccountServerEndpoints.IsProductionBuild != (deployment == "production")
            || AccountServerEndpoints.IsProductionBuild && (AccountServerEndpoints.IsAppleStoreKitSandboxBuild
                || NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora"
                || ICloudSyncContainer.Identifier != "iCloud.com.kingstacker.libzora"))
            throw new InvalidOperationException("iOS distribution policy mismatch.");
#endif
        var dataHome = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Reuse the existing phone sandbox library + Keychain namespace without
        // migrating its login, membership cache, sync profile or reading data.
        var root = Path.Combine(dataHome, DataFolder);
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var ttsCacheDirectory = Path.Combine(CacheDirectory, DataFolder, "tts");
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
            LocalFileChangeStamps = new Libzora.Platform.Common.LocalFileChangeStampSource(),
#if LIBZORA_SWIFT_UI
            UsesNativeRoot = true,
#if LIBZORA_FULL_BETA || LIBZORA_OFFICIAL_CLOUD || (DEBUG && LIBZORA_OFFICIAL_CLOUD_SANDBOX)
            OfficialCloudCacheRoot = Path.Combine(CacheDirectory, DataFolder, "official-cloud"),
#if LIBZORA_FULL_BETA || (DEBUG && LIBZORA_OFFICIAL_CLOUD_SANDBOX)
            UseOfficialCloudSandbox = true,
#endif
#endif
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
        providers.Register(new AppleCloudKitSyncProviderFactory());
#endif
        return providers;
    }
}
