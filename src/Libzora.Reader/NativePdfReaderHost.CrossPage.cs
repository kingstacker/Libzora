using Avalonia;
using Libzora.Infrastructure;

namespace Libzora;

public sealed partial class NativePdfReaderHost
{
    // The pressed page stays active throughout the drag, so moving back onto it
    // can shrink a selection without changing its original glyph anchor.
    private bool TryDragAcrossPages(Point point)
    {
        var target = PageAtPoint(point);
        if (target == 0) return _touchPages is { Count: > 0 };
        if (target == PageNumber || !_pages.TryGetValue(target, out var destination)) return false;
        var hit = HitOffset(target, point, true, readingOrder: true);
        if (hit < 0) return false;
        var step = Math.Sign(target - PageNumber);
        var sections = new Stack<PdfSelectionPart>();
        for (var page = PageNumber; page != target; page += step)
        {
            if (!_pages.TryGetValue(page, out var cached)) return false;
            var layout = cached.SelectionLayout;
            var ranges = layout.GetRanges(page == PageNumber && step > 0 ? _anchorOffset : 0,
                page == PageNumber && step < 0 ? _anchorOffset : layout.Glyphs.Count);
            if (ranges.Count == 0) return false;
            sections.Push(new(page, ranges, layout.GetText(ranges)));
        }
        var end = destination.SelectionLayout;
        var tail = step > 0 ? end.GetRanges(0, Math.Max(1, hit))
            : end.GetRanges(Math.Min(hit, end.Glyphs.Count - 1), end.Glyphs.Count);
        if (tail.Count == 0) return false;
        _touchPages = sections;
        _selectionPage = target;
        _selectionRanges = tail;
        _selectionStart = tail.Min(r => r.Start);
        _selectionEnd = tail.Max(r => r.End);
        InvalidateVisual();
        return true;
    }

    // Single-page mode: Shift+PageDown/Up extends to the adjacent text page;
    // Shift+click adjusts the moving endpoint there.
    private async Task ExtendSelectionAsync(int direction)
    {
        var editor = (IReaderTouchSelectionHost)this;
        var version = _version;
        var before = (_selectionPage, _selectionStart, _selectionEnd);
        try
        {
            await editor.PrepareTurnAsync(direction);
            if (_disposed || version != _version || before != (_selectionPage, _selectionStart, _selectionEnd)) return;
            editor.TurnSelection(direction < 0, direction);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or InvalidDataException)
        {
            if (!_disposed && version == _version) Emit(new { type = "pdfError", message = exception.Message });
        }
    }
}
