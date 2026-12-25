using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class CalibreSetupServiceTests
{
    [Theory]
    [InlineData("success", 0)]
    [InlineData("success", 1)]
    [InlineData("success", 2)]
    [InlineData("hash", 0)]
    [InlineData("size", 0)]
    [InlineData("manifest404", 0)]
    [InlineData("file404", 0)]
    [InlineData("json", 0)]
    [InlineData("timeout", 0)]
    [InlineData("host", 0)]
    [InlineData("invalidHash", 0)]
    [InlineData("http", 0)]
    [InlineData("maximum", 0)]
    [InlineData("hash", 1)]
    [InlineData("hash", 2)]
    [InlineData("windowsFallbackName", 0)]
    public async Task DownloadsMirrorOrFallsBackToOriginalOfficialUri(string scenario, int targetValue)
    {
        var target = (CalibreMirrorTarget)targetValue;
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var destination = Path.Combine(root, "artifact");
            var mirror = Encoding.UTF8.GetBytes("mirror payload");
            var official = Encoding.UTF8.GetBytes("official payload");
            var officialUri = target switch
            {
                CalibreMirrorTarget.WindowsMsi => CalibreSetupService.WindowsDownloadUri,
                CalibreMirrorTarget.MacOsDmg => CalibreSetupService.MacOSDownloadUri,
                _ => CalibreSetupService.KfxInputPluginUri
            };
            var name = target switch
            {
                CalibreMirrorTarget.WindowsMsi => scenario == "windowsFallbackName" ? "calibre-64bit-9.14.0.msi" : "calibre-64bit-9.15.0.msi",
                CalibreMirrorTarget.MacOsDmg => "calibre-9.15.0.dmg",
                _ => "kfx-input-291290.zip"
            };
            var manifest = JsonSerializer.Serialize(new
            {
                version = "9.15.0",
                files = new[] { new { name, size = scenario == "maximum" ? 1025 : mirror.Length + (scenario == "size" ? 1 : 0),
                    sha256 = scenario == "hash" ? new string('0', 64) : scenario == "invalidHash" ? "bad" : Convert.ToHexString(SHA256.HashData(mirror)).ToLowerInvariant(),
                    url = scenario == "host" ? "https://unknown.test/file" : "/dl/calibre/" + name,
                    official_url = "https://wrong.test/ignored" } }
            });
            var requests = new List<Uri>();
            using var service = new CalibreSetupService(new StubHandler(request =>
            {
                var uri = request.RequestUri!;
                requests.Add(uri);
                if (uri == officialUri)
                {
                    Assert.False(File.Exists(destination));
                    return Bytes(official);
                }
                if (uri == CalibreSetupService.MirrorManifestUri)
                    return scenario switch
                    {
                        "manifest404" => new HttpResponseMessage(HttpStatusCode.NotFound),
                        "timeout" => throw new TaskCanceledException("timeout"),
                        "http" => throw new HttpRequestException("offline"),
                        _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(scenario == "json" ? "{broken" : manifest) }
                    };
                Assert.Equal("libzora.org", uri.Host);
                return scenario == "file404" ? new HttpResponseMessage(HttpStatusCode.NotFound) : Bytes(mirror);
            }));
            await service.DownloadCalibreArtifactAsync(target, officialUri, destination, 1024, null, CancellationToken.None);
            var success = scenario is "success" or "windowsFallbackName";
            Assert.Equal(success ? mirror : official, await File.ReadAllBytesAsync(destination));
            Assert.Equal(CalibreSetupService.MirrorManifestUri, requests[0]);
            if (success)
            {
                Assert.Equal(2, requests.Count);
                Assert.All(requests, uri => Assert.Equal("libzora.org", uri.Host));
            }
            else Assert.Equal(officialUri, requests.Last());
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Theory]
    [InlineData("https://libzora.org/dl/file")]
    [InlineData("https://calibre-ebook.com/dist/win64")]
    [InlineData("https://download.calibre-ebook.com/file")]
    [InlineData("https://github.com/file")]
    [InlineData("https://raw.githubusercontent.com/file")]
    public void AllowsTrustedHosts(string uri) => CalibreSetupService.EnsureTrustedDownloadUri(new Uri(uri));

    [Theory]
    [InlineData("https://unknown.test/file")]
    [InlineData("http://libzora.org/file")]
    public void RejectsUntrustedUri(string uri) => Assert.Throws<InvalidDataException>(() => CalibreSetupService.EnsureTrustedDownloadUri(new Uri(uri)));

    [Fact]
    public async Task CancellationCleansMirrorFileAndDoesNotRequestOfficial()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var destination = Path.Combine(root, "artifact");
            using var cancellation = new CancellationTokenSource();
            var requests = 0;
            var payload = Encoding.UTF8.GetBytes("mirror payload");
            var manifest = JsonSerializer.Serialize(new
            {
                version = "9.15.0",
                files = new[] { new { name = "calibre-64bit-9.15.0.msi", size = payload.Length,
                    sha256 = Convert.ToHexString(SHA256.HashData(payload)), url = "/dl/calibre/file.msi" } }
            });
            using var service = new CalibreSetupService(new StubHandler(request =>
            {
                requests++;
                Assert.Equal("libzora.org", request.RequestUri!.Host);
                return request.RequestUri == CalibreSetupService.MirrorManifestUri
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) }
                    : Bytes(payload);
            }));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DownloadCalibreArtifactAsync(
                CalibreMirrorTarget.WindowsMsi, CalibreSetupService.WindowsDownloadUri, destination, 1024,
                new TestHelpers.InlineProgress<CalibreSetupProgress>(_ => cancellation.Cancel()), cancellation.Token));
            Assert.Equal(2, requests);
            Assert.False(File.Exists(destination));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public void TrimmedManifestSelectionPrefersExactVersionAndSmallestFormat()
    {
        var manifest = new CalibreMirrorManifest
        {
            Version = "9.21.0",
            Files =
            [
                new CalibreMirrorFile { Name = "calibre-converter-9.20.0-osx-arm64.tar.xz", Size = 100, Sha256 = new string('a', 64), Url = "/dl/calibre/old.tar.xz" },
                new CalibreMirrorFile { Name = "calibre-converter-9.21.0-osx-arm64.tar.gz", Size = 120, Sha256 = new string('b', 64), Url = "/dl/calibre/gz.tar.gz" },
                new CalibreMirrorFile { Name = "calibre-converter-9.21.0-osx-arm64.tar.xz", Size = 90, Sha256 = new string('c', 64), Url = "/dl/calibre/xz.tar.xz" },
                new CalibreMirrorFile { Name = "calibre-converter-9.21.0-win-x64.zip", Size = 95, Sha256 = new string('d', 64), Url = "/dl/calibre/win.zip" },
                new CalibreMirrorFile { Name = "calibre-converter-9.20.0-linux-x64.tar.xz", Size = 85, Sha256 = new string('e', 64), Url = "/dl/calibre/linux.tar.xz" },
            ]
        };

        Assert.Equal("calibre-converter-9.21.0-osx-arm64.tar.xz", manifest.SelectFile(CalibreMirrorTarget.MacOsArm64Converter)?.Name);
        Assert.Equal("calibre-converter-9.21.0-win-x64.zip", manifest.SelectFile(CalibreMirrorTarget.WindowsX64Converter)?.Name);
        Assert.Equal("calibre-converter-9.20.0-linux-x64.tar.xz", manifest.SelectFile(CalibreMirrorTarget.LinuxX64Converter)?.Name);
        Assert.Null(manifest.SelectFile(CalibreMirrorTarget.MacOsX64Converter));
        Assert.Null(manifest.SelectFile(CalibreMirrorTarget.LinuxArm64Converter));
    }

    [Theory]
    [InlineData("Windows", Architecture.X64, "WindowsX64Converter")]
    [InlineData("MacOS", Architecture.Arm64, "MacOsArm64Converter")]
    [InlineData("MacOS", Architecture.X64, "MacOsX64Converter")]
    [InlineData("Linux", Architecture.X64, "LinuxX64Converter")]
    [InlineData("Linux", Architecture.Arm64, "LinuxArm64Converter")]
    public void MapsPlatformArchitectureToTrimmedConverterTarget(
        string osName,
        Architecture arch,
        string expectedName)
    {
        var os = Enum.Parse<DesktopOperatingSystem>(osName);
        var expected = Enum.Parse<CalibreMirrorTarget>(expectedName);
        Assert.Equal(expected, CalibreSetupService.GetTrimmedConverterTarget(os, arch));
    }

    [Theory]
    [InlineData("Windows", "Libzora/CalibreConverter/ebook-convert.exe")]
    [InlineData("Linux", "Libzora/CalibreConverter/ebook-convert")]
    [InlineData("MacOS", "Libzora/CalibreConverter/calibre-converter.app/Contents/MacOS/ebook-convert")]
    public void CalibreLocatorFindsManagedTrimmedConverter(string operatingSystemName, string relativePath)
    {
        var operatingSystem = Enum.Parse<DesktopOperatingSystem>(operatingSystemName);
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var localAppData = Path.Combine(root, "local-app-data");
            var executable = Path.Combine(localAppData, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, "fake");

            Assert.Equal(
                Path.GetFullPath(executable),
                CalibreExecutableLocator.Locate(
                    Path.Combine(root, "app"),
                    overridePath: null,
                    pathVariable: null,
                    operatingSystem,
                    localApplicationData: localAppData));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task TrimmedConverterInstallsValidZipIntoManagedDirectoryAndVerifiesSha256()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var archivePath = Path.Combine(root, "calibre-converter-9.21.0-win-x64.zip");
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                TestHelpers.AddZipEntry(zip, "calibre-converter/ebook-convert.exe", "fake-converter");
                TestHelpers.AddZipEntry(zip, "calibre-converter/calibre-customize.exe", "fake-customize");
            }

            var payload = await File.ReadAllBytesAsync(archivePath);
            var manifest = JsonSerializer.Serialize(new
            {
                version = "9.21.0",
                files = new[]
                {
                    new
                    {
                        name = "calibre-converter-9.21.0-win-x64.zip",
                        size = payload.Length,
                        sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
                        url = "/dl/calibre/calibre-converter-9.21.0-win-x64.zip"
                    }
                }
            });

            using var service = new CalibreSetupService(new StubHandler(request =>
                request.RequestUri == CalibreSetupService.MirrorManifestUri
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) }
                    : Bytes(payload)));

            var workDir = Path.Combine(root, "work");
            var managedDir = Path.Combine(root, "managed");
            Directory.CreateDirectory(workDir);

            var result = await service.TryInstallTrimmedConverterAsync(
                CalibreMirrorTarget.WindowsX64Converter,
                DesktopOperatingSystem.Windows,
                workDir,
                managedDir,
                verifyMacOsCodeSignature: false,
                progress: null,
                CancellationToken.None);

            Assert.NotNull(result);
            Assert.Equal(Path.Combine(managedDir, "ebook-convert.exe"), result!.ExecutablePath);
            Assert.True(File.Exists(result.ExecutablePath));
            Assert.True(File.Exists(Path.Combine(managedDir, "calibre-customize.exe")));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task TrimmedConverterReturnsNullWhenManifestHasNoTrimmedEntryOrHashMismatches()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var manifestWithoutTrimmed = JsonSerializer.Serialize(new
            {
                version = "9.21.0",
                files = new[]
                {
                    new { name = "calibre-9.21.0.dmg", size = 100, sha256 = new string('a', 64), url = "/dl/calibre/calibre-9.21.0.dmg" }
                }
            });
            using var serviceMissing = new CalibreSetupService(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestWithoutTrimmed) }));
            var workDir = Path.Combine(root, "work");
            Directory.CreateDirectory(workDir);

            var missingResult = await serviceMissing.TryInstallTrimmedConverterAsync(
                CalibreMirrorTarget.MacOsArm64Converter,
                DesktopOperatingSystem.MacOS,
                workDir,
                Path.Combine(root, "managed"),
                verifyMacOsCodeSignature: false,
                progress: null,
                CancellationToken.None);
            Assert.Null(missingResult);

            var payload = Encoding.UTF8.GetBytes("corrupt");
            var badHashManifest = JsonSerializer.Serialize(new
            {
                version = "9.21.0",
                files = new[]
                {
                    new
                    {
                        name = "calibre-converter-9.21.0-win-x64.zip",
                        size = payload.Length,
                        sha256 = new string('0', 64),
                        url = "/dl/calibre/calibre-converter-9.21.0-win-x64.zip"
                    }
                }
            });
            using var serviceBadHash = new CalibreSetupService(new StubHandler(request =>
                request.RequestUri == CalibreSetupService.MirrorManifestUri
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badHashManifest) }
                    : Bytes(payload)));

            var badHashResult = await serviceBadHash.TryInstallTrimmedConverterAsync(
                CalibreMirrorTarget.WindowsX64Converter,
                DesktopOperatingSystem.Windows,
                workDir,
                Path.Combine(root, "managed-2"),
                verifyMacOsCodeSignature: false,
                progress: null,
                CancellationToken.None);
            Assert.Null(badHashResult);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task AutomaticInstallationDoesNotDownloadFullCalibreWhenTrimmedMirrorIsUnavailable()
    {
        var requests = new List<Uri>();
        using var service = new CalibreSetupService(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!);
            Assert.Equal(CalibreSetupService.MirrorManifestUri, request.RequestUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":\"9.21.0\",\"files\":[]}") };
        }));

        if (CalibreSetupService.GetTrimmedConverterTarget(
                CalibreExecutableLocator.CurrentOperatingSystem(), RuntimeInformation.OSArchitecture) is null)
        {
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.InstallCalibreAsync());
            Assert.Empty(requests);
            return;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallCalibreAsync());
        Assert.Contains("随包转换器", error.Message);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("calibre/../../escape.txt")]
    [InlineData("/etc/passwd")]
    public void RejectsZipSlipAndTarTraversalEntries(string maliciousEntry)
    {
        Assert.Throws<InvalidDataException>(() => CalibreSetupService.ValidateTarListing(maliciousEntry));

        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var zipPath = Path.Combine(root, "evil.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                TestHelpers.AddZipEntry(zip, maliciousEntry, "bad");

            Assert.Throws<InvalidDataException>(() =>
                CalibreSetupService.ExtractZipSafely(zipPath, Path.Combine(root, "out"), CancellationToken.None));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public void AllowsInternalDirectorySymlinksWithoutDoubleCountingAndRejectsEscapingSymlinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var validDir = Path.Combine(root, "valid");
            var fwDir = Path.Combine(validDir, "calibre-converter.app", "Contents", "Frameworks");
            var nestedDir = Path.Combine(validDir, "calibre-converter.app", "Contents", "ebook-viewer.app", "Contents");
            Directory.CreateDirectory(fwDir);
            Directory.CreateDirectory(nestedDir);
            File.WriteAllText(Path.Combine(fwDir, "lib.dylib"), "payload");
            Directory.CreateSymbolicLink(Path.Combine(nestedDir, "Frameworks"), "../../Frameworks");

            CalibreSetupService.ValidateExtractedDirectoryContainment(validDir);

            var invalidDir = Path.Combine(root, "invalid");
            Directory.CreateDirectory(invalidDir);
            File.CreateSymbolicLink(Path.Combine(invalidDir, "escape"), "/etc/hosts");

            Assert.Throws<InvalidDataException>(() =>
                CalibreSetupService.ValidateExtractedDirectoryContainment(invalidDir));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(factory(request));
    }
}
