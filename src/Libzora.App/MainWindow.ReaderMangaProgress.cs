using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Reader;

namespace Libzora;

public partial class MainWindow
{
    // Freeze the page weights for a drag. A background count refresh must not
    // move the target between the last preview and pointer release.
    private int[]? _mangaDragCounts;
    private EpubReaderDocument? _mangaDragDocument;
    private bool _mangaDragMoved;
    private CancellationTokenSource? _mangaPreviewCancellation;
    private (string Path, double Ratio)? _mangaPreviewKey;
    private (int[]? Counts, int Chapter, int Pages, int First, int Total) _mangaProgressRange;

    private int[] GetMangaProgressCounts()
    {
        if (_mangaDragCounts is { } snapshot) return snapshot;
        if (_readerDocument is not { Chapters.Count: > 0 } document) return [];
        if (_readerBookPageCounts.Length != document.Chapters.Count)
        {
            // A freshly opened book can be scrubbed before pagination starts.
            _readerBookPageCounts = document.Chapters
                .Select(path => IsAuxiliaryReaderChapterPath(document, path) ? 0 : 1).ToArray();
        }
        if ((uint)_readerChapterIndex < (uint)_readerBookPageCounts.Length
            && _readerBookPageCounts[_readerChapterIndex] > 0
            && CurrentReaderHost is NativeReaderHost { PageCount: > 0 } host)
        {
            _readerBookPageCounts[_readerChapterIndex] = host.IsLayoutComplete
                ? host.PageCount : Math.Max(host.PageCount, _readerBookPageCounts[_readerChapterIndex]);
        }
        return _readerBookPageCounts;
    }

    private void UpdateMangaProgressSlider()
    {
        if (ReaderProgressSlider is null || _readerSliderDragging) return;
        var counts = GetMangaProgressCounts();
        if ((uint)_readerChapterIndex >= (uint)counts.Length) return;
        var webtoon = IsReaderMangaVerticalScroll;
        var pages = counts[_readerChapterIndex];
        // Avoid rescanning a long spine on every webtoon scroll event.
        if (!ReferenceEquals(_mangaProgressRange.Counts, counts)
            || _mangaProgressRange.Chapter != _readerChapterIndex || _mangaProgressRange.Pages != pages)
        {
            var (first, totalPages) = ReaderBookProgressPolicy.ResolveBookPagePosition(counts, _readerChapterIndex, 1, 0);
            _mangaProgressRange = (counts, _readerChapterIndex, pages, first, totalPages);
        }
        var total = _mangaProgressRange.Total;
        var position = _mangaProgressRange.First + (webtoon
            ? _readerScrollRatio * pages : GetReaderChapterPagePosition().CurrentPage - 1);
        _readerProgressSliderUpdating = true;
        try
        {
            ReaderProgressSlider.Minimum = 1;
            ReaderProgressSlider.Maximum = webtoon ? total + 1d : total;
            ReaderProgressSlider.Value = Math.Clamp(position, 1, ReaderProgressSlider.Maximum);
        }
        finally { _readerProgressSliderUpdating = false; }
    }

    internal static (int Chapter, double Ratio) MapMangaProgress(int[] counts, double value, bool webtoon)
    {
        var total = counts.Sum(n => (long)Math.Max(0, n));
        if (total == 0) return (-1, 0);
        if (webtoon)
            return ReaderBookProgressPolicy.MapScrollPercentToChapterTarget(counts, (value - 1) * 100 / total);
        // Round to a sheet before deciding which chapter owns the destination.
        var page = Math.Clamp(Math.Round(value), 1, total);
        for (var index = 0; index < counts.Length; index++)
        {
            var count = counts[index];
            if (count <= 0) continue;
            if (page <= count) return (index, count > 1 ? (page - 1) / (count - 1) : 0);
            page -= count;
        }
        return (-1, 0);
    }

    private (int Chapter, double Ratio) ResolveMangaProgress(EpubReaderDocument document, double value)
    {
        var target = MapMangaProgress(GetMangaProgressCounts(), value, IsReaderMangaVerticalScroll);
        // Completing a progressive EPUB may reorder the initial spine while the pointer is down.
        if (_mangaDragDocument is { } initial && !ReferenceEquals(initial, document)
            && (uint)target.Chapter < (uint)initial.Chapters.Count)
            return (FindDesktopEpubChapterIndex(document, initial.Chapters[target.Chapter]), target.Ratio);
        return target;
    }

