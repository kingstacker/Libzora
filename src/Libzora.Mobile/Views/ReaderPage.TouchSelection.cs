using Avalonia;
using Avalonia.Input;

namespace Libzora.Mobile.Views;

public partial class ReaderPage
{
    private sealed record SelectionDrag(int Pointer, bool Start, Point Press, Point Caret, bool DismissTap)
    {
        public bool Moved { get; set; }
    }
    private SelectionDrag? _selectionDrag;
    private (ReaderSelectionHandle Start, ReaderSelectionHandle End)? _handles;

    // Input stays on the renderer surface: no asynchronous per-frame Swift
    // commands or simultaneous page pan recognizers. Both grips have a 44pt
    // target; choose the nearer drop when a one-character selection overlaps.
    private bool TryPressSelection(PointerPressedEventArgs e)
    {
        if (!_usesNativeFrontend || _selection is null || _touches.Count > 1
            || _readerHost is not IReaderTouchSelectionHost host) return false;
        var point = TranslateToHost(e.GetPosition(ReaderPaper));
        if (_handles is { } grips)
        {
            double Distance(ReaderSelectionHandle handle) =>
                double.Hypot(point.X - handle.X - handle.DX, point.Y - handle.Y - handle.DY);
            var first = Distance(grips.Start);
            var last = Distance(grips.End);
            if (Math.Min(first, last) <= 22)
            {
                var start = first <= last;
                var grip = start ? grips.Start : grips.End;
                e.Pointer.Capture(ReaderHostSlot);
                var dismissTap = Math.Min(first, last) > 9 && !host.SelectionContains(point);
                _selectionDrag = new(e.Pointer.Id, start, point, new Point(grip.X, grip.Y), dismissTap);
                return true;
            }
        }
        // Test the painted bands, not a box spanning wrapped lines. Blank
        // space beside a short final line should still dismiss the selection.
        return host.SelectionContains(point);
    }

    private bool DragSelection(PointerEventArgs e)
    {
        if (_selectionDrag is not { } drag || drag.Pointer != e.Pointer.Id) return false;
        var delta = TranslateToHost(e.GetPosition(ReaderPaper)) - drag.Press;
        drag.Moved |= double.Hypot(delta.X, delta.Y) >= 3;
        if (drag.Moved) AdjustSelection(drag.Start, drag.Caret + delta, 0);
        if (e is PointerReleasedEventArgs)
        {
            _selectionDrag = null;
            if (!drag.Moved && drag.DismissTap) ClearSelection();
        }
        e.Handled = true;
        return true;
    }

    public void NativeAdjustSelection(bool start, int step) => AdjustSelection(start, null, step);

    private void AdjustSelection(bool start, Point? point, int step)
    {
        if (_disposed || !_usesNativeFrontend || _selection is null || IsChromeVisible
            || _readerHost is not IReaderTouchSelectionHost host) return;
        // The renderer emits the same synchronous selection event as a long
        // press, including annotation offsets, fragment, prefix and suffix.
        _expectSelection = true;
        try { host.MoveHandle(start, point, step); }
        finally { _expectSelection = false; }
    }
}
