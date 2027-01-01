using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>Owned by one open book. UI-thread observations never read files or wait for SQLite.</summary>
public sealed class ReaderWordSession(ReaderDataService data, Guid bookId, Guid fileId,
    Action refresh, CancellationToken lifetime, Func<IDisposable?>? beginOperation = null,
    (long Generation, Guid Id)? readingEpoch = null, bool guardReset = false)
{
    private readonly ReadingWordSampler _sampler = new();
    private ReadingPace? _pace;
    private bool _loading;
    private long _pendingWords;
    private ReadingWordDelta _pendingSample;
    private Task? _saving;
    private CancellationTokenSource? _scan;
    private EpubReaderDocument? _countingDocument;
    private long[]? _remainingWords;
    private ReadingWordPage? _densityPage;
    private double _wordsPerPage;

    public bool HasPace => _pace is { AverageWordsPerMinute: > 0 };
    private bool Learning => !HasPace && _pendingSample.Words == 0;

    public async Task LoadAsync()
    {
        if (_loading || lifetime.IsCancellationRequested) return;
        _loading = true;
        try
        {
            using var operation = beginOperation?.Invoke();
            if (beginOperation is not null && operation is null) return;
            var prior = _pace;
            var pace = await Task.Run(() => data.GetReadingPaceAsync(lifetime), lifetime);
            if (lifetime.IsCancellationRequested || !ReferenceEquals(prior, _pace)) return;
            _pace = pace;
            refresh();
        }
        catch (Exception) { /* Statistics must not block book opening. Retry on the next save. */ }
        finally { _loading = false; }
    }

    public void Pause()
    {
        _sampler.Pause();
        _densityPage = null;
    }

    public void Observe(IReaderHost? host, bool forward = false)
    {
        if (lifetime.IsCancellationRequested || Page(host) is not { } page)
        {
            Pause();
            return;
        }
        Commit(_sampler.Observe(page, Environment.TickCount64, forward, Learning));
    }

    private static ReadingWordPage? Page(IReaderHost? host)
    {
        if (host is NativeReaderHost { BodyText: { } body, HasLoadedFootnoteFragment: false } epub)
        {
            var text = epub.GetVisiblePageTextRange() is { } range
                ? body.AsMemory(range.Start, range.End - range.Start) : default;
            return new(body, epub.CurrentPage, epub.CurrentPage + epub.ReadingPageStep, text);
        }
        if (host is NativePdfReaderHost pdf)
        {
            var spread = pdf.DisplayMode == PdfReaderDisplayMode.TwoPage;
            var first = spread ? (pdf.PageNumber - 1) / 2 * 2 + 1 : pdf.PageNumber;
            var second = spread && first < pdf.PageCount ? pdf.GetPageContent(first + 1)?.Text : null;
            return new(pdf, first, first + (spread ? 2 : 1), pdf.GetPageContent(first)?.Text.AsMemory() ?? default,
                second.AsMemory());
        }
        return null;
    }

    public ReadingWordDelta CaptureTurn() => _sampler.FinishPage(Environment.TickCount64, Learning);

    // The last page has no successor. An explicit turn past the end counts;
    // simply closing, pausing or previewing a one-page book does not.
    public void FinishBook(IReaderHost? host)
    {
        if (host is NativeReaderHost epub && (!epub.IsLayoutComplete || (epub.IsPaginated
            ? epub.CanTurn(1) : epub.GetScrollState().Ratio < 0.99))) return;
        Commit(CaptureTurn());
    }

    public void Commit(ReadingWordDelta delta)
    {
        if (delta.Words <= 0 || lifetime.IsCancellationRequested) return;
        if (delta.SampleMilliseconds > 0 && Learning) _pendingSample = delta;
        else _pendingWords += delta.Words;
        _ = FlushAsync();
    }

    // Keep sampled and unsampled words separate across overlapping saves or
    // transient failures. An accepted turn belongs to this file even on close.
    public Task FlushAsync() => _saving is { IsCompleted: false } pending ? pending : _saving = SaveAsync();

    private async Task SaveAsync()
    {
        if (_pendingWords == 0 && _pendingSample.Words == 0) return;
        using var operation = beginOperation?.Invoke();
        if (beginOperation is not null && operation is null) return;
        try
        {
            while (_pendingWords > 0 || _pendingSample.Words > 0)
            {
                if (_pendingSample is { Words: > 0 } sample)
                {
                    // Recheck before the first measurement: a sync or another
                    // reader may have supplied a weighted pace since opening.
                    var pace = await Task.Run(() => data.GetReadingPaceAsync());
                    var ms = pace.AverageWordsPerMinute > 0 ? 0 : sample.SampleMilliseconds;
                    await Task.Run(() => data.RecordReadingWordsAsync(bookId, fileId, sample.Words, ms,
                        readingEpoch: readingEpoch, guardReset: guardReset));
                    _pendingSample = default;
                    _pace = ms == 0 ? pace : new ReadingPace(sample.Words, ms, sample.Words);
                    if (!lifetime.IsCancellationRequested) refresh();
                }
                else
                {
                    var words = _pendingWords;
                    await Task.Run(() => data.RecordReadingWordsAsync(bookId, fileId, words, 0,
                        readingEpoch: readingEpoch, guardReset: guardReset));
                    _pendingWords -= words;
                }
            }
            if (_pace is null) await LoadAsync();
        }
        catch (Exception) { /* Retry the uncommitted increment on the next turn or close. */ }
    }

    public double? RemainingSeconds(IReaderHost? host, EpubReaderDocument? document, int chapter,
        int[] chapterPageCounts, bool allowBookScan = true)
    {
        if (_pace is not { AverageWordsPerMinute: > 0 } pace) return null;
        if (document is not null && host is NativeReaderHost epub && chapter >= 0 && chapter < document.Chapters.Count)
        {
            if (allowBookScan && !ReferenceEquals(document, _countingDocument) && !lifetime.IsCancellationRequested)
            {
                StopBookScan();
                _countingDocument = document;
                _remainingWords = null;
                _ = CountBookAsync(document);
            }
            if (ReferenceEquals(document, _countingDocument) && _remainingWords is { } totals)
            {
                var fraction = Math.Clamp(epub.CurrentTextOffset / (double)Math.Max(1, epub.BodyTextLength), 0, 1);
                var after = totals[chapter + 1];
                return ReadingWordSampler.RemainingSeconds(after + (totals[chapter] - after) * (1 - fraction),
                    pace.AverageWordsPerMinute);
            }
        }
        // Instant estimate during preparation, on battery saver and for PDF.
        // Never force a PDF text-index build just to draw a footer.
        if (Page(host) is not { } page) return null;
        if (_densityPage is not { } previous || !ReferenceEquals(previous.Chapter, page.Chapter) || previous != page)
        {
            _densityPage = page;
            var words = page.Words;
            if (words > 0) _wordsPerPage = words / (double)(page.Next - page.First);
        }
        if (_wordsPerPage <= 0) return null;
        long pagesLeft = host is NativePdfReaderHost pdf ? pdf.PageCount - page.First + 1 : 0;
        if (host is NativeReaderHost prose)
        {
            pagesLeft = prose.PageCount - page.First;
            for (var i = Math.Max(0, chapter + 1); i < chapterPageCounts.Length; i++)
                pagesLeft += chapterPageCounts[i];
        }
        return ReadingWordSampler.RemainingSeconds(_wordsPerPage * Math.Max(1, pagesLeft), pace.AverageWordsPerMinute);
    }

    public void StopBookScan()
    {
        if (_scan is null) return;
        _scan.Cancel();
        _scan = null;
        _countingDocument = null;
    }

    private async Task CountBookAsync(EpubReaderDocument document)
    {
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _scan = scan;
        var token = scan.Token;
        try
        {
            var totals = await Task.Run(async () =>
            {
                var result = new long[document.Chapters.Count + 1];
                var auxiliary = new HashSet<string>(document.AuxiliaryChapters.Select(Path.GetFullPath), StringComparer.Ordinal);
                for (var i = document.Chapters.Count - 1; i >= 0; i--)
                {
                    token.ThrowIfCancellationRequested();
                    result[i] = result[i + 1];
                    var path = document.Chapters[i];
                    if (auxiliary.Contains(Path.GetFullPath(path))) continue;
                    var text = await EpubBookContentService.ExtractPlainTextAsync(path, token);
                    result[i] += ReadingPace.CountWords(text);
                }
                return result;
            }, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_countingDocument, document)) return;
            _densityPage = null;
            _remainingWords = totals[0] > 0 ? totals : null;
            refresh();
        }
        catch (Exception) { /* Incomplete preparation or an unreadable chapter: keep the page estimate. */ }
        finally { if (ReferenceEquals(_scan, scan)) _scan = null; }
    }
}
