using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record CalibreSetupProgress(string Message, long BytesReceived = 0, long? TotalBytes = null)
{
    public double? Percentage => TotalBytes is > 0
        ? Math.Clamp(BytesReceived * 100d / TotalBytes.Value, 0, 100)
        : null;
}

public sealed record CalibreSetupResult(string ExecutablePath, string Message);

/// <summary>
/// Installs the pinned desktop converter. Only an explicit opt-in can fetch
/// a missing archive; KFX Input always comes from the local application.
/// </summary>
public sealed partial class CalibreSetupService : IDisposable
{
    private const long MaximumPluginDownloadBytes = 64L * 1024 * 1024;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    public CalibreSetupService(HttpMessageHandler? handler = null, string? proxyAddress = null)
    {
        handler ??= CreateDownloadHandler(proxyAddress);
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Libzora", "1.0"));
    }

    internal static HttpClientHandler CreateDownloadHandler(string? proxyAddress)
    {
        var proxy = TranslationProxy.NormalizeAddress(proxyAddress);
        // A blank setting means the system proxy, not a direct connection.
        var handler = proxy.Length == 0 ? new HttpClientHandler() : TranslationProxy.CreateHandler(proxy);
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        handler.AutomaticDecompression = DecompressionMethods.None;
        return handler;
    }

