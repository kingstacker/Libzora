using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    private const int MiB = 1024 * 1024;
    private bool _hiddenPeer;
    private bool _backgrounded;
    private long _warmupPausedUntil;
    private bool SuspendCacheWarmup => _backgrounded || Environment.TickCount64 < _warmupPausedUntil;
    private bool AllowRasterCache => !_hiddenPeer && !_backgrounded;
    public ReaderCacheMode ReadingCacheMode { get; private set; }

    public void SetCacheMode(ReaderCacheMode mode)
    {
        if (_disposed) return;
        if (!Enum.IsDefined(mode)) mode = ReaderCacheMode.Smart;
        var mobile = UseCachedScrollRendering || OperatingSystem.IsIOS();
        NativeReaderChapterContentCache.Shared.SetBudget(mode switch
        {
            ReaderCacheMode.Compact => 3 * MiB,
            ReaderCacheMode.Performance => 8 * MiB,
            _ => (mobile ? 5 : 7) * MiB
        });
        PaginatedPreloadMaximumWeight = mode switch
        {
            ReaderCacheMode.Compact => 6 * MiB,
            ReaderCacheMode.Performance => PaginatedPreloadBudget,
            _ => (mobile ? 10 : 14) * MiB
        };
        if (ReadingCacheMode == mode) return;
        ReadingCacheMode = mode;
        ReleaseCachedPixels();
        _pagePixels = null;
        if (_content is null) return;
        ReleaseSpeculativeLayouts();
        TrimDecodedImages(DecodedImageBudget);
        if (_settings.MangaMode) PrefetchVisibleImages();
        SchedulePaginatedPreload();
        InvalidateVisual();
    }

    // Desktop's two live surfaces swap roles. Only the visible side owns spare
    // rasters. The peer keeps its installed layout and live boundary bitmap.
    internal void SetHiddenPeer(bool hidden)
    {
        if (_disposed || _hiddenPeer == hidden) return;
        _hiddenPeer = hidden;
        if (hidden) ReleaseCachedPixels();
        else
        {
            _bitmapDirty = true;
            InvalidateVisual();
        }
    }

    private void ReleaseCachedPixels()
    {
        ClearPaginatedPixels();
        RetireScrollTiles();
    }

    private void ReleaseSpeculativeLayouts()
    {
        CancelImagePrefetch();
        ClearMangaImages();
        _previousChapterPreviewCts?.Cancel();
        // A worker already adopted by foreground navigation is no longer
        // speculative. Keep it, any in-progress drag and live scroll runways.
        ++_paginatedPreloadGeneration;
        _paginatedWork?.Cancellation.Cancel();
        _paginatedWork = null;
        _paginatedAttemptedIdentities.Clear();
        _paginatedChapters.RemoveAll(entry => entry.Identity != _chapterDragIdentity);
        lock (_continuousHeightCacheGate) _continuousHeightCache.Clear();
        if (_layout is not null && _fontLibrary is not null) RetainInstalledLayoutFonts();
    }

    public static void TrimSharedReaderCaches(bool clearAll)
    {
        TrimDecodedImages(clearAll ? 0 : 4 * MiB);
        NativeReaderChapterContentCache.Shared.Trim(clearAll ? 0 : MiB);
        if (clearAll)
        {
            lock (PageCountCacheLock) PageCountCache.Clear();
        }
    }

    /// <summary>UI thread only. Never cancel navigation, TTS, or the visible chapter's composition.</summary>
    public void TrimReaderCaches(bool backgrounded)
    {
        if (_disposed) return;
        _backgrounded |= backgrounded;
        if (!backgrounded) _warmupPausedUntil = Environment.TickCount64 + 30_000;
        ReleaseCachedPixels();
        ReleaseSpeculativeLayouts();
        TrimSharedReaderCaches(clearAll: true);
        if (!_backgrounded && _settings.MangaMode) PrefetchVisibleImages();
        if (_backgrounded && _bitmap is { } retired)
        {
            _bitmap = null;
            _bitmapDirty = true;
            Dispatcher.UIThread.Post(retired.Dispose, DispatcherPriority.ApplicationIdle);
        }
    }

    public void ResumeReaderCaches()
    {
        if (_disposed || !_backgrounded) return;
        _backgrounded = false;
        InvalidateVisual();
        if (SuspendCacheWarmup && !_settings.MangaMode) return;
        SchedulePaginatedPreload();
        PreloadPreviousContinuousChapter();
        PrefetchVisibleImages();
    }
}
