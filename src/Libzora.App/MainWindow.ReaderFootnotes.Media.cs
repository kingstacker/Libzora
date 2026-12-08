using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace Libzora;

/// <summary>
/// Asynchronous figure and table preview resolution and bounded bitmap cache
/// for desktop reader reference popovers.
/// </summary>
public partial class MainWindow
{
    private readonly record struct DesktopFootnoteMediaTarget(
        string ChapterPath,
        string Fragment,
        string? ImagePath,
        int TableBlockIndex,
        string? CaptionText);

    private bool TryResolveCurrentChapterFootnoteMedia(string href, out DesktopFootnoteMediaTarget target)
    {
        target = default;
        if (_readerDocument is null
            || CurrentReaderHost is not NativeReaderHost nativeHost
            || !Uri.TryCreate(href, UriKind.Absolute, out var uri)
            || !uri.IsFile
            || string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var path = Path.GetFullPath(uri.LocalPath);
        if (!IsPathInside(_readerDocument.RootPath, path))
        {
            return false;
        }

        var currentChapter = nativeHost.LoadedChapterPath is { Length: > 0 } loaded
            ? Path.GetFullPath(loaded)
            : (_readerChapterIndex >= 0 && _readerChapterIndex < _readerDocument.Chapters.Count
                ? Path.GetFullPath(_readerDocument.Chapters[_readerChapterIndex])
                : null);
        if (currentChapter is null
            || !string.Equals(
                path,
                currentChapter,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        var fragment = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        if (string.IsNullOrWhiteSpace(fragment)
            || !nativeHost.TryGetFragmentMediaTarget(
                fragment,
                out _,
                out _,
                out var imagePath,
                out var tableBlockIndex,
                out var captionText))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(imagePath))
        {
            var resolvedImage = Path.GetFullPath(imagePath);
            if (!IsPathInside(_readerDocument.RootPath, resolvedImage) || !File.Exists(resolvedImage))
            {
                imagePath = null;
            }
            else
            {
                imagePath = resolvedImage;
            }
        }
        else
        {
            imagePath = null;
        }

        if (imagePath is null && tableBlockIndex < 0)
        {
            return false;
        }

        target = new DesktopFootnoteMediaTarget(
            currentChapter,
            fragment,
            imagePath,
            tableBlockIndex,
            captionText);
        return true;
    }

    private async Task ShowReaderMediaFootnoteHoverAsync(
        string href,
        string? directText,
        DesktopFootnoteMediaTarget mediaTarget,
        Point? placementPoint)
    {
        if (CurrentReaderHost is not NativeReaderHost nativeHost)
        {
            return;
        }

        if (OperatingSystem.IsWindows() && GetCursorPos(out var cursor))
        {
            _readerFootnoteAnchorScreenPoint = new PixelPoint(cursor.X, cursor.Y);
        }

        var sequence = ++_readerFootnoteHoverSequence;
        CancelReaderFootnotePreview();
        var previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(ReaderToken);
        _readerFootnotePreviewCancellation = previewCancellation;
        var token = previewCancellation.Token;

        var caption = !string.IsNullOrWhiteSpace(directText) ? directText : mediaTarget.CaptionText;
        var isTable = mediaTarget.TableBlockIndex >= 0;
        var view = CurrentReaderHost?.View as Control;
        var vw = view is { Bounds.Width: > 0 } ? view.Bounds.Width : 900d;
        var maxPopupWidth = Math.Clamp(vw * 0.62, 320, Math.Min(560, Math.Max(320, vw - 48)));
        var targetTableWidth = Math.Max(360d, maxPopupWidth - 30);

        var cacheKey = isTable
            ? $"tbl:{mediaTarget.ChapterPath}:{mediaTarget.TableBlockIndex}:{CurrentReaderAppearance.Theme}:{_readerLayout.FontScale:F2}:{_readerLayout.LineHeight:F2}:{_readerLayout.FontFamily}:{(int)Math.Round(targetTableWidth)}"
            : $"img:{mediaTarget.ImagePath}";

        WriteableBitmap? bitmap = null;
        var renderScale = 1.0;
        var createdUncached = false;

        if (_readerFootnoteMediaCache.TryGetValue(cacheKey, out var cached))
        {
            bitmap = cached.Bitmap;
            renderScale = cached.RenderScale;
        }
        else
        {
            try
            {
                if (isTable)
                {
                    var rendered = await nativeHost.RenderTablePreviewBitmapAsync(
                        mediaTarget.TableBlockIndex,
                        targetTableWidth,
                        token);
                    if (rendered is not null)
                    {
                        bitmap = rendered.Value.Bitmap;
                        renderScale = rendered.Value.RenderScale;
                        createdUncached = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(mediaTarget.ImagePath))
                {
                    bitmap = await nativeHost.DecodeImagePreviewAsync(
                        mediaTarget.ImagePath,
                        maxDimension: 1200,
                        token);
                    createdUncached = bitmap is not null;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                bitmap = null;
            }
        }

        if (sequence != _readerFootnoteHoverSequence
            || token.IsCancellationRequested
            || !ReferenceEquals(CurrentReaderHost, nativeHost))
        {
            if (createdUncached)
            {
                bitmap?.Dispose();
            }
            return;
        }

        if (createdUncached && bitmap is not null)
        {
            CacheReaderFootnoteMedia(cacheKey, bitmap, renderScale);
        }

        _readerFootnoteHref = href;
        ShowReaderFootnotePopup(
            caption ?? string.Empty,
            placementPoint,
            bitmap,
            renderScale,
            isTable);
    }

    private void CancelReaderFootnotePreview()
    {
        var previous = Interlocked.Exchange(ref _readerFootnotePreviewCancellation, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private void CacheReaderFootnoteMedia(string key, WriteableBitmap bitmap, double renderScale)
    {
        if (_readerFootnoteMediaCache.TryGetValue(key, out var existing))
        {
            if (!ReferenceEquals(ReaderFootnoteImage.Source, existing.Bitmap))
            {
                existing.Bitmap.Dispose();
            }
            _readerFootnoteMediaCacheOrder.Remove(key);
        }

        _readerFootnoteMediaCache[key] = (bitmap, renderScale);
        _readerFootnoteMediaCacheOrder.Add(key);

        while (_readerFootnoteMediaCacheOrder.Count > MaxReaderFootnoteMediaCacheEntries)
        {
            var evictIndex = -1;
            for (var i = 0; i < _readerFootnoteMediaCacheOrder.Count - 1; i++)
            {
                var candidateKey = _readerFootnoteMediaCacheOrder[i];
                if (_readerFootnoteMediaCache.TryGetValue(candidateKey, out var candidate)
                    && !ReferenceEquals(ReaderFootnoteImage.Source, candidate.Bitmap))
                {
                    evictIndex = i;
                    break;
                }
            }

            if (evictIndex < 0)
            {
                break;
            }

            var evictKey = _readerFootnoteMediaCacheOrder[evictIndex];
            _readerFootnoteMediaCacheOrder.RemoveAt(evictIndex);
            if (_readerFootnoteMediaCache.Remove(evictKey, out var evicted))
            {
                evicted.Bitmap.Dispose();
            }
        }
    }

    private void ClearReaderFootnoteMediaCache()
    {
        CancelReaderFootnotePreview();
        if (ReaderFootnoteImage is not null)
        {
            ReaderFootnoteImage.Source = null;
        }
        if (ReaderFootnoteMediaBorder is not null)
        {
            ReaderFootnoteMediaBorder.IsVisible = false;
        }
        foreach (var entry in _readerFootnoteMediaCache.Values)
        {
            entry.Bitmap.Dispose();
        }
        _readerFootnoteMediaCache.Clear();
        _readerFootnoteMediaCacheOrder.Clear();
    }
}