    public string? LocateCalibre(string? userPath = null)
    {
        var operatingSystem = CalibreExecutableLocator.CurrentOperatingSystem();
        return CalibreExecutableLocator.Locate(
            AppContext.BaseDirectory,
            userPath,
            Environment.GetEnvironmentVariable("PATH") ?? Environment.GetEnvironmentVariable("Path"),
            operatingSystem,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    }

    public async Task<CalibreSetupResult> InstallCalibreAsync(
        IProgress<CalibreSetupProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool allowDownload = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var bundle = FindBundledConverterDirectory(AppContext.BaseDirectory)
            ?? throw new InvalidOperationException(allowDownload ? InvalidManifestMessage : MissingConverterMessage);
        var managedRoot = CalibreExecutableLocator.GetManagedConverterDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            ?? throw new InvalidOperationException("无法确定转换器安装目录。");
        return await InstallBundledConverterAsync(bundle, managedRoot,
            CalibreExecutableLocator.CurrentOperatingSystem(), RuntimeInformation.ProcessArchitecture,
            verifyMacOsSignature: true, progress, cancellationToken, allowDownload);
    }

    internal static string MissingConverterMessage =>
        UiText.Get("未找到 Calibre 转换器。请在设置中安装转换器或指定 ebook-convert 路径后重试。");

    private static string InvalidManifestMessage => UiText.Get("Calibre 转换器清单无效，请重新安装 Libzora。");
    private static string VerificationFailedMessage => UiText.Get("Calibre 转换器校验失败，请重试。");

    private static Uri GetReleaseAssetUri(string? releaseTag, CalibreMirrorFile file)
    {
        // SelectFile has already matched the entire file name to the local
        // Calibre version and process RID. The tag identifies the component release, not the desktop app.
        if (releaseTag is not { Length: <= 64 }
            || !Regex.IsMatch(releaseTag, @"\Av[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z"))
            throw new InvalidDataException(InvalidManifestMessage);
        return new Uri($"https://github.com/kingstacker/Libzora-components/releases/download/{releaseTag}/{file.Name}");
    }

    private async Task DownloadConverterAsync(
        Uri github, string version, CalibreMirrorFile file, string destination,
        IProgress<CalibreSetupProgress>? progress, CancellationToken cancellationToken)
    {
        // Use the final, locally pinned asset hash, never the pre-signing macOS build input.
        var mirror = new Uri($"https://dl.libzora.org/calibre/{version}/{file.Sha256!.ToLowerInvariant()}/{file.Name}");
        try
        {
            await FetchConverterAsync(mirror, destination, file.Size, progress, cancellationToken).ConfigureAwait(false);
            await VerifyConverterArchiveAsync(destination, file, progress, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested
            && error is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            // The attempt owns this file under a new, private work directory. Never append to it.
            File.Delete(destination);
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await FetchConverterAsync(github, destination, file.Size, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new InvalidOperationException(
                UiText.Get("Calibre 转换器下载失败，请检查网络和代理设置后重试。"), exception);
        }
        await VerifyConverterArchiveAsync(destination, file, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task FetchConverterAsync(
        Uri uri, string destination, long expectedSize,
        IProgress<CalibreSetupProgress>? progress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var mirror = uri.IdnHost == "dl.libzora.org";
        var message = UiText.Get("正在下载 Calibre 转换器…");
        progress?.Report(new CalibreSetupProgress(message, 0, expectedSize));
        for (var redirects = 0; ; redirects++)
        {
            token.ThrowIfCancellationRequested();
            // A stale edge or disconnected route must not delay fallback for the entire transfer timeout.
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, idle.Token)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } actual && actual != uri)
                throw new InvalidDataException(VerificationFailedMessage);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                // Follow only GitHub's HTTPS release asset CDN, never a different
                // repository, another GitHub service, or an arbitrary Location.
                if (mirror || redirects >= 3 || response.Headers.Location is not { IsAbsoluteUri: true } next
                    || next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort
                    || next.UserInfo.Length != 0 || next.Fragment.Length != 0
                    || next.IdnHost is not ("release-assets.githubusercontent.com"
                        or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                    throw new InvalidDataException(VerificationFailedMessage);
                uri = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0
                || response.Content.Headers.ContentLength is { } length && length != expectedSize)
                throw new InvalidDataException(VerificationFailedMessage);

            idle.CancelAfter(TimeSpan.FromSeconds(30));
            await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[81920];
            long received = 0;
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                var count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (count == 0) break;
                received += count;
                if (received > expectedSize) throw new InvalidDataException(VerificationFailedMessage);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                progress?.Report(new CalibreSetupProgress(message, received, expectedSize));
            }
            if (received != expectedSize) throw new InvalidDataException(VerificationFailedMessage);
            return;
        }
    }

    public async Task<bool> IsKfxInputInstalledAsync(
        string? calibrePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var ebookConvert = LocateCalibre(calibrePath);
        if (string.IsNullOrWhiteSpace(ebookConvert)) return false;

        var calibreDirectory = Path.GetDirectoryName(ebookConvert);
        if (string.IsNullOrWhiteSpace(calibreDirectory)) return false;
        var customizer = Path.Combine(
            calibreDirectory,
            CalibreExecutableLocator.ToolName("calibre-customize", CalibreExecutableLocator.CurrentOperatingSystem()));
        if (!File.Exists(customizer)) return false;

        var listed = await RunCommandAsync(
            customizer,
            ["--list-plugins"],
            cancellationToken,
            calibreConfigurationDirectory: GetSetupCalibreConfigurationDirectory());
        return IsKfxInputListed(listed.ExitCode, listed.Output, listed.Error);
    }

    public async Task<string> InstallKfxInputAsync(
        string? calibrePath,
        IProgress<CalibreSetupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var ebookConvert = LocateCalibre(calibrePath)
            ?? throw new InvalidOperationException("未找到 Calibre。请先安装 Calibre，或指定 ebook-convert 路径。");
        var calibreDirectory = Path.GetDirectoryName(ebookConvert)
            ?? throw new InvalidOperationException("Calibre 路径无效。");
        var customizer = Path.Combine(
            calibreDirectory,
            CalibreExecutableLocator.ToolName("calibre-customize", CalibreExecutableLocator.CurrentOperatingSystem()));
        if (!File.Exists(customizer))
            throw new InvalidOperationException($"Calibre 安装中缺少 {Path.GetFileName(customizer)}。");

        var workDirectory = CreateWorkDirectory();
        try
        {
            var pluginPath = LocateBundledKfxInputPackage(AppContext.BaseDirectory)
                ?? throw new InvalidOperationException("安装包缺少 KFX Input 插件，请重新安装 Libzora。");
            ValidateKfxPluginPackage(pluginPath);

            progress?.Report(new CalibreSetupProgress("正在安装 KFX Input…"));
            var install = await RunCommandAsync(
                customizer,
                ["--add-plugin", pluginPath],
                cancellationToken,
                calibreConfigurationDirectory: GetSetupCalibreConfigurationDirectory());
            if (install.ExitCode != 0)
                throw new InvalidOperationException($"KFX Input 安装失败：{install.Detail}");

            var listed = await RunCommandAsync(
                customizer,
                ["--list-plugins"],
                cancellationToken,
                calibreConfigurationDirectory: GetSetupCalibreConfigurationDirectory());
            if (!IsKfxInputListed(listed.ExitCode, listed.Output, listed.Error))
                throw new InvalidOperationException("KFX Input 安装完成，但 Calibre 未能识别该插件。");

            progress?.Report(new CalibreSetupProgress("KFX Input 已安装。"));
            return ebookConvert;
        }
        finally
        {
            TryDeleteDirectory(workDirectory);
        }
    }

    internal static void ValidateKfxPluginPackage(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count is 0 or > 2000)
            throw new InvalidDataException("KFX Input 插件包结构无效。");
        var importMarker = archive.Entries.FirstOrDefault(entry =>
            entry.FullName.EndsWith("plugin-import-name-kfx_input.txt", StringComparison.OrdinalIgnoreCase));
        var pluginDirectory = importMarker is null
            ? string.Empty
            : importMarker.FullName[..Math.Max(0, importMarker.FullName.LastIndexOf('/') + 1)];
        var initializerPath = $"{pluginDirectory}__init__.py";
        var initializer = archive.Entries.FirstOrDefault(entry =>
            entry.FullName.Equals(initializerPath, StringComparison.OrdinalIgnoreCase));
        if (importMarker is null || initializer is null || initializer.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("下载内容不是有效的 KFX Input 插件包。");
        using var reader = new StreamReader(initializer.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var content = reader.ReadToEnd();
        if (!content.Contains("KFX Input", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载的插件包未声明 KFX Input。");
    }

    internal static bool IsKfxInputListed(int exitCode, string? output, string? error)
    {
        if (exitCode != 0) return false;
        return string.Concat(output, Environment.NewLine, error)
            .Contains("KFX Input", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<CommandResult> RunCommandAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string? calibreConfigurationDirectory = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(calibreConfigurationDirectory))
            startInfo.Environment["CALIBRE_CONFIG_DIRECTORY"] = Path.GetFullPath(calibreConfigurationDirectory);
        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"无法启动 {executable}。");
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch
            {
                TryKill(process);
                throw;
            }
            return new CommandResult(process.ExitCode, await outputTask, await errorTask);
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException($"系统无法启动 {executable}。", exception);
        }
    }

    private static string CreateWorkDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "Libzora", "setup", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _httpClient.Dispose();
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error)
    {
        public string Detail
        {
            get
            {
                var value = string.IsNullOrWhiteSpace(Error) ? Output : Error;
                value = value.Trim();
                return value.Length == 0 ? $"退出码 {ExitCode}" : value.Length <= 1000 ? value : value[^1000..];
            }
        }
    }
}
