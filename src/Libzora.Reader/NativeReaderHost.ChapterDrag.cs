using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    // Exactly one transient incoming sheet during an interactive boundary
    // gesture. Keep the live page/snapshot, offsets and overlays untouched.
    private WriteableBitmap? _chapterDragBitmap;

    private PaginatedIdentity? _chapterDragIdentity;

    public bool CanPreviewChapterDrag(int direction) =>
        // The single-sheet drag bitmap cannot represent a fitted manga pair.
        // Keep release-to-turn behavior instead of previewing the wrong chapter.
        CanPreloadPaginatedChapter && !(IsSpread && _settings.MangaMode) && !_composePending && !HasLoadedFootnoteFragment
        && _layout is { Pages.Count: > 0 } && !CanTurn(direction)
        && (direction == 1 ? _layout.IsComplete : direction == -1 && _pageIndex == 0)
        && _paginatedNeighbors is { } neighbors && neighbors.Center == _content?.ChapterPath
        && (direction > 0 ? neighbors.Next : neighbors.Previous) is { } target
        && _paginatedChapters.Any(entry => entry.Identity.Path == target.Path);

    public bool IsChapterDragPreviewCurrent(int direction) =>
        _chapterDragBitmap is not null && _chapterDragIdentity is { } identity
        && CanPreviewChapterDrag(direction)
        && identity.Path == (direction > 0 ? _paginatedNeighbors!.Next : _paginatedNeighbors!.Previous)?.Path
        && identity.SourceMatches();

    /// <summary>
    /// Show a prepared neighbor under the outgoing sheet, but never navigate
    /// from a drag. On a miss the caller can still turn normally on release.
    /// </summary>
    public bool TryBeginChapterDragPreview(int direction)
    {
        if (_chapterDragBitmap is not null || !CanPreviewChapterDrag(direction)) return false;
        var target = (direction > 0 ? _paginatedNeighbors!.Next : _paginatedNeighbors!.Previous)!;
        var (width, height) = ResolveComposeViewportSize();
        var identity = GetPaginatedIdentity(target.Path, _settings, width, height, _showVerticalDebugBoxes, target.Fragments);
        var entry = _paginatedChapters.FirstOrDefault(item => item.Identity == identity
            && CoversPaginatedDestination(item, direction > 0, null, null));
        if (entry?.Layout is not { Pages.Count: > 0 } layout) return false;
        var index = direction > 0 ? 0 : layout.Pages.Count - 1;
        index -= index % PageStep;
        if (IsSpread && !layout.IsComplete && index + 1 >= layout.Pages.Count) return false;

        var scale = CurrentScaling;
        var w = (int)Math.Ceiling(Bounds.Width * scale);
        var h = (int)Math.Ceiling(Bounds.Height * scale);
        if (w < 1 || h < 1 || (long)w * h > 6 * 1024 * 1024) return false;
        WriteableBitmap? bitmap = null;
        try
        {
            bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
                PixelFormats.Bgra8888, AlphaFormat.Premul);
            using var frame = bitmap.Lock();
            using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul),
                frame.Address, frame.RowBytes);
            if (surface is null) return false;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Scale((float)scale);
            // Never paint outgoing selection, search or resume markers against
            // another chapter's text offsets, but do paint annotations that
            // belong to the incoming chapter so highlights stay synced with text.
            PaintLayoutPage(canvas, layout.Pages[index], 0, 0, includeTextOverlays: false,
                previewAnnotationOverlays: PreviewAnnotationOverlaysFor(layout.Pages[index], entry.Content, layout));
            if (IsSpread && index + 1 < layout.Pages.Count)
                PaintLayoutPage(canvas, layout.Pages[index + 1], (float)Bounds.Width / 2, 0, includeTextOverlays: false,
                    previewAnnotationOverlays: PreviewAnnotationOverlaysFor(layout.Pages[index + 1], entry.Content, layout));
            canvas.Flush();
            _chapterDragIdentity = identity;
            _chapterDragBitmap = bitmap;
            bitmap = null;
            InvalidateVisual();
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A preview is optional; never prevent a regular page turn.
            return false;
        }
        finally { bitmap?.Dispose(); }
    }

    public void EndChapterDragPreview()
    {
        if (_chapterDragBitmap is null) return;
        _chapterDragIdentity = null;
        _chapterDragBitmap.Dispose();
        _chapterDragBitmap = null;
        if (!_disposed) InvalidateVisual();
    }
}
