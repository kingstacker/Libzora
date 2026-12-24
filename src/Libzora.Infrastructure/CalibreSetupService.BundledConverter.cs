using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Libzora.Infrastructure;

public sealed partial class CalibreSetupService
{
    internal static string? FindBundledConverterDirectory(string applicationDirectory)
    {
        // macOS puts compressed data in Resources, never in the signed code tree.
        var candidates = new[]
        {
            Path.Combine(applicationDirectory, "CalibreConverter"),
            Path.Combine(applicationDirectory, "..", "Resources", "CalibreConverter"),
            Path.Combine(applicationDirectory, "..", "..", "Resources", "CalibreConverter")
        };
        return candidates.Select(Path.GetFullPath)
            .FirstOrDefault(path => File.Exists(Path.Combine(path, "manifest.json")));
    }

    internal static CalibreMirrorFile ReadBundledConverterFile(
        string bundleDirectory, DesktopOperatingSystem operatingSystem, Architecture architecture)
    {
        var target = GetTrimmedConverterTarget(operatingSystem, architecture)
            ?? throw new PlatformNotSupportedException("当前架构没有随包转换器。");
        var manifest = JsonSerializer.Deserialize<CalibreMirrorManifest>(
            File.ReadAllText(Path.Combine(bundleDirectory, "manifest.json")));
        var file = manifest?.SelectFile(target)
            ?? throw new InvalidDataException("安装包缺少当前架构的精简转换器。");
        if (file.Size is <= 0 or > MaximumTrimmedConverterDownloadBytes
            || string.IsNullOrWhiteSpace(file.Name) || Path.GetFileName(file.Name) != file.Name
            || file.Name.Contains('\\') || file.Name.Contains('/')
            || file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("随包转换器清单无效。");
        return file;
    }

    internal static string? LocateBundledKfxInputPackage(string applicationDirectory)
    {
        var directory = FindBundledConverterDirectory(applicationDirectory);
        if (directory is null) return null;
        var manifest = JsonSerializer.Deserialize<CalibreMirrorManifest>(
            File.ReadAllText(Path.Combine(directory, "manifest.json")));
        var file = manifest?.SelectFile(CalibreMirrorTarget.KfxInputPlugin);
        if (file?.Name is not { } name || Path.GetFileName(name) != name || name.Contains('\\')
            || file.Size is <= 0 or > MaximumPluginDownloadBytes || file.Sha256 is not { Length: 64 }
            || !file.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("随包 KFX Input 清单无效。");
        var path = Path.Combine(directory, name);
        using var stream = File.OpenRead(path);
        if (stream.Length != file.Size || !Convert.ToHexString(SHA256.HashData(stream))
                .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("随包 KFX Input 校验失败。");
        ValidateKfxPluginPackage(path);
        return path;
    }

    private static string BundledInstallDirectory(string managedRoot, CalibreMirrorFile file) =>
        Path.Combine(managedRoot, file.Sha256!.ToLowerInvariant());

    internal static string? LocateInstalledBundledConverter(
        string applicationDirectory, string? localApplicationData,
        DesktopOperatingSystem operatingSystem, Architecture architecture)
    {
        var bundleDirectory = FindBundledConverterDirectory(applicationDirectory);
        var managedRoot = CalibreExecutableLocator.GetManagedConverterDirectory(localApplicationData);
        if (bundleDirectory is null || managedRoot is null) return null;
        try
        {
            var file = ReadBundledConverterFile(bundleDirectory, operatingSystem, architecture);
            var root = BundledInstallDirectory(managedRoot, file);
            var executable = operatingSystem == DesktopOperatingSystem.MacOS
                ? Path.Combine(root, "calibre-converter.app", "Contents", "MacOS", "ebook-convert")
                : Path.Combine(root, CalibreExecutableLocator.ToolName("ebook-convert", operatingSystem));
            return File.Exists(executable) ? executable : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException
            or PlatformNotSupportedException)
        {
            return null;
        }
    }

    internal async Task<CalibreSetupResult> InstallBundledConverterAsync(
        string bundleDirectory, string managedRoot, DesktopOperatingSystem operatingSystem,
        Architecture architecture, bool verifyMacOsSignature,
        IProgress<CalibreSetupProgress>? progress, CancellationToken cancellationToken)
    {
        var file = ReadBundledConverterFile(bundleDirectory, operatingSystem, architecture);
        var archivePath = Path.Combine(bundleDirectory, file.Name!);
        progress?.Report(new CalibreSetupProgress("正在验证随包转换器…"));
        await using (var stream = File.OpenRead(archivePath))
        {
            if (stream.Length != file.Size)
                throw new InvalidDataException("随包转换器大小校验失败。");
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            if (!Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("随包转换器 SHA256 校验失败。");
        }

        Directory.CreateDirectory(managedRoot);
        // A hash-specific immutable installation survives app upgrades and does
        // not replace a converter that another app/MCP process is still using.
        var destination = BundledInstallDirectory(managedRoot, file);
        var executable = operatingSystem == DesktopOperatingSystem.MacOS
            ? Path.Combine(destination, "calibre-converter.app", "Contents", "MacOS", "ebook-convert")
            : Path.Combine(destination, CalibreExecutableLocator.ToolName("ebook-convert", operatingSystem));
        await using var lease = await AcquireBundleInstallLeaseAsync(managedRoot, cancellationToken);
        if (File.Exists(executable))
            return new CalibreSetupResult(executable, "随包转换器已就绪。");

        var work = CreateWorkDirectory();
        var staging = destination + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            var extraction = Path.Combine(work, "extracted");
            progress?.Report(new CalibreSetupProgress("正在解压随包转换器…"));
            await ExtractTrimmedArchiveSafelyAsync(archivePath, extraction, cancellationToken);
            var stagedExecutable = LocateExtractedConverterExecutable(extraction, operatingSystem)
                ?? throw new InvalidDataException("随包转换器缺少 ebook-convert。");
            if (operatingSystem == DesktopOperatingSystem.MacOS)
            {
                var app = FindEnclosingMacAppBundle(stagedExecutable)
                    ?? throw new InvalidDataException("随包转换器缺少 macOS 应用结构。");
                if (verifyMacOsSignature)
                {
                    var signature = await RunCommandAsync("/usr/bin/codesign",
                        ["--verify", "--deep", "--strict", app], cancellationToken);
                    if (signature.ExitCode != 0)
                        throw new InvalidDataException($"随包转换器签名校验失败：{signature.Detail}");
                }
                Directory.CreateDirectory(staging);
                var copy = await RunCommandAsync("/usr/bin/ditto",
                    [app, Path.Combine(staging, "calibre-converter.app")], cancellationToken);
                if (copy.ExitCode != 0) throw new IOException($"无法安装随包转换器：{copy.Detail}");
            }
            else
            {
                CopyDirectoryPreservingLinks(Path.GetDirectoryName(stagedExecutable)!, staging);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(destination))
                throw new IOException("转换器安装目录不完整，请移除该损坏目录后重试。");
            Directory.Move(staging, destination);
            if (!File.Exists(executable)) throw new InvalidDataException("安装后的转换器不完整。");
            progress?.Report(new CalibreSetupProgress("随包转换器已就绪。", file.Size, file.Size));
            return new CalibreSetupResult(executable, "随包转换器已就绪。");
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

    /// <summary>Installer command and portable first-launch preparation; no UI, account or network access.</summary>
    public static bool PrepareBundledConverterForStartup(string[] arguments)
    {
        var installerCommand = arguments.Contains("--install-bundled-converter", StringComparer.Ordinal);
        if (!installerCommand && FindBundledConverterDirectory(AppContext.BaseDirectory) is null) return false;
        try
        {
            using var setup = new CalibreSetupService();
            var executable = LocateInstalledBundledConverter(AppContext.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                CalibreExecutableLocator.CurrentOperatingSystem(), RuntimeInformation.ProcessArchitecture);
            executable ??= setup.InstallCalibreAsync().GetAwaiter().GetResult().ExecutablePath;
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
