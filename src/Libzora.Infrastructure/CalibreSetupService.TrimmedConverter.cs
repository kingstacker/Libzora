using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Libzora.Infrastructure;

/// <summary>
/// Downloads, verifies and installs the trimmed headless Calibre converter
/// archive into Libzora's managed per-user directory. Unavailable or invalid
/// packages never trigger a full Calibre download.
/// </summary>
public sealed partial class CalibreSetupService
{
    private const long MaximumTrimmedConverterDownloadBytes = 256L * 1024 * 1024;
    private const long MaximumTrimmedConverterExpandedBytes = 1024L * 1024 * 1024;
    private const int MaximumTrimmedConverterEntries = 20_000;

    internal static CalibreMirrorTarget? GetTrimmedConverterTarget(
        DesktopOperatingSystem operatingSystem,
        Architecture architecture) => (operatingSystem, architecture) switch
    {
        (DesktopOperatingSystem.Windows, Architecture.X64) => CalibreMirrorTarget.WindowsX64Converter,
        (DesktopOperatingSystem.MacOS, Architecture.Arm64) => CalibreMirrorTarget.MacOsArm64Converter,
        (DesktopOperatingSystem.MacOS, Architecture.X64) => CalibreMirrorTarget.MacOsX64Converter,
        (DesktopOperatingSystem.Linux, Architecture.X64) => CalibreMirrorTarget.LinuxX64Converter,
        (DesktopOperatingSystem.Linux, Architecture.Arm64) => CalibreMirrorTarget.LinuxArm64Converter,
        _ => null
    };

    internal async Task<CalibreSetupResult?> TryInstallTrimmedConverterAsync(
        CalibreMirrorTarget target,
        DesktopOperatingSystem operatingSystem,
        string workDirectory,
        string managedInstallRoot,
        bool verifyMacOsCodeSignature,
        IProgress<CalibreSetupProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var mirrorTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        mirrorTimeout.CancelAfter(TimeSpan.FromMinutes(10));
        var mirrorToken = mirrorTimeout.Token;
        CalibreMirrorFile? file;
        Uri uri;
        try
        {
            progress?.Report(new CalibreSetupProgress("正在检查精简版 Calibre 转换器…"));
            using var response = await _httpClient.GetAsync(MirrorManifestUri, mirrorToken);
            response.EnsureSuccessStatusCode();
            EnsureTrustedDownloadUri(response.RequestMessage?.RequestUri ?? MirrorManifestUri);
            await using var manifestStream = await response.Content.ReadAsStreamAsync(mirrorToken);
            var manifest = await JsonSerializer.DeserializeAsync<CalibreMirrorManifest>(manifestStream, cancellationToken: mirrorToken);
            file = manifest?.SelectFile(target);
            if (file is null || file.Size > MaximumTrimmedConverterDownloadBytes)
                return null;
            uri = file.GetDownloadUri();
            EnsureTrustedDownloadUri(uri);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
            or JsonException or InvalidDataException or IOException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            return null;
        }

        var archiveName = Path.GetFileName(file.Name ?? "calibre-converter.tar.xz");
        var archivePath = Path.Combine(workDirectory, archiveName);
        var extractDirectory = Path.Combine(workDirectory, "extracted");
        Directory.CreateDirectory(extractDirectory);

        try
        {
            progress?.Report(new CalibreSetupProgress("正在下载精简版 Calibre 转换器…"));
            await DownloadAsync(uri, archivePath, MaximumTrimmedConverterDownloadBytes, progress, mirrorToken);
            await using (var stream = File.OpenRead(archivePath))
            {
                if (stream.Length != file.Size)
                    throw new InvalidDataException("精简版转换器文件大小校验失败。");
                var hash = await SHA256.HashDataAsync(stream, mirrorToken);
                if (!Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("精简版转换器 SHA256 校验失败。");
            }
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(new CalibreSetupProgress("正在解压并验证转换器…"));
            await ExtractTrimmedArchiveSafelyAsync(archivePath, extractDirectory, cancellationToken);

            var stagedExecutable = LocateExtractedConverterExecutable(extractDirectory, operatingSystem)
                ?? throw new InvalidDataException("精简版转换器包中未找到 ebook-convert。");

            if (operatingSystem == DesktopOperatingSystem.MacOS)
            {
                var stagedApp = FindEnclosingMacAppBundle(stagedExecutable)
                    ?? throw new InvalidDataException("macOS 精简版转换器缺少 .app 包结构。");
                if (verifyMacOsCodeSignature)
                {
                    var signature = await RunCommandAsync(
                        "/usr/bin/codesign",
                        ["--verify", "--deep", "--strict", stagedApp],
                        cancellationToken);
                    if (signature.ExitCode != 0)
                        throw new InvalidOperationException($"精简版转换器签名校验失败：{signature.Detail}");
                }

                Directory.CreateDirectory(managedInstallRoot);
                var destinationApp = Path.Combine(managedInstallRoot, "calibre-converter.app");
                await ReplaceMacApplicationAsync(stagedApp, destinationApp, cancellationToken);
                var installedExecutable = Path.Combine(destinationApp, "Contents", "MacOS", "ebook-convert");
                if (!File.Exists(installedExecutable))
                    throw new InvalidOperationException("安装后的精简版转换器缺少 ebook-convert。");
                return new CalibreSetupResult(installedExecutable, "已安装精简版 Calibre 转换器。");
            }

            var stagedRoot = Path.GetDirectoryName(stagedExecutable)
                ?? throw new InvalidDataException("精简版转换器目录结构无效。");
            ReplaceManagedDirectory(stagedRoot, managedInstallRoot);
            var finalExecutable = Path.Combine(
                managedInstallRoot,
                CalibreExecutableLocator.ToolName("ebook-convert", operatingSystem));
            if (!File.Exists(finalExecutable))
                throw new InvalidOperationException("安装后的精简版转换器缺少 ebook-convert。");
            return new CalibreSetupResult(finalExecutable, "已安装精简版 Calibre 转换器。");
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
            or InvalidDataException or IOException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            // Report an unavailable trimmed package to the caller; do not
            // silently substitute a much larger full installer.
            return null;
        }
    }

    internal static async Task ExtractTrimmedArchiveSafelyAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ExtractZipSafely(archivePath, destinationDirectory, cancellationToken);
            return;
        }

