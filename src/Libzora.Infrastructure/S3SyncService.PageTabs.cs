using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private async Task CapturePageTabsAsync(SqliteConnection db, SqliteTransaction tx,
        S3SyncSnapshot snapshot, CancellationToken token)
    {
        // Project onto the annotation merge shape, not the annotation collection. A title
        // is the tab's independent text field; no note or ID is copied from its source.
        using var cmd = CreateSnapshotCommand(db, tx, """
            SELECT Id, BookId, BookFileId, ChapterPath, NULL, StartOffset, EndOffset,
                   Quote, Prefix, Suffix, Color, '', Title, CreatedAt, UpdatedAt
            FROM ReaderPageTabs;
            """);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await ReadSnapshotRowAsync(reader, token))
            (snapshot.PageTabs ??= []).Add(ReadAnnotationRow(reader));
    }

    private static LocalPageTab ToPageTab(S3SyncAnnotation row) => new(row.Id, row.Note, row.Color,
        row.ChapterPath, row.StartOffset, row.EndOffset, row.SelectedText, row.Prefix, row.Suffix);

    private static void ValidatePageTabs(IReadOnlyList<S3SyncAnnotation>? rows)
    {
        if (rows is null) return;
        var ids = new HashSet<Guid>();
        foreach (var row in rows)
            if (row is null || row.BookId == Guid.Empty || row.BookFileId == Guid.Empty || !ids.Add(row.Id)
                || row.Fragment is not null || row.UnderlineStyle != "" || row.Prefix is null || row.Suffix is null
                || !ReaderDataService.IsValidPageTab(ToPageTab(row)))
                throw new InvalidDataException("Invalid page tab in sync snapshot.");
    }

    private static async Task<bool> ApplyPageTabsAsync(S3SyncSnapshot current, S3SyncSnapshot? baseline,
        IReadOnlyList<S3SyncSnapshot> snapshots, IReadOnlyDictionary<string, S3SyncTombstone> tombstones,
        IReadOnlyDictionary<Guid, Guid> bookMap, IReadOnlyDictionary<Guid, Guid> fileMap,
        IReadOnlyDictionary<Guid, Guid> knownFiles, SqliteCommandCache commands, S3SyncClock clock, CancellationToken token)
    {
        if (!snapshots.Any(s => s.PageTabs is { Count: > 0 })) return false;
        var local = (current.PageTabs ?? []).ToDictionary(t => t.Id);
        var previous = (baseline?.PageTabs ?? []).ToDictionary(t => t.Id);
        var changed = false;
        // Tabs on the same quote can represent different topics. Only the stable ID
        // identifies an edit; do not apply highlight overlap / note concatenation rules.
        foreach (var variants in snapshots.SelectMany(s => s.PageTabs ?? []).GroupBy(t => t.Id))
        {
            token.ThrowIfCancellationRequested();
            var before = previous.GetValueOrDefault(variants.Key);
            var here = local.GetValueOrDefault(variants.Key);
            var live = new List<S3SyncAnnotation>();
            foreach (var variant in variants)
            {
                if (IsTombstoned(tombstones, "page-tab", variant.Id, variant.UpdatedAt, variant.SyncVersion)) continue;
                var mapped = CloneAnnotation(variant);
                TryMapAnnotationRow(variant, bookMap, fileMap, knownFiles, out var book, out var file);
                mapped.BookId = book;
                mapped.BookFileId = file;
                // A stale peer must not undo an edit already reflected in our last publication.
                if (before is not null && here is not null && !IsRowNewer(
                        mapped.SyncVersion, mapped.UpdatedAt, before.SyncVersion, before.UpdatedAt)) continue;
                live.Add(mapped);
            }
            if (live.Count == 0) continue;
            var merged = MergeAnnotationRows(here, before, live, clock);
            if (merged is null || here is not null && SameAnnotationPayload(merged, here)) continue;
            var command = commands.Get(ReaderDataService.SavePageTabSql);
            ReaderDataService.BindPageTab(command, ToPageTab(merged), merged.BookId, merged.BookFileId,
                merged.CreatedAt, merged.UpdatedAt);
            changed |= await command.ExecuteNonQueryAsync(token) > 0;
            local[merged.Id] = merged;
        }
        // Tombstone processing and the final capture must see the actual winning clocks.
        if (changed) current.PageTabs = local.Values.ToList();
        return changed;
    }

    // v7 rejects unknown collection names. Carry the optional typed v6 field via its
    // existing encrypted extension slot so older peers can preserve it as opaque data.
    private static JsonElement? DeltaExtensions(S3SyncSnapshot? snapshot)
    {
        if (snapshot?.PageTabs is null) return SerializeCloudDeltaOptional(snapshot?.ExtensionData);
        var fields = new Dictionary<string, JsonElement>(snapshot.ExtensionData ?? [])
        {
            [nameof(S3SyncSnapshot.PageTabs)] = JsonSerializer.SerializeToElement(snapshot.PageTabs, PageTabJsonContext.Default.SyncPageTabs)
        };
        return SerializeCloudDeltaOptional(fields);
    }

    private static void ApplyDeltaExtensions(S3SyncSnapshot target, JsonElement? value)
    {
        var fields = DeserializeCloudDeltaOptional<Dictionary<string, JsonElement>>(value);
        target.PageTabs = null;
        if (fields is not null && fields.Remove(nameof(S3SyncSnapshot.PageTabs), out var tabs))
        {
            target.PageTabs = tabs.Deserialize(PageTabJsonContext.Default.SyncPageTabs)
                ?? throw new InvalidDataException("Missing page tab rows.");
            if (fields.Count == 0) fields = null;
        }
        target.ExtensionData = fields;
    }
}
