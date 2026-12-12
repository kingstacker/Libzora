using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Libzora.Infrastructure;
using Libzora.Layout;

namespace Libzora;

/// <summary>Host coordinates. X/Y is the caret midpoint, DX/DY points to its drop.</summary>
public readonly record struct ReaderSelectionHandle(double X, double Y, double DX, double DY, bool Offscreen = false)
{
    internal static ReaderSelectionHandle At(Rect band, bool start, bool vertical, bool reverse = false)
    {
        var leading = start != reverse;
        return vertical
            ? new(band.Center.X, leading ? band.Top : band.Bottom, (leading ? 1 : -1) * (band.Width / 2 + 6), 0)
            : new(leading ? band.Left : band.Right, band.Center.Y, 0, (leading ? -1 : 1) * (band.Height / 2 + 6));
    }
}

/// <summary>Opt-in editing of an existing selection. Does not arm desktop drag or auto-turn.</summary>
public interface IReaderTouchSelectionHost
{
    (ReaderSelectionHandle Start, ReaderSelectionHandle End)? TouchHandles();
    int SelectionInkRGB { get; }
    bool BlocksMarkup => false;
    Task PrepareTurnAsync(int direction) => Task.CompletedTask;
    bool TurnSelection(bool start, int direction);
    bool SelectionContains(Point point);
    bool MoveHandle(bool start, Point? point, int step);
}

internal static class SelectionCharacters
{
    // A layout hit is a UTF-16 caret, not necessarily a grapheme boundary. Index
    // only on first adjustment, never for ordinary page turns or word selection.
    private static readonly ConditionalWeakTable<string, int[]> Starts = new();

    internal static bool IsBoundary(string text, int offset) =>
        offset == text.Length || Array.BinarySearch(Starts.GetValue(text,
            static value => StringInfo.ParseCombiningCharacters(value)), offset) >= 0;

    internal static (int Start, int End) Adjust(string text, int start, int end, bool movingStart,
        int? hit, int step)
    {
        var indices = Starts.GetValue(text, static value => StringInfo.ParseCombiningCharacters(value));
        if (indices.Length == 0) return (0, 0);
        int Index(int offset, bool roundUp)
        {
            var index = Array.BinarySearch(indices, offset);
            return index >= 0 ? index : Math.Clamp(~index - (roundUp ? 0 : 1), 0, indices.Length);
        }
        var left = Index(start, false);
        var right = Index(end, true);
        if (movingStart)
            left = Math.Clamp(hit is { } x ? Index(x, false) : left + Math.Sign(step), 0, right - 1);
        else
            right = Math.Clamp(hit is { } x ? Index(x, true) : right + Math.Sign(step), left + 1, indices.Length);
        return (indices[left], right == indices.Length ? text.Length : indices[right]);
    }
}

public sealed partial class NativeReaderHost : IReaderTouchSelectionHost
{
    private IEnumerable<(Rect Band, bool Vertical)> SelectedBands()
    {
        if (_layout is null || _selectionStart < 0 || _selectionEnd <= _selectionStart) yield break;
        foreach (var page in VisiblePageIndexes())
        {
            if ((uint)page >= (uint)_layout.Pages.Count) continue;
            var origin = PageOrigin(page);
            var vertical = _layout.Pages[page].WritingMode == TypesetWritingMode.VerticalRl;
            foreach (var rect in _layout.GetOverlayRects(page, _selectionStart, _selectionEnd - _selectionStart))
            {
                var band = new Rect(origin.X + rect.Left, origin.Y + rect.Top, rect.Width, rect.Height);
                if (band.Intersects(new Rect(Bounds.Size))) yield return (band, vertical);
            }
        }
    }

    bool IReaderTouchSelectionHost.SelectionContains(Point point) =>
        SelectedBands().Any(item => item.Band.Contains(point));

    (ReaderSelectionHandle, ReaderSelectionHandle)? IReaderTouchSelectionHost.TouchHandles()
    {
        using var bands = SelectedBands().GetEnumerator();
        if (!bands.MoveNext()) return null;
        var first = bands.Current;
        var last = first;
        while (bands.MoveNext()) last = bands.Current;
        var visible = VisiblePageIndexes().ToArray();
        return (ReaderSelectionHandle.At(first.Band, true, first.Vertical) with
                    { Offscreen = _selectionStart < _layout!.Pages[visible.First()].TextStartOffset },
                ReaderSelectionHandle.At(last.Band, false, last.Vertical) with
                    { Offscreen = _selectionEnd > _layout!.Pages[visible.Last()].TextEndOffset });
    }

    bool IReaderTouchSelectionHost.MoveHandle(bool start, Point? point, int step)
    {
        if (_layout is null || _content is null || _selectionStart < 0
            || _selectionEnd <= _selectionStart || _selectionEnd > _content.BodyText.Length) return false;
        int? hit = null;
        if (point is { } position)
        {
            position = new(Math.Clamp(position.X, 0, Bounds.Width), Math.Clamp(position.Y, 0, Bounds.Height));
            if (MapPointToPage(position) is not { } mapped) return false;
            hit = _layout.HitTest(mapped.Page, mapped.Local);
            if (hit < 0) return false;
        }
        return ApplyTouchOffset(start, hit, step);
    }

