using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

/// <summary>
/// TTS segment stepping, sleep timer, shortcuts, settings entries and cache cleanup.
/// </summary>
public partial class MainWindow
{
    private enum ReaderTtsSleepMode
    {
        Off,
        Minutes15,
        Minutes30,
        Minutes60,
        EndOfChapter,
    }

    private ReaderTtsSleepMode _readerTtsSleepMode = ReaderTtsSleepMode.Off;
    private DateTimeOffset? _readerTtsSleepDeadlineUtc;
    private DispatcherTimer? _readerTtsSleepTimer;
    private bool _readerTtsApplyingSleepTimer;
    private bool? _readerTtsSleepOptionsPdf;
    private string? _readerTtsSleepOptionsLanguage;

    private void InitializeReaderTtsSleepOptions()
    {
        if (ReaderTtsSleepTimerBox is null) return;
        var isPdf = _readerIsPdf;
        var language = UiText.CurrentLanguage;
        if (_readerTtsSleepOptionsPdf == isPdf
            && string.Equals(_readerTtsSleepOptionsLanguage, language, StringComparison.Ordinal)
            && ReaderTtsSleepTimerBox.ItemsSource is not null)
        {
            return;
        }

        _readerTtsSleepOptionsPdf = isPdf;
        _readerTtsSleepOptionsLanguage = language;
        _readerTtsApplyingSleepTimer = true;
        try
        {
            var items = new[]
            {
                new ComboBoxItem { Content = T("关闭"), Tag = ReaderTtsSleepMode.Off },
                new ComboBoxItem { Content = T("{0} 分钟", 15), Tag = ReaderTtsSleepMode.Minutes15 },
                new ComboBoxItem { Content = T("{0} 分钟", 30), Tag = ReaderTtsSleepMode.Minutes30 },
                new ComboBoxItem { Content = T("{0} 分钟", 60), Tag = ReaderTtsSleepMode.Minutes60 },
                new ComboBoxItem
                {
                    Content = isPdf ? T("播完本页后停止") : T("播完本章后停止"),
                    Tag = ReaderTtsSleepMode.EndOfChapter,
                },
            };
            ReaderTtsSleepTimerBox.ItemsSource = items;
            ReaderTtsSleepTimerBox.SelectedItem = items.FirstOrDefault(item =>
                item.Tag is ReaderTtsSleepMode mode && mode == _readerTtsSleepMode) ?? items[0];
        }
        finally
        {
            _readerTtsApplyingSleepTimer = false;
        }
    }

    private void ReaderTtsSleepTimerBox_SelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (_readerTtsApplyingSleepTimer
            || ReaderTtsSleepTimerBox?.SelectedItem is not ComboBoxItem { Tag: ReaderTtsSleepMode mode })
        {
            return;
        }

