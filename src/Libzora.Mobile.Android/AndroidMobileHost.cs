using Android.Content;
using Libzora.ApplicationServices;
using Libzora.Infrastructure;
using Libzora.Mobile;

namespace Libzora.AndroidHead;

/// <summary>Chooses the Android implementations of the Core platform contracts.</summary>
internal static class AndroidMobileHost
{
    public static MobileServices Create(Context context)
    {
        var root = context.FilesDir?.AbsolutePath
            ?? throw new InvalidOperationException("Android did not provide a files directory.");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();

        var protector = new AndroidSecretProtector(Path.Combine(root, "keys"));
        return new MobileServices(
            paths,
            protector,
            new BookMetadataService(),
            // Calibre is an external process; conversion is unavailable on Android
            // until replaced by an in-process converter.
            new UnavailableBookFormatConverter(),
            new AndroidFileImportSource(),
            new AndroidSystemBars(),
            () => new AndroidTtsEngine(context, Path.Combine(Path.GetTempPath(), "libzora-tts-tmp")),
            () => new AndroidTtsAudioPlayer(),
            TtsCacheDirectory: Path.Combine(context.CacheDir!.AbsolutePath, "tts"),
            FishAudioSettings: new FishAudioSettingsStore(paths, protector));
    }
}
