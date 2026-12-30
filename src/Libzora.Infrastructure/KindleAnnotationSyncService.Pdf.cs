using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class KindleAnnotationSyncService
{
    private async Task<BookContext?> PreparePdfAsync(KindleAnnotationSnapshot snapshot, Book local,
        KindleDevice device, KindleBook book, IKindleDeviceService kindle, CancellationToken token)
    {
        if (device.Profile.Family != ReaderDeviceFamily.Kindle) return null;
        byte[]? state;
        try
        {
            book.PdfSidecarId = null;
            state = await kindle.ReadReadingStateAsync(device, book, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
        if (book.PdfSidecarId is not { } id || id == Guid.Empty || !TryPdfState(state, out var currentPage)
            || await ResolvePdfEditionAsync(local, device, book, kindle, _library, token) is not { } edition
            || currentPage > edition.PageCount) return null;

        var uuid = id.ToString("D");
        var bookId = $"{uuid}-PDOC-{uuid}-0";
        bool Same(string? value) => string.Equals(value, uuid, StringComparison.OrdinalIgnoreCase);
        bool SameBook(string value) => string.Equals(value, bookId, StringComparison.OrdinalIgnoreCase);
        var records = snapshot.Records.Where(record => SameBook(record.Book.BookId)
            || Same(record.Book.Guid) || Same(record.Book.Asin)).ToArray();
        var annotations = await _readerData.GetAnnotationsAsync(edition.File.Id, token);
        var bookmarks = await _readerData.GetBookmarksAsync(edition.File.Id, token);
        // RawText remains null: this context can never be used by BuildDeviceMutations.
        var context = new BookContext(snapshot, local, book, annotations, bookmarks, null, records);
        context.DeviceBookmarks.AddRange(records.Where(record => record.Dataset == 2));
        var duplicateIds = records.GroupBy(record => record.AnnotationId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var localPages = bookmarks.Select(item => PdfMarkup.Page(item.ChapterPath)).ToHashSet();
        var bookmarkIds = bookmarks.Select(item => item.Id).ToHashSet();
        var pages = new HashSet<int>();
        var byId = annotations.ToDictionary(item => item.Id);
        var unmatched = annotations.Select(item => item.Id).ToHashSet();
        var pageNotes = annotations.Where(item => item.StartOffset == 0 && item.EndOffset == 0
                && !ReaderPdfPointAnchor.TryParse(item.Fragment, out _, out _))
            .ToLookup(item => (PdfMarkup.Page(item.ChapterPath), item.Note.ReplaceLineEndings("\n").Trim()));
        var plannedNotes = new HashSet<(int Page, string Text, long Created)>();
        var highlights = annotations.Where(item => item.StartOffset < item.EndOffset)
            .GroupBy(item => PdfMarkup.Page(item.ChapterPath)).ToDictionary(group => group.Key, group => group.ToList());
        PdfDocumentService? pdf = null;
        string? text = null;
        var textPage = 0;
        try
        {
            foreach (var record in records.OrderBy(item => item.Start).ThenBy(item => item.CreatedTime))
            {
                token.ThrowIfCancellationRequested();
                if (!SameBook(record.Book.BookId) || !Same(record.Book.Asin) || !Same(record.Book.Guid)
                    || string.IsNullOrWhiteSpace(record.AnnotationId) || duplicateIds.Contains(record.AnnotationId)
                    || !TryPdfAnnotationPage(record, edition.PageCount, out var page)
                    || !TryReadPdfPayload(record, out var quote))
                {
                    context.UnsupportedCount++;
                    continue;
                }
                if (record.Dataset == 2)
                {
                    if (!pages.Add(page) || localPages.Contains(page)) continue;
                    var bookmarkId = PdfImportId($"kindle-pdf:{edition.File.Id:N}:bookmark:{page}");
                    if (bookmarkIds.Contains(bookmarkId)) continue;
                    var title = UiText.Get("PDF 第 {0} 页", page);
                    context.BookmarksToComputer.Add(new ReaderBookmark
                    {
                        Id = bookmarkId, BookId = local.Id, BookFileId = edition.File.Id, ChapterPath = $"pdf:{page}",
                        ChapterIndex = page - 1, Title = title, Quote = title, CreatedAt = record.CreatedAt
                    });
                    continue;
                }

                var key = $"kindle-pdf:{edition.File.Id:N}:{id:N}:{record.Dataset}:{record.AnnotationId}";
                var annotation = new ReaderAnnotation
                {
                    Id = PdfImportId(key),
                    BookId = local.Id, BookFileId = edition.File.Id, ChapterPath = $"pdf:page:{page}",
                    CreatedAt = record.CreatedAt, UpdatedAt = record.UpdatedAt
                };
                var previous = byId.GetValueOrDefault(annotation.Id);
                unmatched.Remove(annotation.Id);
                if (record.Dataset == 3)
                {
                    annotation.Note = record.NoteText;
                    annotation.SelectedText = UiText.Get("PDF 第 {0} 页 · 页面批注", page);
                    if (previous is not null)
                    {
                        if (previous.ChapterPath != annotation.ChapterPath || previous.CreatedAt != annotation.CreatedAt
                            || previous.StartOffset != 0 || previous.EndOffset != 0
                            || previous.Fragment != PdfNoteStamp(previous))
                        {
                            context.UnsupportedCount++;
                            continue;
                        }
                        if (NotesEqual(previous.Note, annotation.Note)) continue;
                        if (annotation.UpdatedAt <= previous.UpdatedAt
                            || annotation.UpdatedAt > DateTimeOffset.UtcNow + DeviceClockTolerance)
                        {
                            context.UnsupportedCount++;
                            continue;
                        }
                        annotation.SelectedText = previous.SelectedText;
                    }
                    var content = annotation.Note.ReplaceLineEndings("\n").Trim();
                    var duplicate = pageNotes[(page, content)].FirstOrDefault(item => item.CreatedAt == annotation.CreatedAt);
                    if (duplicate is not null || !plannedNotes.Add((page, content, record.CreatedTime)))
                    {
                        if (duplicate is not null) unmatched.Remove(duplicate.Id);
                        if (previous is not null) context.UnsupportedCount++;
                        continue;
                    }
                    annotation.Fragment = PdfNoteStamp(annotation);
                    context.PdfImports.Add((annotation, previous));
                    continue;
                }

                // The low 16 bits are Kindle locations, never PDFium character offsets.
                // Only an explicit quotation with exactly one occurrence on the verified page can anchor a highlight.
                if (quote is null) { context.UnsupportedCount++; continue; }
                if (textPage != page)
                {
                    textPage = page;
                    try
                    {
                        pdf ??= new PdfDocumentService(_library.GetAbsoluteFilePath(edition.File));
                        text = pdf.ReadPageText(page, token);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                        or NotSupportedException or InvalidOperationException or ArgumentOutOfRangeException)
                    {
                        text = null;
                    }
                }
                if (text is null) { context.UnsupportedCount++; continue; }
                var start = text.IndexOf(quote, StringComparison.Ordinal);
                if (start < 0 || text.IndexOf(quote, start + 1, StringComparison.Ordinal) >= 0)
                {
                    context.UnsupportedCount++;
                    continue;
                }
                annotation.SelectedText = quote;
                annotation.StartOffset = start;
                annotation.EndOffset = start + quote.Length;
                if (!highlights.TryGetValue(page, out var ranges)) highlights[page] = ranges = [];
                if (ranges.FirstOrDefault(item => item.StartOffset == start && item.EndOffset == annotation.EndOffset
                    && item.SelectedText == quote) is { } match)
                {
                    unmatched.Remove(match.Id);
                    continue;
                }
                if (previous is not null || ranges.Any(item => PdfMarkup.Overlaps(item, annotation)))
                {
                    context.UnsupportedCount++;
                    continue;
                }
                ranges.Add(annotation);
                context.PdfImports.Add((annotation, null));
            }
        }
        finally { pdf?.Dispose(); }
        // Local-only items cannot be sent back to the PDF. Include them in the skipped total.
        context.UnsupportedCount += unmatched.Count + bookmarks.Count(item => !pages.Contains(PdfMarkup.Page(item.ChapterPath)));
        return context;
    }

    private static Guid PdfImportId(string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));

    private static bool TryPdfAnnotationPage(KindleAnnotationRecord record, int pageCount, out int page)
    {
        page = 0;
        if (record.Start < 0 || record.End < record.Start || record.End > int.MaxValue
            || (record.Start >> 16) != (record.End >> 16) || (record.Start >> 16) >= pageCount
            || record.CreatedTime is < 0 or > 253402300799999L
            || record.ModifiedTime < record.CreatedTime || record.ModifiedTime > 253402300799999L) return false;
        page = (int)(record.Start >> 16) + 1;
        return (record.Dataset, record.Type) switch
        {
            (2, KindleClippingType.Bookmark) => record.Start == record.End && (record.Start & 0xffff) == 2,
            (3, KindleClippingType.Note) => !string.IsNullOrWhiteSpace(record.NoteText),
            (1, KindleClippingType.Highlight) => true,
            _ => false
        };
    }

    private static bool TryReadPdfPayload(KindleAnnotationRecord record, out string? quote)
    {
        quote = null;
        try
        {
            using var document = JsonDocument.Parse(record.SerializedPayload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !MatchesShortPosition(root, "start_position", record.Start)
                || !MatchesShortPosition(root, "end_position", record.End)) return false;
            if (record.Dataset != 1) return true;
            if (!root.TryGetProperty("json_metadata", out var metadata)
                && !root.TryGetProperty("jsonMetadata", out metadata)) return false;
            using var nested = metadata.ValueKind == JsonValueKind.String ? JsonDocument.Parse(metadata.GetString()!) : null;
            if (nested is not null) metadata = nested.RootElement;
            if (metadata.ValueKind != JsonValueKind.Object) return false;
            foreach (var field in metadata.EnumerateObject())
            {
                if (field.Name is not ("highlight_text" or "highlightText")) continue;
                if (quote is not null || field.Value.ValueKind != JsonValueKind.String) return false;
                quote = field.Value.GetString();
            }
            return !string.IsNullOrWhiteSpace(quote);
        }
        catch (JsonException) { return false; }
    }

    private static bool MatchesShortPosition(JsonElement root, string field, long value)
    {
        // When the payload lacks positions the snapshot reader falls back to the database columns.
        // Otherwise reject numeric longPosition overriding a different packed shortPosition.
        if (!root.TryGetProperty(field, out var position)) return true;
        if (position.ValueKind != JsonValueKind.Object || !position.TryGetProperty("shortPosition", out var packed))
            return false;
        return packed.ValueKind switch
        {
            JsonValueKind.Number => packed.TryGetInt64(out var number) && number == value,
            JsonValueKind.String => long.TryParse(packed.GetString(), out var number) && number == value,
            _ => false
        };
    }

    // Page notes have no geometry. Keep only a digest of the last imported state in the
    // otherwise unused fragment so later Kindle edits cannot replace a local edit or clear.
    private static string PdfNoteStamp(ReaderAnnotation note) => "kindle-pdf-note:v1:" + Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            note.Id, note.ChapterPath, note.SelectedText, note.Note, note.Color, note.UnderlineStyle,
            note.Prefix, note.Suffix, note.CreatedAt, note.UpdatedAt
        })));
}

