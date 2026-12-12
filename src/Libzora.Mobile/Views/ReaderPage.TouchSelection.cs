using Avalonia;
using Avalonia.Input;
using Libzora.Core;

namespace Libzora.Mobile.Views;

public partial class ReaderPage
{
    private sealed record SelectionDrag(int Pointer, bool Start, Point Press, Point Caret, bool DismissTap)
    {
        public bool Moved { get; set; }
        public int Edge { get; set; }
        public int Revision { get; set; }
        public bool Parked { get; set; }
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
                handle.Offscreen ? double.PositiveInfinity : double.Hypot(point.X - handle.X - handle.DX, point.Y - handle.Y - handle.DY);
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
        var point = TranslateToHost(e.GetPosition(ReaderPaper));
        var delta = point - drag.Press;
        drag.Moved |= double.Hypot(delta.X, delta.Y) >= 3;
        if (drag.Moved && _readerHost?.View is Visual surface && _handles is { } handles)
        {
            var edge = SelectionEdge(point, surface.Bounds.Size, _readerHost is NativeReaderHost { Vertical: true });
            var reverse = drag.Start ? handles.End.Offscreen : handles.Start.Offscreen;
            if (!reverse && edge != (drag.Start ? -1 : 1)) edge = 0;
            if (edge != drag.Edge)
            {
                drag.Edge = edge;
                drag.Revision++;
                if (edge == 0) drag.Parked = false;
                else if (!drag.Parked && e is not PointerReleasedEventArgs)
                    _ = ContinueSelectionAfterDwellAsync(drag, drag.Revision, edge);
            }
            // Do not reinterpret the parked finger or its release as a hit at
            // the far margin of the new page. Leave the edge before rearming.
            if (!drag.Parked) AdjustSelection(drag.Start, drag.Caret + delta, 0);
        }
        if (e is PointerReleasedEventArgs)
        {
            _selectionDrag = null;
            if (!drag.Moved && drag.DismissTap) ClearSelection();
        }
        e.Handled = true;
        return true;
    }

    internal static int SelectionEdge(Point at, Size viewport, bool vertical)
    {
        if (viewport.Width < 88 || viewport.Height < 88) return 0;
        if (at.X <= 20) return vertical ? 1 : -1;
        if (at.X >= viewport.Width - 20) return vertical ? -1 : 1;
        if (at.Y <= 24) return -1;
        if (at.Y >= viewport.Height - 24) return 1;
        return 0;
    }

    private async Task ContinueSelectionAfterDwellAsync(SelectionDrag drag, int revision, int direction)
    {
        bool Held() => ReferenceEquals(_selectionDrag, drag) && drag.Revision == revision
            && !_disposed && _selection is not null && !IsChromeVisible && !_turning;
        try
        {
            await Task.Delay(550, _lifetime.Token);
            if (!Held() || _readerHost is not IReaderTouchSelectionHost host) return;
            await host.PrepareTurnAsync(direction);
            if (!Held() || !ReferenceEquals(_readerHost, host)) return;
            _expectSelection = true;
            try { drag.Parked = host.TurnSelection(drag.Start, direction); }
            finally { _expectSelection = false; }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_disposed) _shell.ShowToast(UiText.Get("操作失败"));
        }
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
