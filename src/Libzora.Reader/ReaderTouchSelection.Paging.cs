using Avalonia;
using Libzora.Infrastructure;
using Libzora.Layout;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    int IReaderTouchSelectionHost.SelectionInkRGB =>
        _paintTheme.Selection.Red << 16 | _paintTheme.Selection.Green << 8 | _paintTheme.Selection.Blue;

    bool IReaderTouchSelectionHost.TurnSelection(bool start, int direction)
    {
        if (_disposed || _layout is null || _content is null || _selectionStart < 0
            || _selectionEnd <= _selectionStart || _selectionEnd > _content.BodyText.Length
            || IsNavigationPending || IsContinuousScrollHandoffPending
            || direction is not (-1 or 1)) return false;

        // Only the current chapter's BodyText owns these offsets. Never call
        // the ordinary navigation path: it can replace the document and clear
        // the original anchor. A new page adds just its first/last text element.
        if (IsScroll)
        {
            var previous = _scrollOffset;
            var next = ClampScrollOffset(previous + direction * Bounds.Height * 0.65);
            if (Math.Abs(previous - next) < 1) return false;
            SetScrollOffset(next);
            var point = new Point(Bounds.Width / 2, Bounds.Height * (direction > 0 ? 0.72 : 0.28));
            if (MapPointToPage(point) is { } mapped)
            {
                var offset = _layout.HitTest(mapped.Page, mapped.Local);
                if (offset >= 0 && (start ? offset < _selectionStart : offset > _selectionEnd)
                    && ApplyTouchOffset(start, offset, 0)) return true;
            }
            SetScrollOffset(previous);
            return false;
        }
        if (!CanTurn(direction)) return false;
        var target = _pageIndex + direction * PageStep;
        var last = Math.Min(_layout.Pages.Count, target + PageStep) - 1;
        var limit = direction > 0 ? last : target;
        for (var index = direction > 0 ? target : last; ; index += direction)
        {
            var page = _layout.Pages[index];
            var begin = Math.Max(0, page.TextStartOffset);
            var end = Math.Min(page.TextEndOffset, _content.BodyText.Length);
            for (var i = direction > 0 ? begin : end - 1; i >= begin && i < end; i += direction)
            {
                if (char.IsWhiteSpace(_content.BodyText[i]) || _layout.GetCharRect(index, i) is null) continue;
                var hit = start ? i : i + 1;
                if (start ? hit >= _selectionEnd : hit <= _selectionStart) return false;
                if (!TurnPage(direction)) return false;
                return ApplyTouchOffset(start, hit, 0);
            }
            if (index == limit) break;
        }
        return false;
    }
}

public sealed partial class NativePdfReaderHost
{
    // PDF selection inverts the page. Keep only the selected runs and text,
    // not cached raster pages. Returning across an edge pops the prior extent.
    private Stack<PdfSelectionPart>? _touchPages;
    int IReaderTouchSelectionHost.SelectionInkRGB =>
        0xFFFFFF ^ (_palette.Page.R << 16 | _palette.Page.G << 8 | _palette.Page.B);

    public IReadOnlyList<PdfSelectionPart> GetSelectionParts()
    {
        if (_selectionEnd <= _selectionStart || !_pages.TryGetValue(_selectionPage, out var active)) return [];
        var ranges = _selectionRanges ?? [new PdfTextRange(_selectionStart, _selectionEnd)];
        var current = new PdfSelectionPart(_selectionPage, ranges, active.SelectionLayout.GetText(ranges));
        return _touchPages is { Count: > 0 } pages
            ? pages.Append(current).OrderBy(section => section.Page).ToArray() : [current];
    }

    private IReadOnlyList<PdfTextRange>? TouchRangesOnPage(int page) =>
        _touchPages?.FirstOrDefault(section => section.Page == page)?.Ranges;

    private string JoinTouchPages(string current)
    {
        if (_touchPages is not { Count: > 0 } pages) return current;
        var previous = pages.Select(section => section.Text);
        return string.Join("\n", pages.Peek().Page < _selectionPage
            ? previous.Reverse().Append(current) : previous.Prepend(current));
    }

    async Task IReaderTouchSelectionHost.PrepareTurnAsync(int direction)
    {
        if (_documentCancellation is not null && !_disposed && direction is -1 or 1)
            await LoadPageContentsAsync([PageNumber + direction], _version, _documentCancellation.Token);
    }

    bool IReaderTouchSelectionHost.TurnSelection(bool start, int direction)
    {
        var target = PageNumber + direction;
        if (_disposed || _selectionPage != PageNumber || direction is not (-1 or 1)
            || !_pages.TryGetValue(PageNumber, out var from) || !_pages.TryGetValue(target, out var to)
            || SelectedGlyphs(from.SelectionLayout) is not { } selected
            || to.SelectionLayout.Glyphs.Count == 0) return false;

        _touchPages ??= new();
        IReadOnlyList<PdfTextRange> ranges;
        if (_touchPages.TryPeek(out var prior) && prior.Page == target)
        {
            ranges = _touchPages.Pop().Ranges;
        }
        else
        {
            if (start != (direction < 0)) return false;
            var layout = from.SelectionLayout;
            var section = start ? layout.GetRanges(0, selected.End) : layout.GetRanges(selected.Start, layout.Glyphs.Count);
            var count = to.SelectionLayout.Glyphs.Count;
            ranges = start ? to.SelectionLayout.GetRanges(count - 1, count) : to.SelectionLayout.GetRanges(0, 1);
            if (ranges.Count == 0 || section.Count == 0) return false;
            _touchPages.Push(new(PageNumber, section, layout.GetText(section)));
        }

        ActivatePage(target, emitPage: false, preserveSelection: true);
        _selectionPage = target;
        RebuildLayout(preservePosition: false);
        ScrollToTop(0);
        // A page bottom is *not* a scroll origin. In continuous mode it
        // would put the previous page just above the viewport. Bring the
        // actual target glyph into view, including rotated and zoomed PDFs.
        var glyph = direction > 0 ? to.SelectionLayout.Glyphs[0] : to.SelectionLayout.Glyphs[^1];
        var bounds = GetPageBounds(target);
        var rect = GetLocalGlyphBounds(target, glyph.Bounds, bounds).TransformToAABB(GetPageTransform(bounds));
        if (!new Rect(Viewport).Deflate(18).Contains(rect.Center))
            SetPan(_pan + new Vector(rect.Center.X - Viewport.Width / 2,
                rect.Center.Y - Viewport.Height * (direction > 0 ? 0.22 : 0.78)), trackPage: false);
        EmitPage();
        _ = RefreshViewportAsync();
        return ApplyTouchRanges(to, ranges);
    }
}
