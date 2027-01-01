using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class KindleAnnotationSyncService
{
    internal static bool TryPdfState(byte[]? bytes, out int page)
    {
        var state = bytes is null ? null : KindleReadingSidecar.ParsePdf(bytes);
        page = state is null ? 0 : (int)state.Position;
        return page > 0;
    }

    private static async Task<KindleAnnotationSnapshot?> ReadPdfBookmarksAsync(KindleDevice device,
        IKindleDeviceService service, CancellationToken token)
    {
        try { return await service.ReadAnnotationSnapshotAsync(device, token); }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or IOException
            or UnauthorizedAccessException) { return null; }
    }

    // A short page number is not a YJ location. Only a native page-start bookmark from
    // the same live PDF identity supplies both halves of the location. Never derive the
    // long position from another page, a highlight, the PDF page index or the filename.
    internal static string? ResolvePdfLocator(KindleAnnotationSnapshot? snapshot, Guid id, int page, string current)
    {
        if (snapshot is null || id == Guid.Empty || page is < 1 or > 32768) return null;
        var uuid = id.ToString("D");
        var bookId = $"{uuid}-PDOC-{uuid}-0";
        var packed = ((page - 1) << 16) | 2;
        string? locator = null;
        foreach (var record in snapshot.Records)
        {
            if (record.Dataset != 2 || record.Start != packed || !string.Equals(record.Book.BookId, bookId,
                StringComparison.OrdinalIgnoreCase)) continue;
            if (record.Type != KindleClippingType.Bookmark || record.End != packed
                || !string.Equals(record.Book.Guid, uuid, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(record.Book.Asin, uuid, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(record.AnnotationId)) return null;
            try
            {
                using var doc = JsonDocument.Parse(record.SerializedPayload);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var type) || !type.ValueEquals("BOOKMARK")
                    || !root.TryGetProperty("position_type", out var kind)
                    || !(kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out var code) && code == 0
                        || kind.ValueKind == JsonValueKind.String && kind.ValueEquals("0")))
                    return null;
                foreach (var field in new[] { "start_position", "end_position" })
                {
                    if (!MatchesShortPosition(root, field, packed) || !root.TryGetProperty(field, out var point)
                        || !point.TryGetProperty("longPosition", out var value) || value.ValueKind != JsonValueKind.String)
                        return null;
                    var candidate = value.GetString();
                    if (!KindleReadingSidecar.ValidPdfLocator(candidate) || candidate == current
                        || locator is not null && locator != candidate) return null;
                    locator = candidate;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
        }
        return locator;
    }

    // Page numbers are portable only for the identical PDF. Recompute both hashes:
    // the root index is a scan optimization, not evidence of the current file contents.
    internal static async Task<(BookFile File, int PageCount)?> ResolvePdfEditionAsync(Book local, KindleDevice device,
        KindleBook book, IKindleDeviceService kindle, IBookLibraryService library, CancellationToken token)
    {
        const long limit = 512L * 1024 * 1024;
        if (BookFormatConversionPolicy.Normalize(book.Format) != "pdf" || book.Size is <= 0 or > limit
            || !book.RelativePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return null;
        var files = local.Files.Where(file => BookFormatConversionPolicy.Normalize(file.Format) == "pdf"
            && file.Size == book.Size && file.Sha256.Length == 64).ToArray();
        if (files.Length == 0) return null;
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var exported = await kindle.ExportBookAsync(device, book, temp.FullName, cancellationToken: token);
            if (new FileInfo(exported).Length != book.Size) return null;
            var hash = await Hashing.Sha256Async(exported, token);
            if (!string.IsNullOrEmpty(book.Sha256) && !string.Equals(hash, book.Sha256, StringComparison.OrdinalIgnoreCase))
                return null;
            var matches = files.Where(file => string.Equals(file.Sha256, hash, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) return null;
            var path = library.GetAbsoluteFilePath(matches[0]);
            if (!File.Exists(path) || new FileInfo(path).Length != book.Size || !string.Equals(hash,
                await Hashing.Sha256Async(path, token), StringComparison.OrdinalIgnoreCase)) return null;
            using var document = new PdfDocumentService(path);
            return (matches[0], document.PageCount);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
