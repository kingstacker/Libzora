using Avalonia.Interactivity;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

public partial class MainWindow
{
    private readonly ITtsMediaControls? _readerMediaControls;

    private void UpdateReaderMediaControls()
    {
        if (_readerMediaControls is null) return;
        if (!_readerTtsSettings.SystemMediaControls || _readerBookCard is not { } book
            || !IsReaderTtsActiveState(_readerTts.State) || _readerTts.IsSelectionPlayback)
        {
            _readerMediaControls.Clear();
            return;
        }
        var cover = string.IsNullOrWhiteSpace(book.Book.CoverPath)
            ? null : Path.Combine(book.DataRoot, book.Book.CoverPath);
        var chapter = _readerIsPdf ? T("第 {0} 页", _readerPdfPage) : GetReaderChapterDisplayName(_readerChapterIndex);
        if (_readerTts.GetMediaInfo(book.Title, book.Authors, chapter, cover) is not { } media)
        {
            _readerMediaControls.Clear();
            return;
        }
        _readerMediaControls.Update(media, command => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(book, _readerBookCard) && _readerTtsSettings.SystemMediaControls)
                _readerTts.TryHandleMediaCommand(media.Generation, command);
        }));
    }

    private async void ReaderTtsMediaControlsCheck_Click(object? sender, RoutedEventArgs e)
    {
        if (_readerMediaControls is null || _readerTtsApplyingControls) return;
        _readerTtsSettings.SystemMediaControls = ReaderTtsMediaControlsCheck.IsChecked == true;
        var active = _readerTts.Settings;
        active.SystemMediaControls = _readerTtsSettings.SystemMediaControls;
        _readerTts.UpdateSettings(active);
        UpdateReaderMediaControls();
        await SaveReaderTtsSettingsAsync(_readerTtsSettings.Clone(), saveFishSettings: false);
    }
}
