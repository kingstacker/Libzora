using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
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
            var first = await setup.InstallBundledConverterAsync(bundle, managed,
                DesktopOperatingSystem.Windows, Architecture.X64, false, null, CancellationToken.None);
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
