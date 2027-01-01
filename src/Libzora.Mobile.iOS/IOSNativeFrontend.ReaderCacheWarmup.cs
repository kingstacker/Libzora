#if LIBZORA_SWIFT_UI
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using Libzora.Mobile;
using UIKit;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private const int MaxMobileWarmupBooks = 6;
    private static readonly TimeSpan ReaderCachePruneCooldown = TimeSpan.FromMinutes(3);

    private MobileReaderCacheWarmup _readerCacheWarmup = null!;
    private readonly MobileReaderWarmupCatalog _readerCacheCatalog = new(maximumBooks: MaxMobileWarmupBooks);
    private bool _readerCacheOpening;
    private bool _readerCacheForeground;
    private int _readerCacheMaintenance;
    private bool _readerFontCatalogWarmed;
    private CancellationTokenSource? _readerWarmupPlan;
    private long _lastReaderCachePruneTicks;
    private int _lastKnownLibraryBookCount = -1;
    private ReaderCacheMode? _lastReaderCacheMode;
    private CancellationTokenSource? _readerCachePruneCancellation;
    private Task _readerCachePrune = Task.CompletedTask;
    private bool _readerCacheWasReading;
    private long _pauseWarmupUntil;

    private async Task ApplyReaderCacheModeAsync()
    {
        _readerWarmupPlan?.Cancel();
        _readerCachePruneCancellation?.Cancel();
        await Task.WhenAll(_readerCachePrune, _readerCacheWarmup.PauseAsync());
        UpdateReaderCacheWarmupState();
        ScheduleReaderCachePrune();
    }

    private void PauseWarmupForMemoryWarning()
    {
        _pauseWarmupUntil = Environment.TickCount64 + 30_000;
        _readerWarmupPlan?.Cancel();
        _readerCacheWarmup.RequestPause();
    }

    private void InitializeReaderCacheWarmup()
    {
        _readerCacheWarmup = new MobileReaderCacheWarmup(PrewarmBookAsync, MaxMobileWarmupBooks);
        _readerCacheForeground = UIApplication.SharedApplication.ApplicationState == UIApplicationState.Active;
        _ = _readerCacheWarmup.SetEnabledAsync(_shell.Preferences.Current.PrecacheOnImport);
        UpdateReaderCacheWarmupState();
    }

    private void UpdateReaderCacheWarmupState()
    {
        if (_reader is not null) _readerCacheWasReading = true;
        if (!_readerCacheForeground || _reader is not null || _readerCacheOpening
            || Environment.TickCount64 < _pauseWarmupUntil || _readerCacheMaintenance > 0 || MobileDataCoordinator.IsRestartRequired)
        {
            _readerCachePruneCancellation?.Cancel();
            _readerCacheWarmup.RequestPause();
            return;
        }
        var budget = ReaderCachePruner.MobileBudget(_shell.Preferences.Current.ReaderCacheMode);
        var limit = MobileReaderWarmupCatalog.WarmupLimit(budget.MaximumBooks);
        _readerCacheWarmup.Enqueue(_readerCacheCatalog.PendingWithin(limit), replacePending: true);
        _readerCacheWarmup.Resume();
        if (_readerCacheWasReading)
        {
            _readerCacheWasReading = false;
            ScheduleReaderCachePrune();
        }
    }

    private void PlanLibraryReaderWarmup(IReadOnlyList<Book> books, IReadOnlyList<ReadingDashboardBook> reading)
    {
        // Resolving paths and probing every file must not block library.get or a
        // widget's first page. Only the latest shelf snapshot may replace the plan.
        _readerWarmupPlan?.Cancel();
        var plan = new CancellationTokenSource();
        _readerWarmupPlan = plan;
        _ = PrepareReaderWarmupPlanAsync(books, reading, plan);
    }

    private async Task PrepareReaderWarmupPlanAsync(IReadOnlyList<Book> books,
        IReadOnlyList<ReadingDashboardBook> reading, CancellationTokenSource plan)
    {
        var token = plan.Token;
        var preferences = _shell.Preferences.Current;
        var budget = ReaderCachePruner.MobileBudget(preferences.ReaderCacheMode);
        try
        {
            using var operation = MobileDataCoordinator.TryBeginOperation();
            if (operation is null || _readerCacheMaintenance > 0) return;
            var candidates = preferences.PrecacheOnImport
                ? await Task.Run(() => MobileReaderWarmupCatalog.SelectCandidates(books, reading,
                    DateTimeOffset.UtcNow, budget.MaximumBooks, budget.MaximumBytes,
                    preferences.LoadParagraphIndent, IsReaderCacheFilePresent, token), token)
                : Array.Empty<(Guid Id, string Version)>();
            if (token.IsCancellationRequested || _readerWarmupPlan != plan) return;
            // An older snapshot must not classify newly imported books as
            // orphans while the replacement plan is preparing them.
            if (!_readerCachePrune.IsCompleted)
            {
                _readerCachePruneCancellation?.Cancel();
                await _readerCachePrune;
                if (token.IsCancellationRequested || _readerWarmupPlan != plan) return;
            }
            _readerCacheCatalog.Update(candidates);
            UpdateReaderCacheWarmupState();
            ScheduleReaderCachePrune(books);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Prewarming is optional. A foreground open still validates the file.
        }
        finally
        {
            if (_readerWarmupPlan == plan) _readerWarmupPlan = null;
            plan.Dispose();
        }
    }

    private bool IsReaderCacheFilePresent(BookFile file)
    {
        try { return File.Exists(_shell.Modules.Library.Books.GetAbsoluteFilePath(file)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return false; }
    }

    private async Task PrewarmBookAsync(Guid bookId, CancellationToken token)
    {
        var version = _readerCacheCatalog.Version(bookId);
        var budget = ReaderCachePruner.MobileBudget(_shell.Preferences.Current.ReaderCacheMode);
        if (version is null || !_readerCacheCatalog.PendingWithin(MobileReaderWarmupCatalog.WarmupLimit(budget.MaximumBooks))
            .Contains(bookId)) return;
        try { await PrewarmBookCoreAsync(bookId, version, token).ConfigureAwait(false); }
        finally
        {
            // Even a failed preparation gets a single attempt per content
            // version. The entire bounded plan fits in one queue submission.
            if (!token.IsCancellationRequested) _readerCacheCatalog.Complete(bookId, version);
        }
    }

    /// <summary>
    /// Cancels background prewarming immediately without stalling a foreground
    /// book open, awaiting drain only if the background worker is touching the
    /// exact same book's extraction cache directory.
    /// </summary>
    private Task PauseReaderCacheWarmupForOpenAsync(Guid bookId)
    {
        _readerCachePruneCancellation?.Cancel();
        // The foreground open takes over preparing this version. Don't queue
        // the same extraction again as soon as the reader closes.
        _readerCacheCatalog.Complete(bookId, _readerCacheCatalog.Version(bookId));
        return Task.WhenAll(_readerCachePrune, _readerCacheWarmup.PauseAsync(bookId));
    }

    private async Task PrewarmBookCoreAsync(Guid bookId, string version, CancellationToken token)
    {
        // Give the shelf/import completion frame time to display and allow an
        // immediate foreground open to cancel this work before parsing starts.
        await Task.Delay(250, token).ConfigureAwait(false);
        if (_readerCacheCatalog.Version(bookId) != version) return;
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null) return;
        var modules = _shell.Modules;
        if (!_readerFontCatalogWarmed)
        {
            // The native reader asks for these catalogs too. Move their
            // one-time discovery off the first book's display/3D critical path.
            await modules.Library.Fonts.ListAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _ = SystemFontCatalog.CjkFonts;
            _ = SystemFontCatalog.LatinFonts;
            NativeReaderHost.WarmSharedFontLibrary();
            token.ThrowIfCancellationRequested();
            _readerFontCatalogWarmed = true;
        }
        await modules.Library.Books.InitializeAsync(token).ConfigureAwait(false);
        var book = await modules.Library.Books.GetBookAsync(bookId, token).ConfigureAwait(false);
        if (book is null) return;
        var positions = new List<ReaderProgressRow>();
        foreach (var candidate in book.Files.Where(IOSNativeBookLibraryPolicy.IsReadable))
            if (await modules.Reader.Data.GetProgressAsync(candidate.Id, token).ConfigureAwait(false) is { } position)
                positions.Add(position);
        var file = IOSNativeBookLibraryPolicy.MostRecentlyReadFile(book, positions)
            ?? new[] { "epub", "pdf", "azw3", "mobi", "txt" }.Select(format => book.Files.FirstOrDefault(candidate =>
                candidate.Format.Trim().TrimStart('.').Equals(format, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(candidate => candidate is not null);
        var budget = ReaderCachePruner.MobileBudget(_shell.Preferences.Current.ReaderCacheMode);
        if (file is null || file.Size > budget.MaximumBytes || _readerCacheCatalog.Version(bookId) != version
            || file.Format.Trim().TrimStart('.').ToLowerInvariant() is not ("epub" or "azw3" or "mobi" or "txt")) return;
        var sourcePath = modules.Library.Books.GetAbsoluteFilePath(file);
        if (!File.Exists(sourcePath)) return;
        var hash = string.IsNullOrWhiteSpace(file.Sha256)
            ? await Hashing.Sha256Async(sourcePath, token).ConfigureAwait(false) : file.Sha256;
        var format = file.Format.Trim().TrimStart('.').ToLowerInvariant();
        var epubPath = sourcePath;
        if (format != "epub")
        {
            var converted = await modules.Reader.FormatCache.PrepareEpubAsync(sourcePath, hash, format, token).ConfigureAwait(false);
            epubPath = converted.EpubPath;
        }
        // Safe versioned extraction/index is durable, unlike screen-specific
        // pagination. It removes whole-book disk work from subsequent opens.
        var document = await modules.Reader.Preparation.PrepareAsync(epubPath, hash, token).ConfigureAwait(false);
        if (_readerCacheCatalog.Version(bookId) != version || !_readerCacheCatalog.ShouldWarmChapter(bookId)) return;
        var progress = positions.FirstOrDefault(position => position.BookFileId == file.Id);
        var restored = progress is null ? null : ReaderResourcePolicy.RestoreProgress(document, progress);
        var readingChapters = document.Chapters
            .Where(path => !document.AuxiliaryChapters.Contains(path, StringComparer.Ordinal)).ToArray();
        if (document.Chapters.Count == 0) return;
        var targetPath = document.Chapters[Math.Clamp(restored?.ChapterIndex ?? 0, 0, document.Chapters.Count - 1)];
        var preferred = Array.IndexOf(readingChapters, targetPath);
        NativeReaderHost.PrewarmChapterContent(readingChapters,
            _shell.Preferences.Current.LoadParagraphIndent, token, Math.Max(0, preferred));
    }

    private async Task PauseReaderCacheMaintenanceAsync(bool discardPending = false)
    {
        Interlocked.Increment(ref _readerCacheMaintenance);
        _readerWarmupPlan?.Cancel();
        _readerCachePruneCancellation?.Cancel();
        await Task.WhenAll(_readerCachePrune, _readerCacheWarmup.PauseAsync());
        if (discardPending)
        {
            await _readerCacheWarmup.SetEnabledAsync(false);
            _readerCacheCatalog.SuppressCurrentPlan();
            _readerFontCatalogWarmed = false;
        }
    }

    private async Task ResumeReaderCacheMaintenanceAsync()
    {
        if (Interlocked.Decrement(ref _readerCacheMaintenance) == 0)
            await _readerCacheWarmup.SetEnabledAsync(_shell.Preferences.Current.PrecacheOnImport);
        UpdateReaderCacheWarmupState();
    }

    private void ScheduleReaderCachePrune(IReadOnlyList<Book>? books = null)
    {
        if (!_readerCacheForeground || _reader is not null || _readerCacheOpening || _readerCacheMaintenance > 0
            || MobileDataCoordinator.IsRestartRequired || !_readerCachePrune.IsCompleted) return;
        var mode = _shell.Preferences.Current.ReaderCacheMode;
        if (_lastReaderCacheMode == mode && (books is null || books.Count == _lastKnownLibraryBookCount)
            && Environment.TickCount64 - _lastReaderCachePruneTicks < ReaderCachePruneCooldown.TotalMilliseconds) return;
        _readerCachePruneCancellation = new CancellationTokenSource();
        _readerCachePrune = PruneReaderCacheWhenIdleAsync(books, mode, _readerCachePruneCancellation.Token);
    }

    private async Task PruneReaderCacheWhenIdleAsync(IReadOnlyList<Book>? books, ReaderCacheMode mode, CancellationToken token)
    {
        var paths = _shell.Modules.Paths;
        try
        {
            // Count the newly warmed files in this pass and avoid competing for disk I/O.
            await _readerCacheWarmup.WaitForIdleAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            using var operation = MobileDataCoordinator.TryBeginOperation();
            if (operation is null || paths != _shell.Modules.Paths || _readerCacheMaintenance > 0
                || _reader is not null || _readerCacheOpening) return;
            await Task.Run(() =>
            {
                var options = ReaderCachePruner.MobileBudget(mode);
                if (books is not null)
                {
                    var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var book in books)
                    {
                        token.ThrowIfCancellationRequested();
                        foreach (var file in book.Files) hashes.Add(file.Sha256);
                    }
                    // A missing SHA is computed on open and cannot be classified as an orphan.
                    if (hashes.All(hash => hash is { Length: 64 }))
                        options = options with { KnownBookHashes = hashes };
                }
                ReaderCachePruner.Prune(paths, options, token);
            }, token);
            if (books is not null) _lastKnownLibraryBookCount = books.Count;
            _lastReaderCacheMode = mode;
            _lastReaderCachePruneTicks = Environment.TickCount64;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { /* Background cache pruning is best-effort. */ }
        finally
        {
            _readerCachePruneCancellation?.Dispose();
            _readerCachePruneCancellation = null;
        }
    }
}
#endif
