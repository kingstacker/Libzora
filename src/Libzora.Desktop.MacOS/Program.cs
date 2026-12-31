using System.Diagnostics;
using Avalonia;
using Libzora;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.Common;
using Libzora.Platform.MacOS;
using Libzora.Tts.Sherpa;

namespace Libzora.Desktop.MacOS;

internal static class Program
{
    private static QaLaunch? _qa;

    [STAThread]
    public static void Main(string[] args)
    {
        if (CalibreSetupService.PrepareBundledConverterForStartup(args)) return;
        AccountServerEndpoints.VerifyDesktopChannel();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("This Libzora head is for macOS.");

        // Validate the QA profile before resolving or migrating any regular app data.
        _qa = QaLaunch.Resolve();

        // Mirror the Windows head: any unhandled exception is written next to
        // the executable and in the data logs directory before the process
        // dies, so startup failures on a user's Mac are diagnosable.
        try
        {
            var startupPaths = _qa?.Paths ?? new AppPaths(AppRootConfiguration.ResolveRoot(
                MacOSAppData.PrepareConfigurationDirectory(),
                MacOSAppData.ResolveRoot()));
            SoftwareLog.Configure(startupPaths, ApplicationVersion.GetDisplayVersion(typeof(Program).Assembly));
        }
        catch
        {
            // The optional feedback log must never prevent startup.
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WriteCrashLog("UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        // A second launch only asks the running instance to come forward.
        // The DEBUG validation processes stay isolated so they can run next to
        // the user's copy, matching the Windows head.
#if DEBUG
        var isolateValidation = _qa is not null || string.Equals(
                Environment.GetEnvironmentVariable("LIBZORA_AI_PREVIEW"),
                "1",
                StringComparison.Ordinal)
            || string.Equals(
                Environment.GetEnvironmentVariable("LIBZORA_KREADER_VALIDATE"),
                "1",
                StringComparison.Ordinal)
            || string.Equals(
                Environment.GetEnvironmentVariable("LIBZORA_ANIMATION_PROBE"),
                "1",
                StringComparison.Ordinal);
#else
        const bool isolateValidation = false;
#endif
        FileStream? instanceLock = null;
        MacOSInstanceActivationServer? activationServer = null;
        if (_qa is { } isolated)
        {
            // Distinct A/B QA profiles may run together; two instances sharing
            // the same device ID must not concurrently publish its snapshot.
            if (!MacOSSingleInstanceGuard.TryAcquire(out instanceLock, isolated.Configuration)) return;
        }
        else if (!isolateValidation)
        {
            if (!MacOSSingleInstanceGuard.TryAcquire(out instanceLock))
            {
                // Files passed on the command line belong to the running
                // instance, so forward them with the activation request.
                // Resolve relative paths here: the primary instance has its
                // own working directory and would otherwise drop them.
                var requestedFiles = args
                    .Select(ResolveExistingFileArgument)
                    .Where(path => path is not null)
                    .Select(path => path!)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                // The primary instance takes the lock a moment before it binds
                // the socket, so retry briefly before falling back.
                var activated = false;
                for (var attempt = 0; attempt < 20 && !activated; attempt++)
                {
                    activated = MacOSInstanceActivationServer.RequestActivate(requestedFiles);
                    if (!activated) Thread.Sleep(100);
                }
                if (!activated)
                    ActivateWithLaunchServices(requestedFiles);
                instanceLock?.Dispose();
                return;
            }
            activationServer = MacOSInstanceActivationServer.TryStart();
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            WriteCrashLog("StartupFailure", exception);
            StartupErrorReporter.Show(
                "Libzora 无法启动",
                exception is AppRootUnavailableException or AppRootConfigurationException
                    ? exception.Message
                    : $"启动时发生错误：{exception.Message}\n\n详细信息已写入 crash.log。");
        }
        finally
        {
            activationServer?.Dispose();
            instanceLock?.Dispose();
        }

        // Start the replacement only after releasing the instance lock, so it
        // can become the primary instance instead of activating this one.
        AppRestartRequest.LaunchIfRequested();
    }

    private sealed record QaLaunch(Guid Id, AppPaths Paths, string Configuration, string Cache, bool Product)
    {
        internal static QaLaunch? Resolve()
        {
#if DEBUG
            var legacy = Environment.GetEnvironmentVariable("LIBZORA_ENABLE_OFFICIAL_CLOUD_QA") == "1";
            var product = Environment.GetEnvironmentVariable("LIBZORA_ENABLE_OFFICIAL_CLOUD_PRODUCT_SANDBOX") == "1";
            if (!legacy && !product) return null;
            if (!AccountServerEndpoints.IsDesktopFixture)
                throw new InvalidOperationException("Legacy QA requires an explicit local fixture build.");
            if (legacy && product) throw new InvalidOperationException("Select only one isolated official cloud mode.");
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
            if (!Guid.TryParseExact(Environment.GetEnvironmentVariable("LIBZORA_OFFICIAL_CLOUD_QA_PROFILE"), "N", out var profile)
                || profile == Guid.Empty)
                throw new InvalidOperationException("A non-empty isolated QA profile UUID (N format) is required.");
            var parent = Path.Combine(Path.GetTempPath(), product
                ? "libzora-official-cloud-product-sandbox" : "libzora-official-cloud-qa");
            var root = Path.Combine(parent, profile.ToString("N"));
            var configuration = Path.Combine(root, "configuration");
            var cache = Path.Combine(root, "cache");
            foreach (var path in new[] { parent, root, configuration, cache })
            {
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                    || (File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                    throw new InvalidOperationException("The official cloud QA profile must be private and must not be a link.");
            }
            // Never reuse a Mac Keychain service from the standalone QA mode.
            var keychainId = product ? new Guid(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("official-cloud-product:" + profile.ToString("N"))).AsSpan(0, 16)) : profile;
            return new(keychainId, new AppPaths(root), configuration, cache, product);
#else
            if (Environment.GetEnvironmentVariable("LIBZORA_ENABLE_OFFICIAL_CLOUD_QA") == "1"
                || Environment.GetEnvironmentVariable("LIBZORA_ENABLE_OFFICIAL_CLOUD_PRODUCT_SANDBOX") == "1")
                throw new InvalidOperationException("Official cloud QA requires its Debug executable.");
            return null;
#endif
        }
    }

    private static string? ResolveExistingFileArgument(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument)) return null;
        try
        {
            var path = Path.GetFullPath(argument);
            return File.Exists(path) ? path : null;
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return null;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure(() => new Libzora.App(BuildServices()) { Name = "Libzora" })
            .UsePlatformDetect()
            // GPU rendering is the default on macOS: Metal, then OpenGL, then
            // software. LIBZORA_MACOS_RENDERER can force a backend explicitly
            // for troubleshooting.
            .With(new AvaloniaNativePlatformOptions
            {
                RenderingMode = ResolveRenderingModes()
            })
            .WithInterFont()
            .LogToTrace()
            // Activation requests from a second launch may arrive before the
            // UI thread exists; they wait for this signal before dispatching.
            .AfterSetup(_ => MacOSInstanceActivationServer.SignalUiReady());

    private static IReadOnlyList<AvaloniaNativeRenderingMode> ResolveRenderingModes()
    {
        switch (Environment.GetEnvironmentVariable("LIBZORA_MACOS_RENDERER")?.Trim().ToLowerInvariant())
        {
            case "metal":
                return [AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.Software];
            case "opengl" or "gl":
                return [AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software];
            case "software":
                return [AvaloniaNativeRenderingMode.Software];
        }

        return
        [
            AvaloniaNativeRenderingMode.Metal,
            AvaloniaNativeRenderingMode.OpenGl,
            AvaloniaNativeRenderingMode.Software
        ];
    }

    private static AppServices BuildServices()
    {
        if (_qa is { } qa)
            return new AppServices(
                SecretProtector: new MacOSSecretProtector(qa.Id),
                LocalFileChangeStamps: new Libzora.Platform.Common.LocalFileChangeStampSource(),
                CreateDeviceChangeNotifier: _ => null,
                Paths: qa.Paths,
                RootConfigurationDirectory: qa.Configuration,
                TtsCacheDirectory: Path.Combine(qa.Cache, "tts"),
                SyncProviders: SyncProviderRegistry.CreateDefault(),
                OfficialCloudQaCacheRoot: qa.Product ? null : qa.Cache,
                OfficialCloudCacheRoot: qa.Product ? qa.Cache : null,
                UseOfficialCloudSandbox: qa.Product);
        var configurationDirectory = MacOSAppData.PrepareConfigurationDirectory();
        var paths = new AppPaths(AppRootConfiguration.ResolveRoot(configurationDirectory, MacOSAppData.ResolveRoot()));
        var metadata = new BookMetadataService();
        var massStorage = new MassStorageKindleDeviceService(
            paths,
            metadata,
            eject: MacOSKindleEjector.EjectAsync);
        // Newer Kindles only expose MTP, which macOS cannot mount; libmtp
        // provides the same access path calibre uses on this platform.
        var mtp = new MtpKindleDeviceService(paths, metadata);
        // Read-aloud uses installed system voices plus any explicitly
        // downloaded offline voice packs; nothing leaves the device.
        var regionalPaths = AccountRegionPaths.ForRegion(paths, AccountRegionPaths.ReadActiveRegion(paths));
        var ttsEngine = new LocalTtsEngine(regionalPaths);
        var ttsPlayer = new MacOSTtsAudioPlayer();
        return new AppServices(
            SecretProtector: new MacOSSecretProtector(),
            LocalFileChangeStamps: new Libzora.Platform.Common.LocalFileChangeStampSource(),
            // IOKit USB notifications refresh the device list on plug/unplug.
            CreateDeviceChangeNotifier: _ =>
            {
                var notifier = new MacOSDeviceChangeNotifier();
                notifier.DeviceChanged += (_, _) => mtp.InvalidateDetectionCache();
                return notifier;
            },
            KindleDeviceService: new MacOSKindleDeviceService(massStorage, mtp),
            UpdateInstaller: new MacOSAppUpdateInstaller(paths.Root),
            TtsEngine: ttsEngine,
            TtsAudioPlayer: ttsPlayer,
            CreateTtsMediaControls: () => new MacOSTtsMediaControls(),
            Paths: paths,
            RootConfigurationDirectory: configurationDirectory,
            SyncProviders: AccountServerEndpoints.IsDesktopFixture ? SyncProviderRegistry.CreateDefault()
                : SyncProviderRegistry.CreateDefault().Register(new AppleCloudKitSyncProviderFactory()),
            McpProcessHost: new Libzora.Platform.Common.McpProcessHost(),
            AppleSignInProvider: new MacOSAppleSignInProvider(),
            OfficialCloudCacheRoot: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "Libzora", "OfficialCloud"));
    }

    /// <summary>
    /// Fallback when the activation socket is unreachable. LaunchServices
    /// forwards the files to the running instance as an open-documents event,
    /// so they are not lost.
    /// </summary>
    private static void ActivateWithLaunchServices(IReadOnlyList<string> files)
    {
        if (MacOSAppUpdateInstaller.BundlePath is not { } bundle) return;
        try
        {
            var info = new ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-a");
            info.ArgumentList.Add(bundle);
            foreach (var file in files) info.ArgumentList.Add(Path.GetFullPath(file));
            using var process = Process.Start(info);
        }
        catch
        {
            // Activation is best effort.
        }
    }

    private static void WriteCrashLog(string kind, Exception? exception)
    {
        SoftwareLog.ErrorWithoutMessage("app.unhandled.process", exception, ("kind", kind));
        var payload = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {kind}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}";
        var targets = new List<string>();
        // Never write inside Libzora.app: an extra file in the sealed
        // Contents/MacOS directory breaks the bundle's code signature. Loose
        // Debug executables keep the log next to the binary.
        try
        {
            if (!AppContext.BaseDirectory.Contains(".app/Contents/", StringComparison.Ordinal))
                targets.Add(Path.Combine(AppContext.BaseDirectory, "libzora-crash.log"));
        }
        catch
        {
        }
        try
        {
            var paths = _qa?.Paths ?? new AppPaths(AppRootConfiguration.ResolveRoot(
                MacOSAppData.PrepareConfigurationDirectory(),
                MacOSAppData.ResolveRoot()));
            targets.Add(Path.Combine(paths.Logs, "crash.log"));
        }
        catch
        {
        }

        foreach (var target in targets.Distinct(StringComparer.Ordinal))
        {
            try
            {
                var directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                File.AppendAllText(target, payload, new System.Text.UTF8Encoding(false));
            }
            catch
            {
                // Logging must never mask the original failure.
            }
        }
    }
}
