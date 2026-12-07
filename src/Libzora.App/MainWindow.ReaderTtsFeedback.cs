using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

/// <summary>Reader-local, dismissible feedback for startup and playback failures.</summary>
public partial class MainWindow
{
    private const int ReaderTtsErrorVisibleMilliseconds = 8000;
    private DispatcherTimer? _readerTtsErrorTimer;
    private Func<string>? _readerTtsErrorText;
    private int _readerTtsErrorSequence;

    private void ShowReaderTtsError(Func<string> text)
    {
        if (!ReaderRoot.IsVisible || ReaderToken.IsCancellationRequested) return;
        // A retry during the fade-out must win over the pending hide.
        ++_readerTtsErrorSequence;
        _readerTtsErrorText = text;
        RefreshReaderTtsErrorText();
        // Matches ShowSettingsCapsule: the pills rise from below and sink away.
        ReaderTtsErrorCapsule.RenderTransform =
            TransformOperations.Parse("translateY(0px)");
        ReaderTtsErrorCapsule.IsVisible = true;
        ReaderTtsErrorCapsule.Opacity = 1;
        _readerTtsErrorTimer ??= CreateReaderTtsErrorTimer();
        _readerTtsErrorTimer.Stop();
        _readerTtsErrorTimer.Start();
    }

    private DispatcherTimer CreateReaderTtsErrorTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(ReaderTtsErrorVisibleMilliseconds)
        };
        timer.Tick += (_, _) => HideReaderTtsErrorAnimated();
        return timer;
    }

    private void RefreshReaderTtsErrorText()
    {
        if (_readerTtsErrorText is null) return;
        ReaderTtsErrorText.Text = _readerTtsErrorText();
        AutomationProperties.SetName(ReaderTtsErrorCapsule, ReaderTtsErrorText.Text);
        AutomationProperties.SetName(ReaderTtsErrorCloseButton, T("关闭"));
    }

    private void HideReaderTtsErrorAnimated()
    {
        var sequence = ++_readerTtsErrorSequence;
        _readerTtsErrorTimer?.Stop();
        if (!ReaderTtsErrorCapsule.IsVisible)
        {
            _readerTtsErrorText = null;
            return;
        }

        ReaderTtsErrorCapsule.Opacity = 0;
        ReaderTtsErrorCapsule.RenderTransform =
            TransformOperations.Parse("translateY(12px)");
        _ = Task.Delay(260).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (sequence != _readerTtsErrorSequence) return;
            ReaderTtsErrorCapsule.IsVisible = false;
            _readerTtsErrorText = null;
            ReaderTtsErrorText.Text = string.Empty;
        }));
    }

    private void HideReaderTtsError()
    {
        // Reader close/stop: drop the capsule immediately instead of animating
        // it onto a surface that is already gone.
        ++_readerTtsErrorSequence;
        _readerTtsErrorTimer?.Stop();
        _readerTtsErrorText = null;
        ReaderTtsErrorCapsule.IsVisible = false;
        ReaderTtsErrorCapsule.Opacity = 0;
        ReaderTtsErrorCapsule.RenderTransform =
            TransformOperations.Parse("translateY(12px)");
        ReaderTtsErrorText.Text = string.Empty;
    }

    private void ReaderTtsErrorCloseButton_Click(object? sender, RoutedEventArgs e)
        => HideReaderTtsErrorAnimated();

    private async Task FailReaderTtsStartAsync(string failureFormat, Exception exception)
    {
        // Startup can fail before TtsService enters its loop (settings, engine
        // availability, document access). Invalidate continuation and any loading
        // UI as well as the service, then publish feedback after Stop's event.
        CancelReaderTtsContinuation();
        StopReaderTtsSleepTimer(resetSelection: true);
        await _readerTts.StopAsync();
        _readerTtsFloatingStartupShowing = false;
        _readerTtsFloatingExpanded = false;
        _readerTtsFloatingCollapseTimer?.Stop();
        _readerTtsFloatingAutoHideTimer?.Stop();
        SetReaderTtsNotice(failureFormat, UiText.Localize(exception.Message));
        ShowReaderTtsError(() => T(failureFormat, UiText.Localize(exception.Message)));
        UpdateReaderTtsUi();
    }
}