public sealed partial class ReaderDataService
{
    // The ordinary save operation is an unconditional upsert. Guard both first import and
    // subsequent note edits against concurrent changes made while reading the device.
    internal async Task<bool> TryImportKindlePdfAnnotationAsync(ReaderAnnotation item, ReaderAnnotation? previous,
        CancellationToken token)
    {
        using var lease = await AppDataProcessLock.AcquireAsync(_paths, token);
        await _databaseGate.WaitAsync(token);
        try
        {
            await using var connection = await OpenConnectionAsync(token);
            using var command = connection.CreateCommand();
            command.CommandText = previous is null ? """
                INSERT INTO ReaderAnnotations (Id, BookId, BookFileId, ChapterPath, Fragment, StartOffset, EndOffset,
                    SelectedText, Prefix, Suffix, Color, UnderlineStyle, Note, CreatedAt, UpdatedAt)
                VALUES ($id, $book, $file, $path, $fragment, $start, $end, $quote, '', '', $color, $style, $note, $created, $updated)
                ON CONFLICT(Id) DO NOTHING;
                """ : """
                UPDATE ReaderAnnotations SET Note=$note, UpdatedAt=$updated, Fragment=$fragment
                WHERE Id=$id AND BookId=$book AND BookFileId=$file AND ChapterPath=$path
                    AND StartOffset=$start AND EndOffset=$end AND SelectedText=$quote AND CreatedAt=$created
                    AND Color=$color AND UnderlineStyle=$style AND Prefix='' AND Suffix=''
                    AND Fragment=$oldFragment AND Note=$oldNote AND UpdatedAt=$oldUpdated;
                """;
            command.Parameters.AddWithValue("$id", item.Id.ToString());
            command.Parameters.AddWithValue("$book", item.BookId.ToString());
            command.Parameters.AddWithValue("$file", item.BookFileId.ToString());
            command.Parameters.AddWithValue("$path", item.ChapterPath);
            command.Parameters.AddWithValue("$fragment", (object?)item.Fragment ?? DBNull.Value);
            command.Parameters.AddWithValue("$start", item.StartOffset);
            command.Parameters.AddWithValue("$end", item.EndOffset);
            command.Parameters.AddWithValue("$quote", item.SelectedText);
            command.Parameters.AddWithValue("$color", item.Color);
            command.Parameters.AddWithValue("$style", item.UnderlineStyle);
            command.Parameters.AddWithValue("$note", item.Note);
            command.Parameters.AddWithValue("$created", item.CreatedAt.ToString("O"));
            command.Parameters.AddWithValue("$updated", item.UpdatedAt.ToString("O"));
            if (previous is not null)
            {
                command.Parameters.AddWithValue("$oldFragment", previous.Fragment!);
                command.Parameters.AddWithValue("$oldNote", previous.Note);
                command.Parameters.AddWithValue("$oldUpdated", previous.UpdatedAt.ToString("O"));
            }
            if (await command.ExecuteNonQueryAsync(token) != 1) return false;
            NotifyDataChanged(LocalDataChangeKind.Annotation);
            return true;
        }
        finally { _databaseGate.Release(); }
    }
}