    private async Task NavigateMangaProgressAsync(double value)
    {
        if (_readerDocument is not { } document) return;
        var (index, ratio) = ResolveMangaProgress(document, value);
        if ((uint)index >= (uint)document.Chapters.Count) return;
        var path = document.Chapters[index];
        if (!IsPathInside(document.RootPath, path)) return;
        var item = new EpubReaderNavigationItem(GetReaderChapterDisplayName(index), new Uri(path).AbsoluteUri, index);
        var direction = index == _readerChapterIndex ? ratio.CompareTo(_readerScrollRatio) : index.CompareTo(_readerChapterIndex);
        await NavigateToReaderItemCoreAsync(item, ReaderToken, ReaderNavigationIntent.Progress, direction, ratio);
    }

    private void ShowMangaProgressPreview(Thumb thumb)
    {
        if (_readerDocument is not { } document) return;
        var value = ReaderProgressSlider.Value;
        var (index, ratio) = ResolveMangaProgress(document, value);
        if ((uint)index >= (uint)document.Chapters.Count) return;
        var path = document.Chapters[index];
        if (!IsPathInside(document.RootPath, path)) return;
        var position = IsReaderMangaVerticalScroll
            ? $"{(value - 1) / Math.Max(1, ReaderProgressSlider.Maximum - 1):P0}"
            : T("第 {0} 页", (int)Math.Round(value));
        var key = (path, ratio);
        if (_mangaPreviewKey == key && ReaderChapterPreviewPopup.IsOpen) return;
        ClearMangaProgressPreview();
        _mangaPreviewKey = key;
        _readerChapterPreviewRequestVersion++;
        ReaderChapterPreviewBodyText.IsVisible = false;
        ReaderChapterPreviewTitleText.Text = $"{GetReaderChapterDisplayName(index)} · {position}";
        OpenReaderChapterPreview(thumb, placeAbove: true);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ReaderToken);
        _mangaPreviewCancellation = cancellation;
        _ = LoadMangaProgressPreviewAsync(document, index, ratio, cancellation);
    }

    private async Task LoadMangaProgressPreviewAsync(
        EpubReaderDocument document, int index, double ratio, CancellationTokenSource cancellation)
    {
        try
        {
            var path = document.Chapters[index];
            if (_readerEpubPreparationSession is { IsComplete: false } session)
            {
                // Use the same sanitized extraction pipeline as a real chapter turn.
                var token = cancellation.Token;
                await Task.Run(() => session.EnsureChapterReadyAsync(index, token), token);
                token.ThrowIfCancellationRequested();
            }
            // The thumbnail service serializes decodes and bounds its image cache.
            var png = await MangaThumbnail.LoadAsync(path, ratio, cancellation.Token, IsReaderMangaVerticalScroll);
            if (png is null || cancellation.IsCancellationRequested || !IsReaderMangaMode
                || !ReferenceEquals(cancellation, _mangaPreviewCancellation)
                || !_readerSliderPreviewVisible || !ReaderChapterPreviewPopup.IsOpen) return;
            if (!ReferenceEquals(document, _readerDocument))
            {
                // A progressive session may have just finished. Only accept an
                // image that still resolves to the same chapter in the new spine.
                if (_readerDocument is not { } completed || !ReferenceEquals(_mangaDragDocument, document)
                    || FindDesktopEpubChapterIndex(completed, path) < 0) return;
            }
            using var stream = new MemoryStream(png, writable: false);
            ReaderMangaPreviewImage.Source = new Bitmap(stream);
            ReaderMangaPreviewImage.IsVisible = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            // Damaged or unavailable images leave the page label usable.
        }
        finally
        {
            if (ReferenceEquals(_mangaPreviewCancellation, cancellation)) _mangaPreviewCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ClearMangaProgressPreview()
    {
        _mangaPreviewCancellation?.Cancel();
        _mangaPreviewCancellation = null;
        _mangaPreviewKey = null;
        if (ReaderMangaPreviewImage is null) return;
        var previous = ReaderMangaPreviewImage.Source as Bitmap;
        ReaderMangaPreviewImage.Source = null;
        ReaderMangaPreviewImage.IsVisible = false;
        previous?.Dispose();
    }

    private void CancelMangaProgressDrag()
    {
        if (_mangaDragCounts is null && _mangaPreviewKey is null) return;
        _mangaDragCounts = null;
        _mangaDragDocument = null;
        _mangaDragMoved = false;
        _readerSliderDragging = false;
        _readerSliderPreviewVisible = false;
        HideReaderCompactHoverLabel();
    }
}
