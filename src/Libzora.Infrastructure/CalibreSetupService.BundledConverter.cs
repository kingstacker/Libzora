using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class CalibreSetupService
{
    internal static string? FindBundledConverterDirectory(string applicationDirectory)
    {
        // The only parent-directory layout is Contents/MacOS[/<arch>] in
        // a macOS app. Never search unrelated directories above a portable app.
        var app = new DirectoryInfo(applicationDirectory);
        var mac = app.Name == "MacOS" ? app : app.Parent;
        var directory = mac is { Name: "MacOS", Parent.Name: "Contents" }
            ? Path.Combine(mac.Parent.FullName, "Resources", "CalibreConverter")
            : Path.Combine(app.FullName, "CalibreConverter");
        return File.Exists(Path.Combine(directory, "manifest.json")) ? directory : null;
    }

    private static CalibreMirrorManifest ReadBundledManifest(string directory)
    {
        var path = Path.Combine(directory, "manifest.json");
        if (new DirectoryInfo(directory).LinkTarget is not null || new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException(InvalidManifestMessage);
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 64 * 1024) throw new InvalidDataException(InvalidManifestMessage);
        try
        {
            return JsonSerializer.Deserialize<CalibreMirrorManifest>(input)
                ?? throw new InvalidDataException(InvalidManifestMessage);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(InvalidManifestMessage, exception);
        }
    }

    private static (CalibreMirrorFile File, string Version, string? ReleaseTag) ReadBundledConverterFile(
        string bundleDirectory, DesktopOperatingSystem operatingSystem, Architecture architecture)
    {
        var target = GetTrimmedConverterTarget(operatingSystem, architecture)
            ?? throw new PlatformNotSupportedException("当前架构没有随包转换器。");
        var manifest = ReadBundledManifest(bundleDirectory);
        var file = manifest.SelectFile(target);
        if (file is null || file.Size is <= 0 or > MaximumTrimmedConverterDownloadBytes
            || file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException(InvalidManifestMessage);
        return (file, manifest.Version!, manifest.ReleaseTag);
    }

    internal static string? LocateBundledKfxInputPackage(string applicationDirectory)
    {
        var directory = FindBundledConverterDirectory(applicationDirectory);
        if (directory is null) return null;
        var file = ReadBundledManifest(directory).SelectFile(CalibreMirrorTarget.KfxInputPlugin);
        if (file?.Name is not { } name
            || file.Size is <= 0 or > MaximumPluginDownloadBytes || file.Sha256 is not { Length: 64 }
            || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("随包 KFX Input 清单无效。");
        var path = Path.Combine(directory, name);
        if (new FileInfo(path).LinkTarget is not null) throw new InvalidDataException(InvalidManifestMessage);
        using var stream = File.OpenRead(path);
        if (stream.Length != file.Size || !Convert.ToHexString(SHA256.HashData(stream))
                .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("随包 KFX Input 校验失败。");
        ValidateKfxPluginPackage(path);
        return path;
    }

    private static string BundledInstallDirectory(string managedRoot, CalibreMirrorFile file) =>
        Path.Combine(managedRoot, file.Sha256!.ToLowerInvariant());

    private static string InstalledExecutable(string root, DesktopOperatingSystem operatingSystem) =>
        operatingSystem == DesktopOperatingSystem.MacOS
            ? Path.Combine(root, "calibre-converter.app", "Contents", "MacOS", "ebook-convert")
            : Path.Combine(root, CalibreExecutableLocator.ToolName("ebook-convert", operatingSystem));

    internal static string? LocateInstalledBundledConverter(
        string applicationDirectory, string? localApplicationData,
        DesktopOperatingSystem operatingSystem, Architecture architecture)
    {
        var bundleDirectory = FindBundledConverterDirectory(applicationDirectory);
        var managedRoot = CalibreExecutableLocator.GetManagedConverterDirectory(localApplicationData);
        if (bundleDirectory is null || managedRoot is null) return null;
        try
        {
            var (file, _, _) = ReadBundledConverterFile(bundleDirectory, operatingSystem, architecture);
            var executable = InstalledExecutable(BundledInstallDirectory(managedRoot, file), operatingSystem);
            return File.Exists(executable) ? executable : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static async Task VerifyConverterArchiveAsync(
        string path, CalibreMirrorFile file, IProgress<CalibreSetupProgress>? progress, CancellationToken token)
    {
        progress?.Report(new CalibreSetupProgress(UiText.Get("正在验证 Calibre 转换器…")));
        if (new FileInfo(path).LinkTarget is not null) throw new InvalidDataException(InvalidManifestMessage);
        await using var stream = File.OpenRead(path);
        if (stream.Length != file.Size) throw new InvalidDataException(VerificationFailedMessage);
        var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        if (!Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(VerificationFailedMessage);
    }

    internal async Task<CalibreSetupResult> InstallBundledConverterAsync(
        string bundleDirectory, string managedRoot, DesktopOperatingSystem operatingSystem,
        Architecture architecture, bool verifyMacOsSignature,
        IProgress<CalibreSetupProgress>? progress, CancellationToken cancellationToken, bool allowDownload = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (file, version, releaseTag) = ReadBundledConverterFile(bundleDirectory, operatingSystem, architecture);
        return await InstallPinnedAsync(bundleDirectory, managedRoot, operatingSystem, verifyMacOsSignature,
            file, version, releaseTag, progress, cancellationToken, allowDownload).ConfigureAwait(false);
    }

    private async Task<CalibreSetupResult> InstallPinnedAsync(
        string bundleDirectory, string managedRoot, DesktopOperatingSystem operatingSystem, bool verifyMacOsSignature,
        CalibreMirrorFile file, string version, string? releaseTag, IProgress<CalibreSetupProgress>? progress,
        CancellationToken cancellationToken, bool allowDownload, byte[]? signedReceipt = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = BundledInstallDirectory(managedRoot, file);
        var executable = InstalledExecutable(destination, operatingSystem);
        var result = new CalibreSetupResult(executable, UiText.Get("Calibre 转换器已就绪。"));
        if (File.Exists(executable)) return result;

        var archivePath = Path.Combine(bundleDirectory, file.Name!);
        Uri? download = null;
        // An in-place upgrade may leave a previous installer's archive beside a
        // slim manifest. Only legacy bundles actually ship an offline archive.
        if (releaseTag is null && File.Exists(archivePath))
            await VerifyConverterArchiveAsync(archivePath, file, progress, cancellationToken).ConfigureAwait(false);
        else if (allowDownload)
            download = GetReleaseAssetUri(releaseTag, file);
        else
            throw new InvalidOperationException(MissingConverterMessage);

        // Take the lease before requesting any bytes. Another app instance may
        // already be installing this hash; never replace a live converter.
        Directory.CreateDirectory(managedRoot);
        await using var lease = await AcquireBundleInstallLeaseAsync(managedRoot, cancellationToken).ConfigureAwait(false);
        if (File.Exists(executable)) return result;
        if (Directory.Exists(destination))
            throw new IOException("转换器安装目录不完整，请移除该损坏目录后重试。");

        var work = CreateWorkDirectory();
        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            if (download is not null)
            {
                archivePath = Path.Combine(work, file.Name!);
                await DownloadConverterAsync(download, version, file, archivePath, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var extraction = Path.Combine(work, "extracted");
            progress?.Report(new CalibreSetupProgress(UiText.Get("正在解压 Calibre 转换器…")));
            await ExtractTrimmedArchiveSafelyAsync(archivePath, extraction, cancellationToken);
            var stagedExecutable = LocateExtractedConverterExecutable(extraction, operatingSystem)
                ?? throw new InvalidDataException("随包转换器缺少 ebook-convert。");
            if (operatingSystem == DesktopOperatingSystem.MacOS)
            {
                var app = FindEnclosingMacAppBundle(stagedExecutable)
                    ?? throw new InvalidDataException("随包转换器缺少 macOS 应用结构。");
                if (verifyMacOsSignature || download is not null)
                {
                    var signature = await RunCommandAsync("/usr/bin/codesign",
                        ["--verify", "--deep", "--strict", app], cancellationToken);
                    if (signature.ExitCode != 0)
                        throw new InvalidDataException(UiText.Get("Calibre 转换器签名校验失败：{0}", signature.Detail));
                }
                Directory.CreateDirectory(staging);
                var copy = await RunCommandAsync("/usr/bin/ditto",
                    [app, Path.Combine(staging, "calibre-converter.app")], cancellationToken);
                if (copy.ExitCode != 0) throw new IOException($"无法安装随包转换器：{copy.Detail}");
            }
            else
            {
                CopyDirectoryPreservingLinks(Path.GetDirectoryName(stagedExecutable)!, staging, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(InstalledExecutable(staging, operatingSystem)))
                throw new InvalidDataException(VerificationFailedMessage);
            // Copying a subtree can change where relative links resolve.
            if (operatingSystem != DesktopOperatingSystem.Windows)
                ValidateExtractedDirectoryContainment(staging, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (signedReceipt is not null)
            {
                var receipt = Path.Combine(staging, ComponentReceipt);
                await using var output = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await output.WriteAsync(signedReceipt, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            progress?.Report(new CalibreSetupProgress(result.Message, file.Size, file.Size));
            return result;
        }
        finally
        {
            TryDeleteDirectory(staging);
            TryDeleteDirectory(work);
        }
    }

    private static async Task<FileStream> AcquireBundleInstallLeaseAsync(string managedRoot, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(Path.Combine(managedRoot, ".install.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 1200)
            {
                await Task.Delay(100, token);
            }
        }
    }

    private static string? GetSetupCalibreConfigurationDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("LIBZORA_CALIBRE_CONFIG_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        return FindBundledConverterDirectory(AppContext.BaseDirectory) is null ? null
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Libzora", "CalibreConfig");
    }

    internal static bool HasBundledConverterArchive(
        string applicationDirectory, DesktopOperatingSystem operatingSystem, Architecture architecture)
    {
        var directory = FindBundledConverterDirectory(applicationDirectory);
        if (directory is null) return false;
        var (file, _, releaseTag) = ReadBundledConverterFile(directory, operatingSystem, architecture);
        return releaseTag is null && File.Exists(Path.Combine(directory, file.Name!));
    }

    /// <summary>Installer command and portable first-launch preparation; no UI, account or network access.</summary>
    public static bool PrepareBundledConverterForStartup(string[] arguments)
    {
        var installerCommand = arguments.Contains("--install-bundled-converter", StringComparer.Ordinal);
        try
        {
            // A manifest-only installation is complete as shipped. Do not
            // install anything, run a customizer, or fail the installer.
            if (!HasBundledConverterArchive(AppContext.BaseDirectory,
                    CalibreExecutableLocator.CurrentOperatingSystem(), RuntimeInformation.ProcessArchitecture))
                return installerCommand;
            using var setup = new CalibreSetupService();
            var executable = setup.InstallCalibreAsync().GetAwaiter().GetResult().ExecutablePath;
            if (!setup.IsKfxInputInstalledAsync(executable).GetAwaiter().GetResult())
                setup.InstallKfxInputAsync(executable).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            if (installerCommand)
            {
                Console.Error.WriteLine(exception.Message);
                Environment.ExitCode = 1;
            }
            // Portable startup remains usable for reading if extraction fails;
            // conversion/settings retries expose the exact error to the user.
        }
        return installerCommand;
    }
}
