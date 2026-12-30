using System.Globalization;
using Avalonia;
using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

// Store source-image coordinates, never a display page, tile or local file path.
public readonly record struct MangaPointAnchor(int Image, double X, double Y)
{
    private const string Prefix = "manga-point:";
    public string Encode() => FormattableString.Invariant($"{Prefix}{Image}:{X:R}:{Y:R}");

    public static bool TryParse(string? fragment, out MangaPointAnchor anchor)
    {
        anchor = default;
        if (fragment is not { Length: <= 96 } || !fragment.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = fragment[Prefix.Length..].Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var image)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
            || !(x is >= 0 and <= 1 && y is >= 0 and <= 1)) return false;
        anchor = new(image, x, y);
        return true;
    }

    internal SKPoint? Project(PlacedImage image)
    {
        if (Image != image.SourceImageIndex) return null;
        var crop = image.SourceCrop ?? new SKRect(0, 0, 1, 1);
        if (crop.IsEmpty || Y < crop.Top || Y >= crop.Bottom && crop.Bottom < 1 || X < crop.Left || X > crop.Right) return null;
        return new SKPoint((float)(image.Rect.Left + image.Rect.Width * (X - crop.Left) / crop.Width),
            (float)(image.Rect.Top + image.Rect.Height * (Y - crop.Top) / crop.Height));
    }
}

public sealed partial class NativeReaderHost
{
    public (string Chapter, MangaPointAnchor Anchor, Guid? Existing)? MangaNoteAt(Point point)
    {
        if (!_settings.MangaMode || _layout is null || _content is null || _composePending || IsContinuousScrollHandoffPending) return null;
        var chapter = _content.ChapterPath;
        var mapped = MapPointToPage(point);
        LayoutPage page;
        SKPoint local;
        if (mapped is { } hit)
        {
            page = _layout.Pages[hit.Page];
            local = hit.Local;
        }
        else if (IsScroll && MangaPreviewPoint(MangaContentPoint(point)) is { } preview)
        {
            (chapter, page, local) = preview;
        }
        else if (IsShowingCompanionSpread && _spread?.CompanionPath is { } path)
        {
            chapter = path;
            page = _spreadCompanionLayout!.Pages[0];
            var position = MangaContentPoint(point);
            local = new((float)(position.X - (MangaPrimaryOnRight ? 0 : Bounds.Width / 2)), (float)position.Y);
        }
        else return null;

        foreach (var image in page.Images)
        {
            if (image.SourceImageIndex is not { } source || image.Rect.IsEmpty || !image.Rect.Contains(local.X, local.Y)) continue;
            var crop = image.SourceCrop ?? new SKRect(0, 0, 1, 1);
            var anchor = new MangaPointAnchor(source,
                Math.Clamp(crop.Left + crop.Width * (local.X - image.Rect.Left) / image.Rect.Width, 0, 1),
                Math.Clamp(crop.Top + crop.Height * (local.Y - image.Rect.Top) / image.Rect.Height, 0, 1));
            var scale = MangaFit(_pageIndex).Scale * _mangaZoom * (SingleMangaTransform(_pageIndex)?.Scale ?? 1);
            var distance = 22 / scale;
            Guid? existing = null;
            foreach (var note in chapter == _content.ChapterPath ? _annotations : _previewAnnotations)
            {
                if (!AnnotationMatchesChapter(chapter, note.ChapterPath) || !MangaPointAnchor.TryParse(note.Fragment, out var mark)
                    || mark.Project(image) is not { } center || (center - local).Length > distance) continue;
                distance = (center - local).Length;
                existing = note.Id;
            }
            return (chapter, anchor, existing);
        }
        return null;
    }

    // A short strip can leave several neighboring chapters visible. A tap on
    // one of them must belong to that chapter even before a scroll handoff.
    private (string Chapter, LayoutPage Page, SKPoint Local)? MangaPreviewPoint(Point point)
    {
        var y = _scrollOffset + point.Y;
        var previous = y < 0;
        var first = previous ? _scrollPreviousChapterPreview : _scrollNextChapterPreview;
        if (first is null || !(previous ? HasPreviousContinuousPreview : HasNextContinuousPreview)) return null;
        var others = previous ? _scrollLeadingChapterPreviews : _scrollTrailingChapterPreviews;
        var origin = previous ? ContinuousPreviousChapterStartY : ContinuousNextChapterStartY;
        for (var i = -1; i < others.Count; i++)
        {
            var preview = i < 0 ? first : others[i];
            var height = ComputeContinuousContentHeight(preview.Layout);
            if (previous && i >= 0) origin -= height + ContinuousChapterGap;
            if (y >= origin && y < origin + height)
            {
                var index = (int)((y - origin) / ScrollPageHeight);
                if ((uint)index >= (uint)preview.Layout.Pages.Count) return null;
                return (preview.Path, preview.Layout.Pages[index],
                    new((float)point.X, (float)(y - origin - index * ScrollPageHeight)));
            }
            if (!previous) origin += height + ContinuousChapterGap;
        }
        return null;
    }

    private void PaintMangaNotes(SKCanvas canvas, LayoutPage page, string? previewPath)
    {
        var notes = previewPath is null ? _annotations : _previewAnnotations;
        if (notes.Count == 0) return;
        foreach (var note in notes)
        {
            if (!MangaPointAnchor.TryParse(note.Fragment, out var anchor)
                || !AnnotationMatchesChapter(previewPath ?? _content?.ChapterPath, note.ChapterPath)) continue;
            foreach (var image in page.Images)
            {
                if (anchor.Project(image) is not { } center) continue;
                var unit = (float)(CurrentScaling / Math.Max(0.01, canvas.TotalMatrix.ScaleX));
                using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
                canvas.DrawCircle(center, 10 * unit, paint);
                paint.Color = SKColor.TryParse(note.Color, out var color) ? color : SKColors.Orange;
                canvas.DrawCircle(center, 8 * unit, paint);
                paint.Color = SKColors.White;
                canvas.DrawCircle(center, 3 * unit, paint);
            }
        }
    }

    public bool RevealMangaNote(MangaPointAnchor anchor)
    {
        if (!_settings.MangaMode || _layout is null || _composePending) return false;
        var (page, image) = ResolveViewportReadingAnchor(new(-1, 0, 0, 0, anchor.Image, anchor.Y));
        if (image is null || anchor.Project(image) is not { } mark) return false;
        _navigationTarget = null;
        if (IsScroll) SetScrollOffset(page * ScrollPageHeight + mark.Y - Bounds.Height / 2);
        else _pageIndex = SpreadStart(page);
        var origin = PageOrigin(page);
        var scale = SingleMangaTransform(page)?.Scale ?? 1;
        var fit = MangaFit(_pageIndex);
        var x = ((origin.X + mark.X * scale) * fit.Scale - fit.Left) * _mangaZoom;
        var y = ((origin.Y + mark.Y * scale) * fit.Scale - fit.Top) * _mangaZoom;
        _mangaPan = ClampMangaPan(x - Bounds.Width / 2, y - Bounds.Height / 2, _mangaZoom);
        RememberMangaPan();
        PrefetchVisibleImages();
        MarkReaderPixelsDirty();
        InvalidateVisual();
        EmitScroll();
        return true;
    }
}
