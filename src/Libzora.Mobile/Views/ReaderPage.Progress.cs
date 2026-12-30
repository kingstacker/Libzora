using Libzora.Core;

namespace Libzora.Mobile.Views;

public partial class ReaderPage
{
    private ReaderWordSession? _readingWords;
    private bool _hasPdfOutline;

    private void StartWordSession()
    {
        if (_bookFile is null || _disposed) return;
        _readingWords = new ReaderWordSession(_modules.Reader.Data, _book.Id, _bookFile.Id,
            RefreshPaceLabel, _lifetime.Token, MobileDataCoordinator.TryBeginOperation);
        ObserveReadingWords();
        _ = _readingWords.LoadAsync();
    }

    private void ObserveReadingWords(bool forward = false)
    {
        if (_readingWords is null) return;
        if (_disposed || !_ready || !_isReaderForeground || _listeningClock.IsPlaying || IsContinuousSpeechActive
            || _footnoteProgressSuppressed || (!_isPdf && (IsMangaMode || IsAuxiliaryChapter(_chapterIndex))))
            _readingWords.Pause();
        else
            _readingWords.Observe(_readerHost, forward);
    }

    private void RefreshPaceLabel()
    {
        if (!_disposed && _ready && _shell.Preferences.Current.ReaderProgressDisplay == MobileReaderProgressDisplay.BookTimeRemaining)
            RefreshPositionPresentation(notifyNative: true);
    }

    private string ProgressDetail(string pages)
    {
        var display = _shell.Preferences.Current.ReaderProgressDisplay;
        if (display != MobileReaderProgressDisplay.BookTimeRemaining) _readingWords?.StopBookScan();
        switch (display)
        {
            case MobileReaderProgressDisplay.Chapters:
                return ChapterPosition(pages);
            // Retired stored values are mapped to BookTimeRemaining when the
            // preferences load, so only the whole-book estimate remains here.
            case MobileReaderProgressDisplay.BookTimeRemaining:
                return RemainingTimeLabel(pages);
            default:
                return pages;
        }
    }

    private string ChapterPosition(string pages)
    {
        var selected = CurrentTocIndex();
        if (_isPdf)
        {
            return _hasPdfOutline && selected >= 0
                ? UiText.Get("第 {0} / {1} 章", selected + 1, _tocEntries.Count) : pages;
        }
        // Count the entries the table of contents actually shows. Navigation
        // can merge or split spine files, so spine indices would disagree
        // with the chapters listed in the TOC sheet.
        if (_tocEntries.Count > 0 && selected >= 0)
            return UiText.Get("第 {0} / {1} 章", selected + 1, _tocEntries.Count);
        if (_epubDocument is { } document)
        {
            var readingChapters = 0;
            var ordinal = 0;
            for (var index = 0; index < document.Chapters.Count; index++)
            {
                if (IsAuxiliaryChapter(index)) continue;
                readingChapters++;
                if (index <= _chapterIndex) ordinal++;
            }
            if (readingChapters > 0)
                return UiText.Get("第 {0} / {1} 章", Math.Max(1, ordinal), readingChapters);
        }
        return pages;
    }

    private string RemainingTimeLabel(string pages)
    {
        if (_footnoteProgressSuppressed || (!_isPdf && (IsMangaMode || IsAuxiliaryChapter(_chapterIndex)))) return pages;
        if (_readingWords is not { HasPace: true } words) return UiText.Get("阅读速度估计中");
        var seconds = words.RemainingSeconds(_readerHost, _epubDocument, _chapterIndex, _bookPageCounts,
            allowBookScan: !IsPowerSavingActive && _isReaderForeground);
        return seconds is not null ? UiText.Get("剩余约 {0}", ReaderReadingTimeEstimate.FormatDuration(seconds)) : pages;
    }

    private void RefreshPositionLabels()
    {
        if (_isPdf) UpdatePdfLabels();
        else UpdateEpubLabels();
    }
}
