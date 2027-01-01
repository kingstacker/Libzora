using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PageTabs_EncryptedBackupRestoresOnlyItsOwnTabs(bool legacy)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var protector = new TestHelpers.PlaintextSecretProtector();
            var source = new AppPaths(Path.Combine(root, "source"));
            await SetBackupKeyAsync(source);
            var library = new SqliteBookLibraryService(source, new BookMetadataService());
            await library.InitializeAsync();
            var path = Path.Combine(root, "book.epub");
            CreateEpub(path);
            await library.ImportAsync([path]);
            var book = Assert.Single(await library.SearchAsync());
            var file = Assert.Single(book.Files);
            var tab = new LocalPageTab(Guid.NewGuid(), "private title", "#FBE6A8", "c.xhtml", 1, 6, "quote", "a", "b");
            string Sidecar(AppPaths paths) => Path.Combine(Directory.CreateDirectory(
                Path.Combine(paths.Root, "page-tabs")).FullName, $"{file.Id:N}.json");
            if (legacy) await File.WriteAllTextAsync(Sidecar(source), JsonSerializer.Serialize(new[] { tab }));
            else await new ReaderDataService(source).UpdatePageTabsAsync(book.Id, file.Id, list => list.Add(tab));
            var archive = Path.Combine(root, "tabs.libzora");
            await new AppBackupService(source, protector).ExportAsync(archive);
            if (legacy) Assert.True(File.Exists(Sidecar(source)));
            var bytes = await File.ReadAllBytesAsync(archive);
            Assert.True(bytes.AsSpan().StartsWith("LIBZORA-BACKUP2"u8));
            Assert.Equal(-1, bytes.AsSpan().IndexOf("private title"u8));
            var target = new AppPaths(Path.Combine(root, "target"));
            await SetBackupKeyAsync(target);
            await new SqliteBookLibraryService(target, new BookMetadataService()).InitializeAsync();
            await File.WriteAllTextAsync(Sidecar(target), JsonSerializer.Serialize(new[] { tab with { Id = Guid.NewGuid() } }));
            await new AppBackupService(target, protector).ImportAsync(archive);
            var reader = new ReaderDataService(target);
            await reader.InitializeAsync();
            Assert.Equal(tab, Assert.Single(await reader.UpdatePageTabsAsync(book.Id, file.Id)));
        }
        finally { TestHelpers.TryDelete(root); }
    }
}

public sealed partial class OfficialCloudDeltaCodecTests
{
    [Fact]
    public void PageTabs_HistoryRestoresOnlySelectedBookAndKeepsNewerLocalTitles()
    {
        var old = CreateSnapshot();
        var selected = old.Books[0].Id;
        var recovered = Guid.NewGuid();
        var retained = Guid.NewGuid();
        old.PageTabs = [new() { Id = recovered, BookId = selected, Note = "restored" },
            new() { Id = retained, BookId = selected, Note = "old" },
            new() { Id = Guid.NewGuid(), BookId = old.Books[1].Id, Note = "other book" }];
        var current = CreateSnapshot();
        current.PageTabs = [new() { Id = retained, BookId = selected, Note = "current" }];
        current.Tombstones.Add(new() { EntityType = "page-tab", Key = recovered.ToString("N"), DeletedAt = old.CreatedAt });
        var merged = S3SyncService.MergeHistory(current, old, selected);
        Assert.Equal(new[] { "current", "restored" }, merged.PageTabs!.Select(t => t.Note));
        Assert.DoesNotContain(merged.Tombstones, t => t.Key == recovered.ToString("N"));
    }

    [Fact]
    public void PageTabs_PreserveLegacyBaselineAndFutureFieldsAcrossCheckpointEditAndRemoval()
    {
        var snapshot = CreateSnapshot();
        Assert.DoesNotContain("\"PageTabs\"", JsonSerializer.Serialize(snapshot, JsonOptions));
        var tab = new S3SyncAnnotation
        {
            Id = Guid.NewGuid(), BookId = snapshot.Books[0].Id, BookFileId = snapshot.Files[0].Id,
            Note = "private title", ChapterPath = "c.xhtml", StartOffset = 1, EndOffset = 6,
            SelectedText = "private quote", Color = "#FBE6A8", UnderlineStyle = "",
            CreatedAt = snapshot.CreatedAt, UpdatedAt = snapshot.CreatedAt,
            ExtensionData = new() { ["FutureTabField"] = JsonSerializer.SerializeToElement(42) }
        };
        snapshot.PageTabs = [tab];
        // The old v7 model stores the unknown array in JsonExtensionData. Its byte
        // representation of the previous segment must still authenticate the next.
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type == typeof(S3SyncSnapshot))
                info.Properties.Remove(info.Properties.Single(p => p.Name == nameof(S3SyncSnapshot.PageTabs)));
        });
        var legacyOptions = new JsonSerializerOptions(JsonOptions) { TypeInfoResolver = resolver };
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        var legacy = JsonSerializer.Deserialize<S3SyncSnapshot>(json, legacyOptions)!;
        Assert.True(legacy.ExtensionData!.ContainsKey("PageTabs"));
        Assert.Equal(json, JsonSerializer.Serialize(legacy, legacyOptions));
        S3SyncSnapshot? previous = null;
        var previousId = "";
        foreach (var id in new[] { CheckpointId, FirstDeltaId, SecondDeltaId, ThirdDeltaId })
        {
            if (id == FirstDeltaId) tab.Note = "edited title";
            if (id == ThirdDeltaId) snapshot.PageTabs = null;
            snapshot.CreatedAt = snapshot.CreatedAt.AddMinutes(1);
            var payload = _service.EncodeCloudDelta(previous, snapshot, EncryptionKey, Scope, previousId, id);
            AssertNoPlaintext(payload, "private title", "private quote", "edited title", "PageTabs");
            previous = _service.DecodeCloudDelta(previous, payload, EncryptionKey, Scope, DeviceId, previousId, id);
            AssertSameSnapshot(snapshot, previous);
            previousId = id;
        }
    }
}