        ApplyReaderTtsSleepMode(mode);
    }

    private void ApplyReaderTtsSleepMode(ReaderTtsSleepMode mode)
    {
        _readerTtsSleepMode = mode;
        _readerTtsSleepTimer?.Stop();
        _readerTtsSleepDeadlineUtc = mode switch
        {
            ReaderTtsSleepMode.Minutes15 => DateTimeOffset.UtcNow.AddMinutes(15),
            ReaderTtsSleepMode.Minutes30 => DateTimeOffset.UtcNow.AddMinutes(30),
            ReaderTtsSleepMode.Minutes60 => DateTimeOffset.UtcNow.AddMinutes(60),
            _ => null,
        };
        _readerTts.StopAfterCurrentChapter = mode == ReaderTtsSleepMode.EndOfChapter;

        if (_readerTtsSleepDeadlineUtc.HasValue)
        {
            _readerTtsSleepTimer ??= CreateReaderTtsSleepTimer();
            _readerTtsSleepTimer.Start();
        }
        UpdateReaderTtsSleepUi();
    }

    private DispatcherTimer CreateReaderTtsSleepTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += ReaderTtsSleepTimer_Tick;
        return timer;
    }

    private async void ReaderTtsSleepTimer_Tick(object? sender, EventArgs e)
    {
        if (_readerTtsSleepDeadlineUtc is not { } deadline)
        {
            _readerTtsSleepTimer?.Stop();
            UpdateReaderTtsSleepUi();
            return;
        }

        if (DateTimeOffset.UtcNow < deadline)
        {
            UpdateReaderTtsSleepUi();
            return;
        }

        StopReaderTtsSleepTimer(resetSelection: true);
        try
        {
            CancelReaderTtsContinuation();
            await _readerTts.StopAsync();
        }
        catch (Exception exception)
        {
            LogTtsDebug("sleepTimer.stopException", exception.ToString());
        }
    }

    private void StopReaderTtsSleepTimer(bool resetSelection = false)
    {
        _readerTtsSleepTimer?.Stop();
        _readerTtsSleepDeadlineUtc = null;
        _readerTts.StopAfterCurrentChapter = false;
        if (resetSelection)
        {
            _readerTtsSleepMode = ReaderTtsSleepMode.Off;
            if (ReaderTtsSleepTimerBox?.ItemsSource is IEnumerable<ComboBoxItem> items)
            {
                _readerTtsApplyingSleepTimer = true;
                try
                {
                    ReaderTtsSleepTimerBox.SelectedItem = items.FirstOrDefault(item =>
                        item.Tag is ReaderTtsSleepMode.Off);
                }
                finally
                {
                    _readerTtsApplyingSleepTimer = false;
                }
            }
        }
        UpdateReaderTtsSleepUi();
    }

    private void UpdateReaderTtsSleepUi()
    {
        if (ReaderTtsPrevSegmentButton is not null && ReaderTtsNextSegmentButton is not null)
        {
            ReaderTtsPrevSegmentButton.Content = T("上一句");
            ReaderTtsNextSegmentButton.Content = T("下一句");
            var active = IsReaderTtsActiveState(_readerTts.State);
            ReaderTtsPrevSegmentButton.IsEnabled = active && _readerTts.CanSkipPrevious;
            ReaderTtsNextSegmentButton.IsEnabled = active && _readerTts.CanSkipNext;
        }

        if (ReaderTtsSleepLabelText is null
            || ReaderTtsSleepTimerBox is null
            || ReaderTtsSleepStatusText is null)
        {
            return;
        }

        ReaderTtsSleepLabelText.Text = T("定时关闭");
        AutomationProperties.SetName(ReaderTtsSleepTimerBox, T("定时关闭"));
        InitializeReaderTtsSleepOptions();

        if (_readerTtsSleepDeadlineUtc is { } deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            ReaderTtsSleepStatusText.Text = remaining.TotalHours >= 1
                ? remaining.ToString(@"hh\:mm\:ss")
                : remaining.ToString(@"mm\:ss");
            ReaderTtsSleepStatusText.IsVisible = true;
        }
        else if (_readerTtsSleepMode == ReaderTtsSleepMode.EndOfChapter)
        {
            ReaderTtsSleepStatusText.Text = _readerIsPdf ? T("本页后停止") : T("本章后停止");
            ReaderTtsSleepStatusText.IsVisible = true;
        }
        else
        {
            ReaderTtsSleepStatusText.Text = string.Empty;
            ReaderTtsSleepStatusText.IsVisible = false;
        }
    }

    private async void ReaderTtsPrevSegmentButton_Click(object? sender, RoutedEventArgs e)
        => await _readerTts.SkipSegmentAsync(-1);

    private async void ReaderTtsNextSegmentButton_Click(object? sender, RoutedEventArgs e)
        => await _readerTts.SkipSegmentAsync(1);

    private void ReaderTtsSettingsMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        ReaderMoreButton?.Flyout?.Hide();
        if (ReaderTtsButton is not null)
            OpenReaderTtsPopup(ReaderTtsButton, PlacementMode.Bottom);
    }

    private void ReaderTtsButton_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (!_readerTts.CanOpen || ReaderTtsButton is null) return;
        e.Handled = true;
        OpenReaderTtsPopup(ReaderTtsButton, PlacementMode.Bottom);
    }

    private void ToggleReaderTtsByShortcut()
    {
        if (!_readerTts.CanOpen) return;
        if (_readerTts.State is TtsPlaybackState.Playing or TtsPlaybackState.Paused)
        {
            _readerTts.PauseOrResume();
            return;
        }
        if (ReaderTtsButton is not null)
            ReaderTtsButton_Click(ReaderTtsButton, new RoutedEventArgs(Button.ClickEvent));
    }

    private async Task DeleteBookTtsCacheBestEffortAsync(IEnumerable<BookFile>? files)
    {
        if (files is null) return;
        foreach (var file in files)
        {
            try
            {
                await _ttsCacheManager.DeleteBookAsync(
                    file.Id.ToString("N"),
                    _lifetimeCancellation.Token);
            }
            catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogTtsDebug("cache.deleteBook", exception.ToString());
            }
        }
    }
}
