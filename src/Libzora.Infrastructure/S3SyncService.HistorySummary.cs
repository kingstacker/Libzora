namespace Libzora.Infrastructure;

// Only aggregates cross the UI boundary. Do not attach source rows, titles or entity IDs.
public sealed record CloudHistoryCounts(int Current, int After, int Restored, int Removed, int Changed);
public sealed record CloudHistorySummary(CloudHistoryCounts Books, CloudHistoryCounts Annotations,
    CloudHistoryCounts Bookmarks, CloudHistoryCounts PageTabs);

public sealed partial class S3SyncService
{
    public Task<CloudHistorySummary> PreviewCloudRestoreAsync(S3SyncStoredSettings target, Guid id,
        long cursor, long epoch, CancellationToken token = default) => WithHistoryAsync(target, async context =>
    {
        // The preview and confirmation must both refer to the list the user picked from.
        if (context.View.Cursor != cursor || context.View.Epoch != epoch) throw HistoryChanged();
        await RequireConvergedHistoryAsync(context);
        var historical = await ReadVersionAsync(context, id);
        return SummarizeHistory(context.State.LastUploadedSnapshot!, historical, context.Token);
    }, token);

    internal static CloudHistorySummary SummarizeHistory(S3SyncSnapshot current, S3SyncSnapshot historical,
        CancellationToken token = default)
    {
        CloudHistoryCounts Compare<T>(List<T> before, List<T> after, Func<T, Guid> key, Func<T, T, bool> equal)
        {
            var remaining = before.ToDictionary(key);
            int restored = 0, changed = 0;
            foreach (var item in after)
            {
                token.ThrowIfCancellationRequested();
                if (!remaining.Remove(key(item), out var existing)) restored++;
                else if (!equal(existing, item)) changed++;
            }
            return new(before.Count, after.Count, restored, remaining.Count, changed);
        }

        return new(
            Compare(current.Books, historical.Books, x => x.Id, SameBookPayload),
            Compare(current.Annotations, historical.Annotations, x => x.Id, SameAnnotationPayload),
            Compare(current.Bookmarks, historical.Bookmarks, x => x.Id, SameBookmarkPayload),
            Compare(current.PageTabs ?? [], historical.PageTabs ?? [], x => x.Id, SameAnnotationPayload));
    }

    // Compare the position and visible content, not capture timestamps or sync versions.
    private static bool SameBookmarkPayload(S3SyncBookmark a, S3SyncBookmark b) =>
        a.BookId == b.BookId && a.BookFileId == b.BookFileId && a.ChapterPath == b.ChapterPath
        && a.Fragment == b.Fragment && a.ChapterIndex == b.ChapterIndex && a.ScrollPosition == b.ScrollPosition
        && a.FlowMode == b.FlowMode && a.ContentPositionJson == b.ContentPositionJson
        && a.Title == b.Title && a.Quote == b.Quote;
}
