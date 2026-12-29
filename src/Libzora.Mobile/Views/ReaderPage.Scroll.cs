using Avalonia.Threading;

namespace Libzora.Mobile.Views;

/// <summary>Coalesces iOS scroll chrome without delaying renderer coordinates or saved progress.</summary>
public partial class ReaderPage
{
    private DispatcherTimer? _scrollPositionPresentationTimer;
    private bool _scrollPositionPresentationPending;

    private void ScheduleScrollPositionPresentation()
    {
        if (_disposed) return;
        _scrollPositionPresentationPending = true;
        if (_scrollPositionPresentationTimer is null)
        {
            _scrollPositionPresentationTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _scrollPositionPresentationTimer.Tick += (_, _) => RefreshNativeScrollPosition(notifyNative: true);
        }
        // Do not restart on each movement: continuous input still publishes
        // periodically, and the last position is delivered once input stops.
        if (!_scrollPositionPresentationTimer.IsEnabled) _scrollPositionPresentationTimer.Start();
    }

    private void RefreshNativeScrollPosition(bool notifyNative)
    {
        // Navigation can install a host before its saved anchor has been applied.
        // At that point PresentPosition publishes synchronously: reading the native
        // state here would overwrite the anchor and re-enter GetNativeState forever.
        if (!_ready) return;
        if (_usesNativeFrontend && UsesContinuousChapterScroll && CanUseCommittedEpubPosition()
            && _readerHost is NativeReaderHost host)
            ApplyScrollUpdate(host.GetScrollState().Position, 0, saveProgress: false);
        FlushScrollPositionPresentation(notifyNative);
    }

    private void CancelScrollPositionPresentation()
    {
        _scrollPositionPresentationTimer?.Stop();
        _scrollPositionPresentationPending = false;
    }

    private void FlushScrollPositionPresentation(bool notifyNative)
    {
        if (!_scrollPositionPresentationPending) return;
        CancelScrollPositionPresentation();
        if (!_disposed && CanUseCommittedEpubPosition())
            RefreshPositionPresentation(notifyNative);
    }
}
