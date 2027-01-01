using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class CalibreSetupServiceTests
{
    [Fact]
    public void DownloadHandlerUsesAppOrSystemProxyAndNeverFollowsRedirectsAutomatically()
    {
        using var system = CalibreSetupService.CreateDownloadHandler(null);
        Assert.True(system.UseProxy);
        Assert.Null(system.Proxy);
        Assert.False(system.AllowAutoRedirect);
        Assert.False(system.UseCookies);
        using var custom = CalibreSetupService.CreateDownloadHandler("127.0.0.1:7890");
        Assert.True(custom.UseProxy);
        Assert.Equal(new Uri("http://127.0.0.1:7890"), Assert.IsType<WebProxy>(custom.Proxy).Address);
        Assert.False(custom.AllowAutoRedirect);
        Assert.False(custom.UseCookies);
        Assert.Equal(DecompressionMethods.None, custom.AutomaticDecompression);
    }

    [Fact]
    public void TrimmedManifestSelectionRequiresExactVersionAndPrefersSmallestFormat()
    {
        var manifest = new CalibreMirrorManifest
        {
            Version = "9.21.0",
            Files =
            [
                new CalibreMirrorFile { Name = "calibre-converter-9.20.0-osx-arm64.tar.xz", Size = 100, Sha256 = new string('a', 64) },
                new CalibreMirrorFile { Name = "calibre-converter-9.21.0-osx-arm64.tar.gz", Size = 120, Sha256 = new string('b', 64) },
                new CalibreMirrorFile { Name = "calibre-converter-9.21.0-osx-arm64.tar.xz", Size = 90, Sha256 = new string('c', 64) },
                new CalibreMirrorFile { Name = "calibre-converter-9.21.0-win-x64.zip", Size = 95, Sha256 = new string('d', 64) },
                new CalibreMirrorFile { Name = "calibre-converter-9.20.0-linux-x64.tar.xz", Size = 85, Sha256 = new string('e', 64) },
            ]
        };

        Assert.Equal("calibre-converter-9.21.0-osx-arm64.tar.xz", manifest.SelectFile(CalibreMirrorTarget.MacOsArm64Converter)?.Name);
        Assert.Equal("calibre-converter-9.21.0-win-x64.zip", manifest.SelectFile(CalibreMirrorTarget.WindowsX64Converter)?.Name);
        Assert.Null(manifest.SelectFile(CalibreMirrorTarget.LinuxX64Converter));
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
}