    private bool ApplyTouchOffset(bool start, int? hit, int step)
    {
        if (_layout is null || _content is null) return false;
        var next = SelectionCharacters.Adjust(_content.BodyText, _selectionStart, _selectionEnd, start, hit, step);
        if (next == (_selectionStart, _selectionEnd)) return false;
        // VoiceOver increments, like a finger drag, stay on the displayed pages.
        var offset = start ? next.Start : next.End - 1;
        if (hit is null && !VisiblePageIndexes().Any(page => _layout.GetCharRect(page, offset) is { } rect
            && new Rect(Bounds.Size).Contains(PageOrigin(page) + new Vector(rect.MidX, rect.MidY)))) return false;

        (_selectionStart, _selectionEnd) = next;
        _selectionAnchor = start ? next.End : next.Start;
        _selectionActiveOffset = start ? next.Start : next.End;
        MarkReaderPixelsDirty();
        InvalidateVisual();
        EmitSelection();
        return true;
    }
}

public sealed partial class NativePdfReaderHost : IReaderTouchSelectionHost
{
    bool IReaderTouchSelectionHost.SelectionContains(Point point) =>
        GetSelectionBounds().Any(rect => rect.Contains(point)) || (_touchPages is { Count: > 0 }
            && PageAtPoint(point) is var page && TouchRangesOnPage(page) is { } ranges
            && ranges.SelectMany(range => GetRangeBounds(page, range.Start, range.End)).Any(rect => rect.Contains(point)));

    // PDFium offsets may interleave columns. Keep both grips in the same
    // geometric reading order as GetDragRanges, not min/max text offsets.
    private (int Start, int End)? SelectedGlyphs(PdfTextSelectionLayout layout)
    {
        var first = -1;
        var last = -1;
        for (var i = 0; i < layout.Glyphs.Count; ++i)
        {
            var glyph = layout.Glyphs[i];
            if (glyph.Offset >= _selectionEnd || glyph.Offset + glyph.Length <= _selectionStart) continue;
            // GetDragRanges returns offset-sorted, disjoint ranges even for
            // columns. Avoid per-glyph closures or scanning every fragment.
            if (_selectionRanges is { Count: > 1 } ranges)
            {
                var lo = 0;
                var hi = ranges.Count;
                while (lo < hi)
                {
                    var mid = (lo + hi) / 2;
                    if (ranges[mid].End <= glyph.Offset) lo = mid + 1;
                    else hi = mid;
                }
                if (lo == ranges.Count || ranges[lo].Start >= glyph.Offset + glyph.Length) continue;
            }
            if (first < 0) first = i;
            last = i;
        }
        return first >= 0 ? (first, last + 1) : null;
    }

    (ReaderSelectionHandle, ReaderSelectionHandle)? IReaderTouchSelectionHost.TouchHandles()
    {
        if (!_pages.TryGetValue(_selectionPage, out var page)
            || SelectedGlyphs(page.SelectionLayout) is not { } selected) return null;
        var bounds = GetPageBounds(_selectionPage);
        var transform = GetPageTransform(bounds);
        ReaderSelectionHandle Handle(int index, bool start)
        {
            var glyph = page.SelectionLayout.Glyphs[index];
            var rect = GetLocalGlyphBounds(_selectionPage, glyph.Bounds, bounds).TransformToAABB(transform);
            var advance = transform.Transform(new Point(glyph.AdvanceX, glyph.AdvanceY)) - transform.Transform(default(Point));
            var vertical = Math.Abs(advance.Y) > Math.Abs(advance.X);
            return ReaderSelectionHandle.At(rect, start, vertical, (vertical ? advance.Y : advance.X) < 0);
        }
        var direction = _touchPages?.TryPeek(out var prior) == true ? Math.Sign(PageNumber - prior.Page) : 0;
        return (Handle(selected.Start, true) with { Offscreen = direction > 0 },
                Handle(selected.End - 1, false) with { Offscreen = direction < 0 });
    }

    bool IReaderTouchSelectionHost.MoveHandle(bool start, Point? point, int step)
    {
        if (!_pages.TryGetValue(_selectionPage, out var page) || _selectionPage != PageNumber
            || SelectedGlyphs(page.SelectionLayout) is not { } current) return false;
        var layout = page.SelectionLayout;
        var target = point is { } position
            ? HitOffset(_selectionPage, position, true, readingOrder: true)
            : (start ? current.Start : current.End) + Math.Sign(step);
        if (target < 0) return false;
        var left = start ? Math.Min(target, current.End - 1) : current.Start;
        var right = start ? current.End : Math.Clamp(target, current.Start + 1, layout.Glyphs.Count);
        if ((left, right) == current) return false;

        var ranges = _touchPages is { Count: > 0 }
            ? layout.GetRanges(left, right)
            : layout.GetDragRanges(left, right);
        return ApplyTouchRanges(page, ranges);
    }

    private bool ApplyTouchRanges(CachedPage page, IReadOnlyList<PdfTextRange> ranges)
    {
        if (ranges.Count == 0) return false;
        // PDFium may expose combining marks as distinct glyphs. Expand each
        // fragment independently; never bridge unselected text in a column.
        if (ranges.Any(r => !SelectionCharacters.IsBoundary(page.Content.Text, r.Start)
            || !SelectionCharacters.IsBoundary(page.Content.Text, r.End)))
        {
            ranges = ranges.Select(r =>
            {
                var (begin, end) = SelectionCharacters.Adjust(page.Content.Text, r.Start, r.End, true, null, 0);
                return new PdfTextRange(begin, end);
            }).ToArray();
        }
        _selectionRanges = ranges;
        _selectionStart = ranges.Min(range => range.Start);
        _selectionEnd = ranges.Max(range => range.End);
        InvalidateVisual();
        EmitSelection();
        return true;
    }
}
