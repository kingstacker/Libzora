using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class BundledCalibreConverterTests
{
    [Fact]
    public async Task InstallsOfflineAndReusesImmutableHashDirectory()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var bundle = CreateBundle(root);
            var managed = Path.Combine(root, "managed");
            var requests = 0;
            using var setup = new CalibreSetupService(new NoNetworkHandler(() => requests++));
            Assert.True(CalibreSetupService.HasBundledConverterArchive(root, DesktopOperatingSystem.Windows, Architecture.X64));
            var first = await setup.InstallBundledConverterAsync(bundle, managed,
                DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None, allowDownload: true);
            Assert.Equal("fake-converter", await File.ReadAllTextAsync(first.ExecutablePath));
            var modified = File.GetLastWriteTimeUtc(first.ExecutablePath);
            var second = await setup.InstallBundledConverterAsync(bundle, managed,
                DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None);
            Assert.Equal(first.ExecutablePath, second.ExecutablePath);
            Assert.Equal(modified, File.GetLastWriteTimeUtc(first.ExecutablePath));
            Assert.Equal(0, requests);
            Assert.DoesNotContain(Directory.EnumerateDirectories(managed), path => path.Contains(".staging-"));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task RejectsCorruptedArchiveBeforeCreatingInstallation()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var bundle = CreateBundle(root);
            var archive = Directory.GetFiles(bundle, "calibre-converter-*.zip").Single();
            var bytes = await File.ReadAllBytesAsync(archive);
            bytes[0] ^= 1;
            await File.WriteAllBytesAsync(archive, bytes);
            using var setup = new CalibreSetupService(new NoNetworkHandler(() => { }));
            var managed = Path.Combine(root, "managed");
            await Assert.ThrowsAsync<InvalidDataException>(() => setup.InstallBundledConverterAsync(
                bundle, managed, DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None));
            Assert.False(Directory.Exists(managed));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ConcurrentPreparationsPublishOneCompleteInstallation()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var bundle = CreateBundle(root);
            var managed = Path.Combine(root, "managed");
            using var first = new CalibreSetupService(new NoNetworkHandler(() => { }));
            using var second = new CalibreSetupService(new NoNetworkHandler(() => { }));
            var results = await Task.WhenAll(
                first.InstallBundledConverterAsync(bundle, managed, DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None),
                second.InstallBundledConverterAsync(bundle, managed, DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None));
            Assert.Equal(results[0].ExecutablePath, results[1].ExecutablePath);
            Assert.Single(Directory.GetDirectories(managed));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public void FindsMacOsResourcesFromBothSingleAndUniversalPayloads()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var bundle = Path.Combine(root, "Contents", "Resources", "CalibreConverter");
            Directory.CreateDirectory(bundle);
            File.WriteAllText(Path.Combine(bundle, "manifest.json"), "{}");
            Assert.Equal(bundle, CalibreSetupService.FindBundledConverterDirectory(Path.Combine(root, "Contents", "MacOS")));
            Assert.Equal(bundle, CalibreSetupService.FindBundledConverterDirectory(Path.Combine(root, "Contents", "MacOS", "arm64")));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public void ValidatesLocalKfxPluginWithoutDownloads()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var bundle = CreateBundle(root);
            var plugin = CalibreSetupService.LocateBundledKfxInputPackage(root);
            Assert.Equal(Path.Combine(bundle, "kfx-input-bundled.zip"), plugin);
            File.AppendAllText(plugin!, "tampered");
            Assert.Throws<InvalidDataException>(() => CalibreSetupService.LocateBundledKfxInputPackage(root));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PublicInstallCannotFetchAManifestOrFallbackInstaller()
    {
        // The test runner is deliberately not a packaged desktop app.
        Assert.Null(CalibreSetupService.FindBundledConverterDirectory(AppContext.BaseDirectory));
        var requests = 0;
        using var setup = new CalibreSetupService(new NoNetworkHandler(() => requests++));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallCalibreAsync());
        Assert.Equal(CalibreSetupService.MissingConverterMessage, error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallCalibreAsync(allowDownload: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.InstallCalibreAsync(
            cancellationToken: new CancellationToken(canceled: true), allowDownload: true));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task ManifestOnlyBundleSkipsStartupAndDefaultInstallButStillHasVerifiedKfx()
    {
        using var bundle = new SlimBundle();
        var requests = 0;
        using var setup = new CalibreSetupService(new NoNetworkHandler(() => requests++));
        Assert.False(CalibreSetupService.HasBundledConverterArchive(
            bundle.Root, DesktopOperatingSystem.Windows, Architecture.X64));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallBundledConverterAsync(
            bundle.Directory, bundle.Managed, DesktopOperatingSystem.Windows, Architecture.X64,
            false, null, CancellationToken.None));
        Assert.Equal(CalibreSetupService.MissingConverterMessage, error.Message);
        Assert.False(Directory.Exists(bundle.Managed));
        var plugin = CalibreSetupService.LocateBundledKfxInputPackage(bundle.Root);
        Assert.Equal(Path.Combine(bundle.Directory, "kfx-input-bundled.zip"), plugin);
        File.AppendAllText(plugin!, "tampered");
        Assert.Throws<InvalidDataException>(() => CalibreSetupService.LocateBundledKfxInputPackage(bundle.Root));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task SlimUpgradeIgnoresStaleArchiveAndRecoversOnlyWithConsent()
    {
        using var bundle = new SlimBundle();
        var stale = Path.Combine(bundle.Directory, ArchiveName);
        File.WriteAllText(stale, "old damaged archive");
        var requests = 0;
        using var setup = new CalibreSetupService(new StubHandler(request =>
        {
            Assert.Equal("dl.libzora.org", request.RequestUri!.Host);
            requests++;
            return Bytes(bundle.Payload);
        }));
        Assert.False(CalibreSetupService.HasBundledConverterArchive(
            bundle.Root, DesktopOperatingSystem.Windows, Architecture.X64));
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.InstallBundledConverterAsync(
            bundle.Directory, bundle.Managed, DesktopOperatingSystem.Windows, Architecture.X64,
            false, null, CancellationToken.None));
        Assert.Equal(0, requests);
        var installed = await bundle.DownloadAsync(setup);
        Assert.Equal("fake-converter", File.ReadAllText(installed.ExecutablePath));
        Assert.Equal(installed, await bundle.DownloadAsync(setup));
        Assert.Equal(1, requests);
        Assert.Equal("old damaged archive", File.ReadAllText(stale));
    }

    [Theory]
    [InlineData("v1.1.11", false)]
    [InlineData("v1.1.11", true)]
    [InlineData("v1.1.11-dev.1", true)]
    [InlineData("v9.21.0-r2", true)]
    public async Task ExplicitInstallFetchesOnlyPinnedAssetAndReusesInstallation(string tag, bool redirect)
    {
        using var bundle = new SlimBundle();
        bundle.Manifest["releaseTag"] = tag;
        bundle.Save();
        var requests = new List<Uri>();
        var progress = new List<CalibreSetupProgress>();
        const string cdn = "https://release-assets.githubusercontent.com/github-production-release-asset/123/abc?sig=stub";
        using var setup = new CalibreSetupService(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            requests.Add(request.RequestUri!);
            if (redirect && requests.Count == 1) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return redirect && requests.Count == 2 ? Redirect(cdn) : Bytes(bundle.Payload);
        }));
        var first = await bundle.DownloadAsync(setup, new TestHelpers.InlineProgress<CalibreSetupProgress>(progress.Add));
        var hash = Convert.ToHexString(SHA256.HashData(bundle.Payload)).ToLowerInvariant();
        Assert.Equal(Path.Combine(bundle.Managed, hash, "ebook-convert.exe"), first.ExecutablePath);
        Assert.Equal("fake-converter", await File.ReadAllTextAsync(first.ExecutablePath));
        Assert.True(File.Exists(Path.Combine(bundle.Managed, hash, "calibre-customize.exe")));
        Assert.False(File.Exists(Path.Combine(bundle.Directory, ArchiveName)));
        Assert.Contains(progress, entry => entry.BytesReceived == bundle.Payload.Length && entry.TotalBytes == bundle.Payload.Length);
        Assert.Equal(first, await bundle.DownloadAsync(setup));
        Assert.Equal(first, await setup.InstallBundledConverterAsync(bundle.Directory, bundle.Managed,
            DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None));
        Assert.Equal(first.ExecutablePath, CalibreSetupService.LocateInstalledBundledConverter(
            bundle.Root, bundle.LocalData, DesktopOperatingSystem.Windows, Architecture.X64));
        Assert.Equal(redirect ? 3 : 1, requests.Count);
        Assert.Equal($"https://dl.libzora.org/calibre/9.21.0/{hash}/{ArchiveName}", requests[0].AbsoluteUri);
        if (redirect)
        {
            Assert.Equal($"https://github.com/kingstacker/Libzora-components/releases/download/{tag}/{ArchiveName}", requests[1].AbsoluteUri);
            Assert.Equal(cdn, requests[2].AbsoluteUri);
        }
        Assert.Single(Directory.GetDirectories(bundle.Managed));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("offline")]
    [InlineData("http503")]
    [InlineData("http403")]
    [InlineData("redirect")]
    [InlineData("truncated")]
    [InlineData("hash")]
    public async Task MirrorFailureRetriesOnlyThePinnedGitHubRelease(string failure)
    {
        using var bundle = new SlimBundle();
        var urls = new List<Uri>();
        var hash = Convert.ToHexString(SHA256.HashData(bundle.Payload)).ToLowerInvariant();
        using var setup = new CalibreSetupService(new StubHandler(request =>
        {
            urls.Add(request.RequestUri!);
            if (urls.Count > 1) return Bytes(bundle.Payload);
            var corrupt = bundle.Payload.ToArray();
            corrupt[0] ^= 1;
            return failure switch
            {
                "timeout" => throw new TaskCanceledException(),
                "offline" => throw new HttpRequestException(),
                "http503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                "http403" => new HttpResponseMessage(HttpStatusCode.Forbidden),
                "redirect" => Redirect("https://release-assets.githubusercontent.com/not-a-trusted-mirror-redirect"),
                "truncated" => Bytes(bundle.Payload[..^1]),
                _ => Bytes(corrupt)
            };
        }));
        var result = await bundle.DownloadAsync(setup);
        Assert.Equal("fake-converter", await File.ReadAllTextAsync(result.ExecutablePath));
        Assert.Equal(2, urls.Count);
        Assert.Equal($"https://dl.libzora.org/calibre/9.21.0/{hash}/{ArchiveName}", urls[0].AbsoluteUri);
        Assert.Equal($"https://github.com/kingstacker/Libzora-components/releases/download/v1.1.11/{ArchiveName}", urls[1].AbsoluteUri);
    }

    [Theory]
    [InlineData("linux-x64", Architecture.X64)]
    [InlineData("linux-arm64", Architecture.Arm64)]
    [InlineData("osx-x64", Architecture.X64)]
    [InlineData("osx-arm64", Architecture.Arm64)]
    public async Task UnixInstallUsesProcessRidAndRejectsUnsignedMacApplication(string rid, Architecture architecture)
    {
        var mac = rid.StartsWith("osx-", StringComparison.Ordinal);
        if (OperatingSystem.IsWindows() || (mac && !OperatingSystem.IsMacOS())) return;
        using var bundle = new SlimBundle();
        using var data = new MemoryStream();
        using (var compressed = new GZipStream(data, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(compressed))
        {
            var path = mac ? "calibre-converter.app/Contents/MacOS/ebook-convert" : "calibre-converter/ebook-convert";
            using var content = new MemoryStream("stub"u8.ToArray());
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = content });
        }
        var payload = data.ToArray();
        var name = $"calibre-converter-9.21.0-{rid}.tar.gz";
        var files = bundle.Manifest["files"]!.AsArray();
        files[0]!["name"] = name;
        if (mac)
        {
            // A universal app also ships metadata for the other architecture.
            var other = files[0]!.DeepClone();
            var otherArch = architecture == Architecture.Arm64 ? "x64" : "arm64";
            other["name"] = $"calibre-converter-9.21.0-osx-{otherArch}.tar.gz";
            files.Add(other);
        }
        bundle.Pin(payload);
        using var setup = new CalibreSetupService(new StubHandler(request =>
        {
            var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            Assert.Equal($"https://dl.libzora.org/calibre/9.21.0/{digest}/{name}", request.RequestUri!.AbsoluteUri);
            return Bytes(payload);
        }));
        var install = setup.InstallBundledConverterAsync(bundle.Directory, bundle.Managed,
            mac ? DesktopOperatingSystem.MacOS : DesktopOperatingSystem.Linux, architecture,
            verifyMacOsSignature: true, null, CancellationToken.None, allowDownload: true);
        if (mac)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => install);
            Assert.Contains("签名", error.Message);
            Assert.Empty(Directory.EnumerateDirectories(bundle.Managed));
        }
        else
        {
            var result = await install;
            Assert.Equal("stub", await File.ReadAllTextAsync(result.ExecutablePath));
        }
    }

    [Theory]
    [InlineData("missingTag")]
    [InlineData("invalidTag")]
    [InlineData("tagQuery")]
    [InlineData("tagTraversal")]
    [InlineData("wrongVersion")]
    [InlineData("wrongRid")]
    [InlineData("traversal")]
    [InlineData("escapedSeparator")]
    [InlineData("fileQuery")]
    [InlineData("duplicate")]
    [InlineData("invalidHash")]
    [InlineData("zero")]
    [InlineData("oversize")]
    [InlineData("nullEntry")]
    [InlineData("brokenJson")]
    public async Task InvalidLocalMetadataNeverTriggersNetwork(string scenario)
    {
        using var bundle = new SlimBundle();
        var file = bundle.Manifest["files"]![0]!;
        switch (scenario)
        {
            case "missingTag": bundle.Manifest.Remove("releaseTag"); break;
            case "invalidTag": bundle.Manifest["releaseTag"] = "latest"; break;
            case "tagQuery": bundle.Manifest["releaseTag"] = "v1.1.11?other=1"; break;
            case "tagTraversal": bundle.Manifest["releaseTag"] = "v1.1.11/../v1.1.9"; break;
            case "wrongVersion": bundle.Manifest["version"] = "9.22.0"; break;
            case "wrongRid": file["name"] = "calibre-converter-9.21.0-linux-arm64.tar.xz"; break;
            case "traversal": file["name"] = "calibre-converter-../data-win-x64.zip"; break;
            case "escapedSeparator": file["name"] = "calibre-converter-9.21.0%2Ftest-win-x64.zip"; break;
            case "fileQuery": file["name"] = "calibre-converter-9.21.0?x=-win-x64.zip"; break;
            case "duplicate": bundle.Manifest["files"]!.AsArray().Add(file.DeepClone()); break;
            case "invalidHash": file["sha256"] = new string('x', 64); break;
            case "zero": file["size"] = 0; break;
            case "oversize": file["size"] = 256L * 1024 * 1024 + 1; break;
            case "nullEntry": bundle.Manifest["files"]![0] = null; break;
        }
        bundle.Save();
        if (scenario == "brokenJson") File.WriteAllText(Path.Combine(bundle.Directory, "manifest.json"), "{");
        var requests = 0;
        using var setup = new CalibreSetupService(new NoNetworkHandler(() => requests++));
        await Assert.ThrowsAsync<InvalidDataException>(() => bundle.DownloadAsync(setup));
        Assert.Equal(0, requests);
        Assert.False(Directory.Exists(bundle.Managed));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/asset")]
    [InlineData("https://release-assets.githubusercontent.com.evil.test/asset")]
    [InlineData("https://raw.githubusercontent.com/file")]
    [InlineData("https://github.com/other/repo/releases/download/v1.1.11/file")]
    [InlineData("https://user@release-assets.githubusercontent.com/asset")]
    [InlineData("https://release-assets.githubusercontent.com:8443/asset")]
    [InlineData("/other")]
    [InlineData("https://127.0.0.1/asset")]
    [InlineData("https://objects.githubusercontent.com/loop")]
    public async Task RejectsUnsafeRedirectBeforeFollowingAndBoundsLoops(string location)
    {
        using var bundle = new SlimBundle();
        var requests = 0;
        using var setup = new CalibreSetupService(new StubHandler(_ =>
        {
            requests++;
            return Redirect(location);
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => bundle.DownloadAsync(setup));
        Assert.Equal(location.EndsWith("/loop", StringComparison.Ordinal) ? 5 : 2, requests);
        Assert.Empty(Directory.EnumerateDirectories(bundle.Managed));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("declaredLength")]
    [InlineData("partial")]
    [InlineData("zipSlip")]
    [InlineData("missingExecutable")]
    [InlineData("http404")]
    [InlineData("offline")]
    [InlineData("timeout")]
    public async Task FailedDownloadsNeverReplacePreviousInstallationOrUseOtherSources(string scenario)
    {
        using var bundle = new SlimBundle();
        var previous = Path.Combine(bundle.Managed, new string('a', 64), "ebook-convert.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
        File.WriteAllText(previous, "previous");
        var payload = bundle.Payload.ToArray();
        if (scenario == "hash") payload[0] ^= 1;
        if (scenario == "short") payload = payload[..^1];
        if (scenario == "long") payload = [.. payload, 1];
        if (scenario is "zipSlip" or "missingExecutable")
        {
            using var data = new MemoryStream();
            using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
                TestHelpers.AddZipEntry(zip, scenario == "zipSlip" ? "../escape.txt" : "other.txt", "bad");
            payload = data.ToArray();
            bundle.Pin(payload);
        }
        var requests = 0;
        using var setup = new CalibreSetupService(new StubHandler(_ =>
        {
            requests++;
            if (scenario == "http404") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (scenario == "offline") throw new HttpRequestException("offline");
            if (scenario == "timeout") throw new TaskCanceledException("timeout");
            var response = Bytes(payload);
            if (scenario == "partial") response.StatusCode = HttpStatusCode.PartialContent;
            if (scenario == "declaredLength") response.Content.Headers.ContentLength = payload.Length + 1;
            if (scenario is "short" or "long") response.Content.Headers.ContentLength = null;
            return response;
        }));
        if (scenario is "http404" or "offline" or "timeout")
            await Assert.ThrowsAsync<InvalidOperationException>(() => bundle.DownloadAsync(setup));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => bundle.DownloadAsync(setup));
        // A matching digest followed by an extraction failure must not retry either host.
        Assert.Equal(scenario is "zipSlip" or "missingExecutable" ? 1 : 2, requests);
        Assert.Equal("previous", File.ReadAllText(previous));
        Assert.Single(Directory.GetDirectories(bundle.Managed));
    }

    [Fact]
    public async Task CancellationReleasesLeaseAndAllowsRetry()
    {
        using var bundle = new SlimBundle();
        using var cancellation = new CancellationTokenSource();
        var requests = 0;
        using var setup = new CalibreSetupService(new StubHandler(_ =>
        {
            requests++;
            return Bytes(bundle.Payload);
        }));
        var cancel = new TestHelpers.InlineProgress<CalibreSetupProgress>(value =>
        {
            if (value.BytesReceived > 0) cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bundle.DownloadAsync(setup, cancel, cancellation.Token));
        Assert.Empty(Directory.EnumerateDirectories(bundle.Managed));
        Assert.Equal(1, requests);
        var result = await bundle.DownloadAsync(setup);
        Assert.True(File.Exists(result.ExecutablePath));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ConcurrentRequestsShareASingleDownload()
    {
        using var bundle = new SlimBundle();
        var requests = 0;
        using var setup = new CalibreSetupService(new StubHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return Bytes(bundle.Payload);
        }));
        var results = await Task.WhenAll(bundle.DownloadAsync(setup), bundle.DownloadAsync(setup));
        Assert.Equal(results[0], results[1]);
        Assert.Equal(1, requests);
        Assert.Single(Directory.GetDirectories(bundle.Managed));
    }

    private const string ArchiveName = "calibre-converter-9.21.0-win-x64.zip";

    private sealed class SlimBundle : IDisposable
    {
        public string Root { get; } = TestHelpers.CreateTempDirectory();
        public string Directory { get; }
        public string LocalData => Path.Combine(Root, "local");
        public string Managed => CalibreExecutableLocator.GetManagedConverterDirectory(LocalData)!;
        public byte[] Payload { get; }
        public JsonObject Manifest { get; }

        public SlimBundle()
        {
            Directory = CreateBundle(Root);
            var archive = Path.Combine(Directory, ArchiveName);
            Payload = File.ReadAllBytes(archive);
            File.Delete(archive);
            Manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, "manifest.json")))!.AsObject();
            Manifest["releaseTag"] = "v1.1.11";
            Manifest["files"]![0]!["url"] = "https://untrusted.test/not-used";
            Save();
        }

        public void Save() => File.WriteAllText(Path.Combine(Directory, "manifest.json"), Manifest.ToJsonString());

        public void Pin(byte[] payload)
        {
            var file = Manifest["files"]![0]!;
            file["size"] = payload.Length;
            file["sha256"] = Convert.ToHexString(SHA256.HashData(payload));
            Save();
        }

        public Task<CalibreSetupResult> DownloadAsync(CalibreSetupService setup,
            IProgress<CalibreSetupProgress>? progress = null, CancellationToken token = default) =>
            setup.InstallBundledConverterAsync(Directory, Managed, DesktopOperatingSystem.Windows,
                Architecture.X64, false, progress, token, allowDownload: true);

        public void Dispose() => TestHelpers.TryDelete(Root);
    }

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) }
    };

    private static HttpResponseMessage Bytes(byte[] payload) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(payload)
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(factory(request));
        }
    }

    private static string CreateBundle(string root)
    {
        var bundle = Path.Combine(root, "CalibreConverter");
        Directory.CreateDirectory(bundle);
        var converter = Path.Combine(bundle, "calibre-converter-9.21.0-win-x64.zip");
        using (var zip = ZipFile.Open(converter, ZipArchiveMode.Create))
        {
            TestHelpers.AddZipEntry(zip, "calibre-converter/ebook-convert.exe", "fake-converter");
            TestHelpers.AddZipEntry(zip, "calibre-converter/calibre-customize.exe", "fake-customize");
        }
        var plugin = Path.Combine(bundle, "kfx-input-bundled.zip");
        using (var zip = ZipFile.Open(plugin, ZipArchiveMode.Create))
        {
            TestHelpers.AddZipEntry(zip, "plugin-import-name-kfx_input.txt", "kfx_input");
            TestHelpers.AddZipEntry(zip, "__init__.py", "name = 'KFX Input'");
        }
        var files = new[] { converter, plugin }.Select(path => new
        {
            name = Path.GetFileName(path), size = new FileInfo(path).Length,
            sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()
        });
        File.WriteAllText(Path.Combine(bundle, "manifest.json"), JsonSerializer.Serialize(new { version = "9.21.0", files }));
        return bundle;
    }

    private sealed class NoNetworkHandler(Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            onRequest();
            throw new InvalidOperationException("Offline converter preparation must never access HTTP.");
        }
    }
}