        if (archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".txz", StringComparison.OrdinalIgnoreCase))
        {
            var tarExecutable = OperatingSystem.IsWindows() ? "tar.exe" : "/usr/bin/tar";
            var listing = await RunCommandAsync(tarExecutable, ["-tf", archivePath], cancellationToken);
            if (listing.ExitCode != 0)
                throw new InvalidDataException($"无法读取转换器归档清单：{listing.Detail}");

            ValidateTarListing(listing.Output);

            var extract = await RunCommandAsync(
                tarExecutable,
                ["-xf", archivePath, "-C", destinationDirectory],
                cancellationToken);
            if (extract.ExitCode != 0)
                throw new InvalidDataException($"无法解压转换器归档：{extract.Detail}");

            ValidateExtractedDirectoryContainment(destinationDirectory);
            return;
        }

        throw new InvalidDataException("不支持的转换器压缩包格式。");
    }

    internal static void ExtractZipSafely(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count is 0 or > MaximumTrimmedConverterEntries)
            throw new InvalidDataException("转换器压缩包条目数量异常。");

        long totalExpanded = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedName = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalizedName)) continue;
            ValidateRelativeArchivePath(normalizedName);

            var targetPath = Path.GetFullPath(Path.Combine(destinationDirectory, normalizedName));
            if (!targetPath.StartsWith(root, comparison))
                throw new InvalidDataException($"转换器压缩包包含越界路径：{entry.FullName}");

            if (normalizedName.EndsWith('/'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.Length < 0 || totalExpanded + entry.Length > MaximumTrimmedConverterExpandedBytes)
                throw new InvalidDataException("转换器压缩包解压体积超出安全限制。");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var source = entry.Open();
            using var destination = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            while (true)
            {
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                totalExpanded += read;
                if (totalExpanded > MaximumTrimmedConverterExpandedBytes)
                    throw new InvalidDataException("转换器压缩包解压体积超出安全限制。");
                destination.Write(buffer, 0, read);
            }
        }
    }

    internal static void ValidateTarListing(string listingOutput)
    {
        var entries = listingOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length is 0 or > MaximumTrimmedConverterEntries)
            throw new InvalidDataException("转换器归档条目数量异常。");

        foreach (var rawEntry in entries)
            ValidateRelativeArchivePath(rawEntry.Replace('\\', '/'));
    }

    private static void ValidateRelativeArchivePath(string normalizedPath)
    {
        if (normalizedPath.StartsWith('/')
            || normalizedPath.StartsWith("~/", StringComparison.Ordinal)
            || normalizedPath.Contains('\0')
            || (normalizedPath.Length >= 2 && normalizedPath[1] == ':'))
        {
            throw new InvalidDataException($"转换器归档包含绝对路径：{normalizedPath}");
        }

        foreach (var segment in normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
                throw new InvalidDataException($"转换器归档包含路径穿越：{normalizedPath}");
        }
    }

    internal static void ValidateExtractedDirectoryContainment(string rootDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long totalBytes = 0;

        // Walk directories explicitly without following symlinks so internal
        // macOS framework/bundle symlinks are neither double-counted nor
        // followed into cycles, while every symlink target is still verified
        // to stay contained within rootDirectory.
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(rootDirectory);

        while (pendingDirectories.Count > 0)
        {
            var currentDirectory = pendingDirectories.Pop();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(currentDirectory))
            {
                var attributes = File.GetAttributes(entryPath);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                FileSystemInfo info = isDirectory ? new DirectoryInfo(entryPath) : new FileInfo(entryPath);
                if (info.LinkTarget is not null)
                {
                    var target = Path.IsPathRooted(info.LinkTarget)
                        ? Path.GetFullPath(info.LinkTarget)
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(entryPath)!, info.LinkTarget));
                    if (!target.StartsWith(fullRoot, comparison)
                        && !string.Equals(target + Path.DirectorySeparatorChar, fullRoot, comparison))
                    {
                        throw new InvalidDataException($"转换器归档包含越界符号链接：{entryPath}");
                    }
                    continue;
                }

                if (isDirectory)
                {
                    pendingDirectories.Push(entryPath);
                }
                else if (info is FileInfo fileInfo)
                {
                    totalBytes += fileInfo.Length;
                    if (totalBytes > MaximumTrimmedConverterExpandedBytes)
                        throw new InvalidDataException("转换器归档解压体积超出安全限制。");
                }
            }
        }
    }

    private static string? LocateExtractedConverterExecutable(
        string extractDirectory,
        DesktopOperatingSystem operatingSystem)
    {
        var executableName = CalibreExecutableLocator.ToolName("ebook-convert", operatingSystem);
        var matches = new List<string>();
        var pending = new Stack<string>();
        pending.Push(extractDirectory);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entryPath);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                FileSystemInfo info = isDirectory ? new DirectoryInfo(entryPath) : new FileInfo(entryPath);
                if (info.LinkTarget is not null) continue;
                if (isDirectory)
                {
                    pending.Push(entryPath);
                }
                else if (Path.GetFileName(entryPath).Equals(executableName, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(entryPath);
                }
            }
        }

        return matches.OrderBy(path => path.Length).FirstOrDefault();
    }

    private static string? FindEnclosingMacAppBundle(string executablePath)
    {
        var current = Path.GetDirectoryName(executablePath);
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (current.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return current;
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    private static void ReplaceManagedDirectory(string stagedDirectory, string destinationDirectory)
    {
        if (Directory.Exists(destinationDirectory) && new DirectoryInfo(destinationDirectory).LinkTarget is not null)
            throw new InvalidOperationException("目标转换器目录是符号链接，已拒绝自动覆盖。");

        var parent = Path.GetDirectoryName(destinationDirectory);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var backupDirectory = destinationDirectory + ".libzora-backup-" + Guid.NewGuid().ToString("N");
        var hasBackup = false;
        try
        {
            if (Directory.Exists(destinationDirectory))
            {
                Directory.Move(destinationDirectory, backupDirectory);
                hasBackup = true;
            }

            CopyDirectoryPreservingLinks(stagedDirectory, destinationDirectory);
            if (hasBackup)
            {
                TryDeleteDirectory(backupDirectory);
                hasBackup = false;
            }
        }
        catch
        {
            TryDeleteDirectory(destinationDirectory);
            if (hasBackup && Directory.Exists(backupDirectory))
                Directory.Move(backupDirectory, destinationDirectory);
            throw;
        }
    }

    private static void CopyDirectoryPreservingLinks(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDirectory))
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(destinationDirectory, name);
            var info = Directory.Exists(entry) ? (FileSystemInfo)new DirectoryInfo(entry) : new FileInfo(entry);
            if (info.LinkTarget is not null)
            {
                if (Directory.Exists(entry))
                    Directory.CreateSymbolicLink(target, info.LinkTarget);
                else
                    File.CreateSymbolicLink(target, info.LinkTarget);
                continue;
            }

            if (Directory.Exists(entry))
            {
                CopyDirectoryPreservingLinks(entry, target);
            }
            else
            {
                File.Copy(entry, target, overwrite: true);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(target, File.GetUnixFileMode(entry));
            }
        }
    }
}
