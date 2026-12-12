using System.IO.Compression;
using System.Text.Json.Nodes;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public async Task CompleteBackupRequiresOnDemandFilesThenRestoresWithoutCloudAccess()
    {
        var bucket = new MemoryBucket();
        await using var a = await Device.CreateAsync(bucket);
        await using var b = await Device.CreateAsync(bucket);
        await using var c = await Device.CreateAsync(bucket);
        b.Settings = b.Settings with { DownloadBookFilesOnSync = false };
        await a.AddBookAsync();
        await a.AddBookAsync();
        await a.SyncAsync();
        await b.SyncAsync();
        var pending = (await b.Library.SearchAsync()).SelectMany(book => book.Files).ToArray();
        Assert.Equal(2, pending.Length);
        Assert.All(pending, file => Assert.False(File.Exists(b.Library.GetAbsoluteFilePath(file))));

        var protector = new TestHelpers.PlaintextSecretProtector();
        var export = new AppBackupService(b.Paths, protector);
        var path = Path.Combine(b.Root, "library.libzora");
        await new AppBackupService(a.Paths, protector).ExportAsync(path);
        var previous = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<IncompleteBookBackupException>(() => export.ExportAsync(path));
        Assert.Equal(2, error.FileCount);
        Assert.Equal(previous, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.GetFiles(b.Root, "*.tmp"));
        foreach (var file in pending)
            await b.Service.EnsureBookFileDownloadedAsync(b.Id, b.Settings, file);

        Assert.Equal(2, (await export.ExportAsync(path)).FileCount);
        bucket.BeforeGet = (_, _) => throw new InvalidOperationException("Restore must be offline.");
        var result = await new AppBackupService(c.Paths, protector).ImportAsync(path);
        Assert.Equal(2, result.FileCount);
        var restored = (await c.Library.SearchAsync()).SelectMany(book => book.Files).ToArray();
        Assert.Equal(2, restored.Length);
        foreach (var file in restored)
        {
            var original = pending.Single(item => item.Sha256 == file.Sha256);
            Assert.Equal(await File.ReadAllBytesAsync(b.Library.GetAbsoluteFilePath(original)),
                await File.ReadAllBytesAsync(c.Library.GetAbsoluteFilePath(file)));
        }
    }
}

public sealed partial class BackupTests
{
    [Fact]
    public async Task SameSizeChangedBookCannotOverwriteLastCompleteBackup()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var (paths, library, previous, _, _) = await PrepareImportFailureAsync(root);
            var service = new AppBackupService(paths, new TestHelpers.PlaintextSecretProtector());
            var path = Path.Combine(root, "retained.libzora");
            await service.ExportAsync(path);
            var original = await File.ReadAllBytesAsync(path);
            var source = library.GetAbsoluteFilePath(previous.Files[0]);
            var changed = await File.ReadAllBytesAsync(source);
            changed[0] ^= 1;
            await File.WriteAllBytesAsync(source, changed);
            var error = await Assert.ThrowsAsync<IncompleteBookBackupException>(() => service.ExportAsync(path));
            Assert.Equal(1, error.FileCount);
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("changed")]
    [InlineData("count")]
    public async Task IncompleteBackupCannotReplaceExistingLibrary(string damage)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var (paths, library, previous, path, incoming) = await PrepareImportFailureAsync(root);
            var previousPath = library.GetAbsoluteFilePath(previous.Files[0]);
            var retained = await File.ReadAllBytesAsync(previousPath);
            using (var archive = await OpenBackupArchiveAsync(path, ZipArchiveMode.Update))
            {
                var name = incoming.RelativePath.Replace('\\', '/');
                var entry = archive.GetEntry(name)!;
                if (damage == "count")
                {
                    var manifest = archive.GetEntry("manifest.json")!;
                    JsonNode json;
                    using (var input = new StreamReader(manifest.Open()))
                        json = JsonNode.Parse(await input.ReadToEndAsync())!;
                    json["fileCount"] = 0;
                    manifest.Delete();
                    TestHelpers.AddZipEntry(archive, "manifest.json", json.ToJsonString());
                }
                else if (damage == "missing")
                {
                    entry.Delete();
                    TestHelpers.AddZipEntry(archive, "library/unrelated.epub", "not the book");
                }
                else
                {
                    using var stream = entry.Open();
                    if (damage == "truncated") stream.SetLength(1);
                    else { var first = stream.ReadByte(); stream.Position = 0; stream.WriteByte((byte)(first ^ 1)); }
                }
            }
            var service = new AppBackupService(paths, new TestHelpers.PlaintextSecretProtector());
            await Assert.ThrowsAsync<IncompleteBookBackupException>(() => service.ImportAsync(path));
            Assert.Equal(previous.Id, Assert.Single(await library.SearchAsync()).Id);
            Assert.Equal(retained, await File.ReadAllBytesAsync(previousPath));
            Assert.Empty(Directory.GetDirectories(paths.Data, ".libzora-import-*"));
            Assert.False(File.Exists(Path.Combine(paths.Data, AppBackupService.PendingSyncBaselineResetFileName)));
        }
        finally { TestHelpers.TryDelete(root); }
    }
}
