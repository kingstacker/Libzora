using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class KindleAnnotationSyncService
{
    // Progress is independent of the annotations DB: several firmwares expose only .sdr.
    public Task<KindleReadingPlan> AnalyzeReadingAsync(KindleDevice device, IReadOnlyList<KindleBook> books,
        IKindleDeviceService service, CancellationToken token = default) =>
        ReconcileReadingAsync(device, books, service, null, [], token);

    public Task<KindleReadingPlan> SynchronizeReadingAsync(KindleDevice device, IReadOnlyList<KindleBook> books,
        IKindleDeviceService service, KindleReadingPlan reviewed, IReadOnlyList<KindleBook> newlyImported,
        CancellationToken token = default) => ReconcileReadingAsync(device, books, service, reviewed, newlyImported, token);

    private async Task<KindleReadingPlan> ReconcileReadingAsync(KindleDevice device, IReadOnlyList<KindleBook> books,
        IKindleDeviceService service, KindleReadingPlan? reviewed, IReadOnlyList<KindleBook> newlyImported,
        CancellationToken token)
    {
        var changes = new List<KindleReadingChange>();
        var updates = new List<KindleReadingIndexUpdate>();
        // Read once per pass, never reuse the preview's native bookmark snapshot on apply.
        Task<KindleAnnotationSnapshot?>? pdfSnapshot = null;
        if (device.Profile.Family != ReaderDeviceFamily.Kindle || string.IsNullOrWhiteSpace(device.Identity)
            || !books.Any(SupportsReadingState)) return new(changes);
        var matches = BookLibraryComparer.Compare(await _library.GetLibraryMatchRecordsAsync(token), books).Matches ?? [];
        var byPath = books.ToLookup(book => NormalizeDevicePath(book.RelativePath), StringComparer.OrdinalIgnoreCase);
        var approved = reviewed?.Books.ToDictionary(b => b.DevicePath, StringComparer.OrdinalIgnoreCase);
        var imports = newlyImported.Select(b => NormalizeDevicePath(b.RelativePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var eligible = BuildUnambiguousPairs(matches)
            .Select(pair => (Path: NormalizeDevicePath(pair.DeviceRelativePath), pair.LocalBookId))
            .Where(pair => byPath[pair.Path].Count() == 1 && SupportsReadingState(byPath[pair.Path].First())
                && (approved is null || approved.ContainsKey(pair.Path) || imports.Contains(pair.Path)))
            .ToArray();
        IReadOnlyDictionary<KindleBook, byte[]>? batch = null;
        for (var i = 0; i < eligible.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            // Bound peak memory even if every state file is at the maximum size.
            const int batchSize = 32;
            if (i % batchSize == 0 && device.Transport is KindleTransport.Mtp or KindleTransport.Wpd
                && service is IKindleReadingBatch portable)
            {
                var group = eligible.Skip(i).Take(batchSize).Select(pair => byPath[pair.Path].First()).ToArray();
                batch = await portable.ReadReadingStatesAsync(device, group, token);
            }
            var (path, bookId) = eligible[i];
            var book = byPath[path].First();
            var previous = approved?.GetValueOrDefault(path);
            byte[]? bytes;
            try
            {
                bytes = batch is null ? await service.ReadReadingStateAsync(device, book, token) : batch.GetValueOrDefault(book);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException)
            {
                bytes = [];
            }
            if (bytes is null && previous is null) continue;
            var localBook = await _library.GetBookAsync(bookId, token);
            if (localBook is null) continue;
            var format = BookFormatConversionPolicy.Normalize(book.Format);
            var pdf = format == "pdf";
            var files = ReaderBookSelectionPolicy.GetSupportedFiles(localBook.Files)
                .Where(file => file.Format.Equals("pdf", StringComparison.OrdinalIgnoreCase) == pdf).ToArray();
            if (files.Length == 0) continue;
            var source = ReadingSource(device, book);
            KindleReadingChange Skipped() => new(localBook.Id, localBook.Title, path, files[0].Id,
                source, string.Empty, null, null, null, 0, true);
            if (bytes is null) { changes.Add(Skipped()); continue; }
            var state = pdf ? KindleReadingSidecar.ParsePdf(bytes) : KindleReadingSidecar.Parse(bytes, format == "mobi");
            if (state is null) { changes.Add(Skipped()); continue; }
            var sidecarId = book.PdfSidecarId;
            var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
            if (previous is not null && (previous.Fingerprint != fingerprint || previous.BookId != localBook.Id
                || previous.SourceId != source))
            {
                changes.Add(Skipped());
                continue;
            }

            var pageCount = 0;
            if (pdf)
            {
                if (sidecarId is null || sidecarId == Guid.Empty ||
                    await ResolvePdfEditionAsync(localBook, device, book, service, _library, token) is not { } edition
                    || state.Position > edition.PageCount)
                {
                    changes.Add(Skipped());
                    continue;
                }
                files = [edition.File];
                pageCount = edition.PageCount;
            }
            ReaderProgressRow? local = null;
            foreach (var file in files)
            {
                var candidate = await _readerData.GetProgressAsync(file.Id, token);
                if (candidate is not null && (local is null || candidate.UpdatedAt > local.UpdatedAt)) local = candidate;
            }
            var target = local?.BookFileId ?? files[0].Id;
            // A mount point or a generic MTP model can be reused by another physical
            // reader. Never join two distinct index IDs solely on such a weak alias.
            var transport = string.IsNullOrWhiteSpace(device.VolumeSerial)
                || device.VolumeSerial.Equals(device.RootPath, StringComparison.OrdinalIgnoreCase)
                || device.VolumeSerial.StartsWith("mtp:model:", StringComparison.OrdinalIgnoreCase)
                ? source : ReadingSource(device, book, physical: true);
            var saved = await _readerData.GetKindleBaselineAsync(target, source, transport, token);
            var counter = saved?.CounterId ?? source;
            // Retain the original counter owner if a preferred EPUB was added to the book
            // after the first import. The display edition and counter owner need not coincide.
            var timeFile = files[0].Id;
            long known = 0;
            if (state.Milliseconds > 0)
            {
                foreach (var file in files)
                {
                    var prior = await _readerData.GetKindleReadingMillisecondsAsync(file.Id, counter, token);
                    if (prior <= known) continue;
                    known = prior;
                    timeFile = file.Id;
                }
            }
            if (previous is not null && previous.TimeFileId != timeFile) { changes.Add(Skipped()); continue; }
            var delta = Math.Max(0, state.Milliseconds - known);
            var proposed = new KindleReadingChange(localBook.Id, localBook.Title, path, timeFile,
                source, fingerprint, local, null, null, delta, false) { ImportOnly = state.ImportOnly };
            KindleReadingChange change;
            if (pdf)
            {
                var page = (int)state.Position;
                var progress = pageCount == 1 ? 100 : 100d * (page - 1) / (pageCount - 1);
                var point = new ReaderProgressRow(localBook.Id, target, $"pdf:page:{page}", null,
                    page - 1, 0, progress, 0, state.UpdatedAt);
                var id = sidecarId!.Value;
                var targetPage = local is null ? 0 : PdfMarkup.Page(local.ChapterPath);
                string? locator = null;
                if (targetPage > 0 && targetPage <= Math.Min(pageCount, 32768) && targetPage != page
                    && local!.ChapterIndex == targetPage - 1)
                {
                    pdfSnapshot ??= ReadPdfBookmarksAsync(device, service, token);
                    locator = ResolvePdfLocator(await pdfSnapshot, id, targetPage, state.PdfLocator!);
                }
                proposed = proposed with
                {
                    Edition = KindleAnnotationBookTextCache.Hash(["pdf-v1", files[0].Sha256.ToUpperInvariant(), id.ToString("N")]),
                    PdfTargetLocator = locator,
                    ImportOnly = locator is null
                };
                change = DecidePosition(proposed, state, pageCount + 1L, saved, book, point,
                    locator is null ? null : targetPage);
            }
            else
            {
                var raw = await ReadDeviceBookTextAsync(device, book, service, approved is null, token,
                    localFallbackPath: approved is null ? ResolveMatchingLocalKindleFile(localBook, book) : null);
                // A hybrid MOBI can carry an independent KF8 stream. A valid byte in
                // that stream is not evidence that it is a MOBI6 reader location.
                if (raw is null || format == "mobi" && raw.UnassembledText is not null
                    || state.MobiId is { } id && id != raw.UniqueId)
                {
                    changes.Add(Skipped());
                    continue;
                }
                var chapters = approved is null
                    ? await GetCachedChaptersAsync(localBook, target, token)
                    : await ReadReaderChaptersAsync(localBook, token, target);
                pageCount = chapters.Count;
                proposed = proposed with { Edition = EditionFingerprint(raw, files.Single(file => file.Id == target)) };
                var incoming = state.Position == 0 && state.UpdatedAt == DateTimeOffset.UnixEpoch
                    ? null : MapKindlePoint(raw, state, chapters, local);
                var outgoing = state.ImportOnly ? null : MapComputerPoint(raw, chapters, local);
                // A MOBI position must identify a unique point in the active device text.
                if (format == "mobi")
                {
                    if (outgoing is { } textPosition) outgoing = raw.MobiResumePoint(textPosition);
                    else proposed = proposed with { ImportOnly = true };
                }
                change = DecidePosition(proposed, state, chapters.Count == 0 ? 0 : raw.Text.LongLength,
                    saved, book, incoming, outgoing);
                // For time, require an exact file, a verified baseline, or a unique text mapping.
                if (change.KindleProgress is null && !change.CanUseComputer && change.Baseline is null
                    && !(book.Sha256.Length == 64 && files.Any(f => string.Equals(f.Sha256, book.Sha256, StringComparison.OrdinalIgnoreCase))))
                    change = change with { AdditionalMilliseconds = 0 };
            }
            if (reviewed is not null)
            {
                if (change.IsConflict) change = change.Resolve(previous?.Choice ?? KindleProgressChoice.Skip);
                // Only new imports can enter without a reviewed plan, and only as pulls.
                if (previous is null ? local is not null || change.ExportPosition.HasValue
                    : !SameReviewedAction(previous.IsConflict ? previous.Resolve(KindleProgressChoice.Skip) : previous, change))
                {
                    changes.Add(Skipped());
                    continue;
                }
                if (change.HasChanges)
                {
                    // The batch may have been read before other books were processed.
                    var fresh = await service.ReadReadingStateAsync(device, book, token);
                    if (fresh is null || !fresh.AsSpan().SequenceEqual(bytes) || pdf && book.PdfSidecarId != sidecarId
                        || await _readerData.GetProgressAsync(target, token) != local)
                    {
                        changes.Add(Skipped());
                        continue;
                    }
                }
                var settled = local;
                if (change.Import is { } incoming)
                {
                    incoming = incoming with { UpdatedAt = ImportTime(incoming.UpdatedAt, local) };
                    if (!await _readerData.ApplyKindleProgressAsync(incoming, local, source, pageCount, token))
                    {
                        changes.Add(Skipped());
                        continue;
                    }
                    settled = incoming;
                }
                else if (change.ExportPosition is { } export && local is not null)
                {
                    if (pdf && ResolvePdfLocator(await ReadPdfBookmarksAsync(device, service, token),
                        sidecarId!.Value, checked((int)export), state.PdfLocator!) != change.PdfTargetLocator)
                    {
                        changes.Add(Skipped());
                        continue;
                    }
                    var updated = state.ReplacePosition(bytes, export, local.UpdatedAt,
                        confirmed: true, pdfLocator: change.PdfTargetLocator);
                    await service.WriteReadingStateAsync(device, book, bytes, updated, token);
                    var readback = await service.ReadReadingStateAsync(device, book, token);
                    if (readback is null || !readback.AsSpan().SequenceEqual(updated) || pdf && book.PdfSidecarId != sidecarId)
                        throw new IOException(UiText.Get("Kindle 阅读记录已变化，请重新检测。"));
                }
                if (change.AdditionalMilliseconds > 0)
                {
                    var added = await _readerData.ImportKindleReadingTimeAsync(localBook.Id, change.TimeFileId,
                        counter, state.Milliseconds, state.Words, token);
                    change = change with { AdditionalMilliseconds = added };
                }
                if (settled is not null && !change.PositionSkipped &&
                    (change.Import is not null || change.ExportPosition.HasValue || change.NeedsBaseline))
                {
                    var revision = Math.Max(change.Baseline?.SyncRevision ?? 0,
                        change.DeviceBaseline is { SyncRevision: > 0 and < long.MaxValue } prior ? prior.SyncRevision : 0);
                    var next = new KindleReadingBaseline(change.ExportPosition ?? state.Position,
                        PositionFingerprint(settled), change.Edition, revision + 1, DateTimeOffset.UtcNow,
                        Math.Clamp(settled.ProgressPercent, 0, 100));
                    if (!await _readerData.SaveKindleBaselineAsync(settled, source, transport, counter, next, token))
                    {
                        changes.Add(Skipped() with { AdditionalMilliseconds = change.AdditionalMilliseconds });
                        continue;
                    }
                    if (book.ReadingDeviceId != Guid.Empty) updates.Add(new(book, change.DeviceBaseline, next));
                }
            }
            if (change.HasChanges || change.PositionSkipped || change.LocalOnly) changes.Add(change);
        }
        var result = new KindleReadingPlan(changes);
        if (updates.Count == 0) return result;
        try
        {
            if (await service.SaveReadingIndexAsync(device, updates, token))
            {
                foreach (var update in updates) update.Book.ReadingSync = update.Value;
                return result;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            // Local verified baselines survive failures to write the portable copy.
        }
        return result with { IndexWriteFailed = true };
    }

    public static bool SupportsReadingState(KindleBook book) =>
        BookFormatConversionPolicy.Normalize(book.Format) is "azw3" or "mobi" or "pdf";

    private static Guid ReadingSource(KindleDevice device, KindleBook book, bool physical = false)
    {
        // Do not put a hardware serial or book path in statistics or cloud counters.
        var identity = physical || book.ReadingDeviceId == Guid.Empty ? device.Identity : book.ReadingDeviceId.ToString("N");
        var path = KindleDeviceIndex.NormalizeKey(book.RelativePath, device.Profile.BooksDirectory);
        var key = $"libzora/kindle-reading/v1\0{identity}\0{path.Normalize().ToUpperInvariant()}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }
}
