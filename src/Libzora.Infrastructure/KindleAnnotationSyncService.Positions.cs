using System.Globalization;
using System.Security.Cryptography;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class KindleAnnotationSyncService
{
    private static string PositionFingerprint(ReaderProgressRow row) => KindleAnnotationBookTextCache.Hash(
        ["position-v1", row.ChapterPath.Replace('\\', '/'), row.ChapterIndex.ToString(CultureInfo.InvariantCulture),
            row.ContentPosition?.TextOffset.ToString(CultureInfo.InvariantCulture) ?? "",
            row.ContentPosition?.ImageIndex?.ToString(CultureInfo.InvariantCulture) ?? ""]);

    private static string EditionFingerprint(KindleRawBookText raw, BookFile file) =>
        KindleAnnotationBookTextCache.Hash(["edition-v1", Convert.ToHexString(SHA256.HashData(raw.Text)),
            file.Sha256.Length == 64 ? file.Sha256.ToUpperInvariant() : file.Id.ToString("N")]);

    private static bool ValidBaseline(KindleReadingBaseline? baseline, string edition, long length) =>
        baseline is not null && KindleDeviceIndex.ValidBaseline(baseline)
        && baseline.SyncRevision < long.MaxValue && baseline.Edition == edition && baseline.KindlePosition < length;

    private static long? MapComputerPoint(KindleRawBookText raw, IReadOnlyList<BookContentChunk> chapters,
        ReaderProgressRow? local)
    {
        if (local is null || ReaderContentPosition.Validate(local.ContentPosition) is not { TextOffset: >= 0, ImageIndex: null } pos)
            return null;
        var chapter = chapters.FirstOrDefault(c => c.ChapterIndex == local.ChapterIndex
            && string.Equals(c.ChapterPath, local.ChapterPath, StringComparison.OrdinalIgnoreCase));
        if (chapter is null || pos.TextOffset >= chapter.Content.Length) return null;
        var anchor = pos.WithTextAnchor(chapter.Content);
        if (string.IsNullOrWhiteSpace(anchor.AnchorQuote)
            || (!string.IsNullOrWhiteSpace(pos.AnchorQuote) && !chapter.Content.AsSpan(pos.TextOffset).StartsWith(pos.AnchorQuote, StringComparison.Ordinal))
            || !raw.TryFindBookmarkPosition(anchor.AnchorQuote, anchor.AnchorPrefix, anchor.AnchorSuffix, out var target)) return null;
        return target;
    }

    private static ReaderProgressRow? MapKindlePoint(KindleRawBookText raw, KindleReadingSidecar state,
        IReadOnlyList<BookContentChunk> chapters, ReaderProgressRow? local)
    {
        if (!raw.ExtractBookmarkAnchorAt(state.Position, out var quote, out var prefix, out var suffix)) return null;
        var location = LocateQuoteWithContext(chapters, quote, prefix, suffix);
        if (location is null) return null;
        var chunk = location.Chunk;
        var ratio = location.Start / (double)Math.Max(1, chunk.Content.Length);
        var progress = (chunk.ChapterIndex + ratio) * 100d / chapters.Count;
        return new ReaderProgressRow(chunk.BookId, chunk.BookFileId, chunk.ChapterPath, null,
            chunk.ChapterIndex, 0, progress, local?.FlowMode ?? 1, state.UpdatedAt)
        {
            ContentPosition = new ReaderContentPosition { TextOffset = location.Start }.WithTextAnchor(chunk.Content)
        };
    }

    private static KindleReadingChange DecidePosition(KindleReadingChange candidate, KindleReadingSidecar state,
        long length, LocalKindleBaseline? saved, KindleBook book, ReaderProgressRow? incoming, long? outgoing)
    {
        var local = candidate.Local;
        var localBaseline = ValidBaseline(saved?.Value, candidate.Edition, length) ? saved!.Value : null;
        var indexed = ValidBaseline(book.ReadingSync, candidate.Edition, length) ? book.ReadingSync : null;
        var baseline = localBaseline ?? indexed;
        var fingerprint = local is null ? null : PositionFingerprint(local);
        var deviceChanged = baseline?.KindlePosition != state.Position;
        var localChanged = baseline is null || baseline.LibzoraPositionFingerprint != fingerprint;
        var missingDevicePoint = state.Position == 0 && state.UpdatedAt == DateTimeOffset.UnixEpoch;
        var same = local is not null && (outgoing == state.Position || incoming is not null
            && PositionFingerprint(incoming) == fingerprint);
        var change = candidate with
        {
            KindleProgress = incoming, ComputerPosition = outgoing, DeviceBaseline = book.ReadingSync,
            Baseline = baseline
        };
        if (state.Position >= length)
            return change with { PositionSkipped = true };
        if (same || !deviceChanged && !localChanged)
        {
            // Agreement can bootstrap a missing baseline, or repair an interrupted index update,
            // but inspecting the device or accepting a skipped conflict must never advance it.
            var repair = localBaseline is null || localChanged || deviceChanged
                || saved?.SourceId != candidate.SourceId || (book.ReadingDeviceId != Guid.Empty && indexed != localBaseline);
            return change with { NeedsBaseline = repair };
        }
        if (local is null) return change with { Import = incoming, PositionSkipped = incoming is null };
        if (missingDevicePoint && baseline is null)
            return change with { ExportPosition = outgoing, PositionSkipped = outgoing is null };

        // No wall clock participates in this decision. A diverging device index can mean
        // that another computer has synced the book, so do not silently overwrite it.
        var divergent = localBaseline is not null && indexed is not null && localBaseline != indexed;
        if (divergent || deviceChanged && localChanged)
        {
            return incoming is null && outgoing is null ? change with { PositionSkipped = true }
                : change with { IsConflict = true };
        }
        if (candidate.ImportOnly && !deviceChanged) return change with { LocalOnly = true };
        return deviceChanged
            ? change with { Import = incoming, PositionSkipped = incoming is null }
            : change with { ExportPosition = outgoing, PositionSkipped = outgoing is null };
    }

    private static bool SameReviewedAction(KindleReadingChange previous, KindleReadingChange current) =>
        previous.Local == current.Local && previous.Edition == current.Edition
        && previous.Baseline == current.Baseline && previous.DeviceBaseline == current.DeviceBaseline
        && previous.KindleProgress == current.KindleProgress && previous.Import == current.Import
        && previous.ExportPosition == current.ExportPosition && previous.ComputerPosition == current.ComputerPosition
        && previous.Choice == current.Choice && previous.NeedsBaseline == current.NeedsBaseline
        && previous.ImportOnly == current.ImportOnly && previous.LocalOnly == current.LocalOnly
        && previous.PdfTargetLocator == current.PdfTargetLocator
        && previous.PositionSkipped == current.PositionSkipped && current.AdditionalMilliseconds <= previous.AdditionalMilliseconds;

    private static DateTimeOffset ImportTime(DateTimeOffset reported, ReaderProgressRow? local)
    {
        // Once the direction is settled, keep a useful timestamp for cloud sync without
        // importing a future clock or letting an older timestamp lose the confirmed edit.
        var now = DateTimeOffset.UtcNow;
        if (reported > now || reported <= DateTimeOffset.UnixEpoch || local is not null && reported <= local.UpdatedAt)
            return now;
        return reported;
    }
}
