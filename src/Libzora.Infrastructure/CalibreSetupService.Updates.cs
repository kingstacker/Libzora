using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class CalibreSetupService
{
    internal const string ComponentFeed = "https://raw.githubusercontent.com/kingstacker/Libzora-components/main/calibre-manifest.json";
    private const string ComponentReceipt = ".libzora-component.json";
    private const int FeedLimit = 32 * 1024;
    private const string VersionPattern = @"\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z";
    private static readonly Lazy<string> UpdateKey = new(() =>
    {
        using var stream = typeof(CalibreSetupService).Assembly.GetManifestResourceStream("Libzora.CalibreUpdatePublicKey")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    internal sealed record ConverterUpdate(string Version, int Revision, string Tag, string Minimum,
        CalibreMirrorFile File, byte[] Receipt)
    {
        public string Label => $"{Version}-r{Revision}";
        public bool IsNewerThan(string version, int revision)
        {
            var order = UpdateService.CompareVersions(Version, version);
            return order > 0 || (order == 0 && Revision > revision);
        }
    }

    private static int RevisionFor(string version, string tag)
    {
        if (version == "9.21.0" && tag == "v1.1.11-dev.1") return 1;
        var match = Regex.Match(tag, $@"\Av{Regex.Escape(version)}-r([1-9][0-9]{{0,5}})\z");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    internal static ConverterUpdate VerifyFeed(byte[] receipt, DesktopOperatingSystem os, Architecture arch,
        string? testPublicKey = null)
    {
        if (receipt.Length is 0 or > FeedLimit) throw new InvalidDataException(VerificationFailedMessage);
        try
        {
            using var outer = JsonDocument.Parse(receipt);
            var payload = outer.RootElement.GetProperty("payload").GetBytesFromBase64();
            var signature = outer.RootElement.GetProperty("signature").GetBytesFromBase64();
            using var key = ECDsa.Create();
            key.ImportFromPem(testPublicKey ?? UpdateKey.Value);
            if (!key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new InvalidDataException(VerificationFailedMessage);
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var version = root.GetProperty("version").GetString()!;
            var tag = root.GetProperty("releaseTag").GetString()!;
            var revision = root.GetProperty("revision").GetInt32();
            var minimum = root.GetProperty("minimumLibzora").GetString()!;
            if (root.GetProperty("schema").GetInt32() != 1 || root.GetProperty("component").GetString() != "libzora-calibre"
                || !Regex.IsMatch(version, VersionPattern) || !Regex.IsMatch(minimum, VersionPattern)
                || revision <= 0 || revision != RevisionFor(version, tag))
                throw new InvalidDataException(VerificationFailedMessage);

            var files = new Dictionary<string, CalibreMirrorFile>(StringComparer.Ordinal);
            foreach (var entry in root.GetProperty("files").EnumerateArray())
            {
                var name = entry.GetProperty("name").GetString()!;
                var size = entry.GetProperty("size").GetInt64();
                var sha = entry.GetProperty("sha256").GetString()!;
                if (size is <= 0 or > MaximumTrimmedConverterDownloadBytes || !Regex.IsMatch(sha, @"\A[0-9a-f]{64}\z")
                    || !files.TryAdd(name, new CalibreMirrorFile { Name = name, Size = size, Sha256 = sha }))
                    throw new InvalidDataException(VerificationFailedMessage);
            }
            // Names and origins are derived locally. Signed data cannot select a URL or extraction format.
            string Name(string rid) => $"calibre-converter-{version}-{rid}." + (rid == "win-x64" ? "zip" : "tar.xz");
            string[] rids = ["win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"];
            if (files.Count != rids.Length || rids.Any(rid => !files.ContainsKey(Name(rid))))
                throw new InvalidDataException(VerificationFailedMessage);
            var target = GetTrimmedConverterTarget(os, arch) ?? throw new PlatformNotSupportedException();
            var manifest = new CalibreMirrorManifest { Version = version, Files = files.Values.ToArray() };
            return new ConverterUpdate(version, revision, tag, minimum,
                manifest.SelectFile(target) ?? throw new InvalidDataException(VerificationFailedMessage), receipt);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException
            or ArgumentException or FormatException or CryptographicException)
        {
            throw new InvalidDataException(VerificationFailedMessage, e);
        }
    }

    internal async Task<ConverterUpdate> FetchUpdateAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await _httpClient.GetAsync(ComponentFeed, HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.Headers.Location is not null
            || response.RequestMessage?.RequestUri is { } actual && actual.AbsoluteUri != ComponentFeed
            || response.Content.Headers.ContentLength > FeedLimit || response.Content.Headers.ContentEncoding.Count != 0)
            throw new InvalidDataException(VerificationFailedMessage);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        byte[] bytes = new byte[FeedLimit + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
        return VerifyFeed(bytes[..count], CalibreExecutableLocator.CurrentOperatingSystem(), RuntimeInformation.ProcessArchitecture);
    }

    private static string ManagedRoot() => CalibreExecutableLocator.GetManagedConverterDirectory(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) ?? throw new InvalidOperationException(InvalidManifestMessage);

    internal static bool IsManagedConverter(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return false;
        var os = CalibreExecutableLocator.CurrentOperatingSystem();
        var root = ManagedRoot();
        var hash = Path.GetRelativePath(root, executable).Split(Path.DirectorySeparatorChar)[0];
        return Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z") &&
            string.Equals(Path.GetFullPath(executable), InstalledExecutable(Path.Combine(root, hash), os),
                os == DesktopOperatingSystem.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    internal static string? BundledFallback() => LocateInstalledBundledConverter(AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), CalibreExecutableLocator.CurrentOperatingSystem(),
        RuntimeInformation.ProcessArchitecture);

    internal static bool NeedsUpdate(ConverterUpdate update, string executable, string appVersion)
    {
        if (UpdateService.CompareVersions(appVersion, update.Minimum) < 0)
            throw new InvalidOperationException(UiText.Get("此转换器需要 Libzora {0} 或更高版本。", update.Minimum));
        var os = CalibreExecutableLocator.CurrentOperatingSystem();
        var arch = RuntimeInformation.ProcessArchitecture;
        var bundle = FindBundledConverterDirectory(AppContext.BaseDirectory) ?? throw new InvalidDataException(InvalidManifestMessage);
        var (baseline, version, tag) = ReadBundledConverterFile(bundle, os, arch);
        var revision = RevisionFor(version, tag ?? "");
        if (revision == 0 || !IsManagedConverter(executable)) throw new InvalidDataException(InvalidManifestMessage);
        var hash = Path.GetRelativePath(ManagedRoot(), executable).Split(Path.DirectorySeparatorChar)[0];
        if (hash == update.File.Sha256) return false;
        if (hash != baseline.Sha256)
        {
            var path = Path.Combine(ManagedRoot(), hash, ComponentReceipt);
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > FeedLimit)
                throw new InvalidDataException(VerificationFailedMessage);
            var installed = VerifyFeed(File.ReadAllBytes(path), os, arch);
            if (installed.File.Sha256 != hash) throw new InvalidDataException(VerificationFailedMessage);
            if (!update.IsNewerThan(installed.Version, installed.Revision)) return false;
        }
        return update.IsNewerThan(version, revision) || (update.Version == version && update.Revision == revision
            && update.File.Sha256 == baseline.Sha256);
    }

    internal async Task<string> InstallUpdateAsync(ConverterUpdate offered, string current, string appVersion,
        IProgress<CalibreSetupProgress> progress, CancellationToken token)
    {
        var os = CalibreExecutableLocator.CurrentOperatingSystem();
        var update = VerifyFeed(offered.Receipt.ToArray(), os, RuntimeInformation.ProcessArchitecture);
        if (offered.Label != update.Label || !NeedsUpdate(update, current, appVersion))
            throw new InvalidDataException(VerificationFailedMessage);
        var result = await InstallPinnedAsync(AppContext.BaseDirectory, ManagedRoot(), os, true,
            update.File, update.Version, update.Tag, progress, token, true, update.Receipt).ConfigureAwait(false);
        using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
        check.CancelAfter(TimeSpan.FromSeconds(20));
        var probe = await RunCommandAsync(result.ExecutablePath, ["--version"], check.Token,
            GetSetupCalibreConfigurationDirectory()).ConfigureAwait(false);
        if (probe.ExitCode != 0 || !Regex.IsMatch(probe.Output, $@"(?<![0-9.]){Regex.Escape(update.Version)}(?![0-9.])"))
            throw new InvalidDataException(VerificationFailedMessage);
        return result.ExecutablePath;
    }
}
