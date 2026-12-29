using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public sealed record NativePdfNote(Guid Id, int Page, string Label, string Quote, string Note, string Color);

public partial class ReaderPage
{
    private bool _placingPdfNote;
    private ReaderAnnotation? _pdfNoteDraft;

    private NativePdfReaderHost PdfSurface => _ready && !_disposed && _readerHost is NativePdfReaderHost pdf
        ? pdf : throw new InvalidOperationException(UiText.Get("请先打开一本书。"));

    private async Task OpenPdfAsync(
        string path,
        Task<IReadOnlyList<ReaderBookmark>> bookmarksTask,
        CancellationToken cancellationToken)
    {
        _isPdf = true;
        TypographyLabel.Text = UiText.Get("显示");
        LoadingDetailText.Text = UiText.Get("正在渲染 PDF 页面…");
        var annotationsRevision = _annotationRefreshRevision;
        var annotationsTask = _modules.Reader.Data.GetAnnotationsAsync(_bookFile!.Id, cancellationToken);

        var resume = await _modules.Reader.Data.GetProgressAsync(_bookFile!.Id, cancellationToken);
        var savedProgress = _jump ?? resume;
        if (_jump is null) _lastSavedProgress = savedProgress;
        var initialPage = Math.Max(1, (savedProgress?.ChapterIndex ?? 0) + 1);

        var host = new NativePdfReaderHost { Focusable = false };
        _readerHost = host;
        AttachNativePresentationFrameHost();
        _mangaSettingsInitialized = false;
        RefreshReaderAppearance();
        host.WebMessageReceived += OnReaderWebMessage;
        ReaderHostSlot.Content = host.View;

        _pdfPageCount = await host.PrepareDocumentAsync(path, cancellationToken);
        if (_pdfPageCount <= 0) throw new InvalidOperationException("这个 PDF 没有可显示的页面。");
        _bookmarks.AddRange(await bookmarksTask);
        await LoadInitialAnnotationsAsync(annotationsTask, annotationsRevision, cancellationToken);
        ApplyHostAnnotations(host);
        // Sync global PdfZoom chip with this book's remembered zoom before applying.
        var bookZoom = _shell.Preferences.Current.GetEffectivePdfZoom(_bookFile!.Id);
        if (Math.Abs(_shell.Preferences.Current.PdfZoom - bookZoom) > 0.01)
        {
            _shell.Preferences.Update(value => value with { PdfZoom = bookZoom });
        }

        await host.SetDisplayModeAsync(DesiredPdfDisplayMode);
        await host.SetFitModeAsync(DesiredPdfFitMode);
        if (_shell.Preferences.Current.PdfAutoCrop)
        {
            await host.SetAutoCropMarginsAsync(true);
        }
        initialPage = Math.Clamp(initialPage, 1, _pdfPageCount);
        if (_jump is null && savedProgress is not null)
        {
            var syncedMarker = await _modules.Reader.Data.GetSyncedPositionMarkerAsync(_bookFile!.Id, cancellationToken);
            if (syncedMarker is not null)
            {
                if (syncedMarker.PreviousLocalProgress is { } aheadLocal)
                {
                    resume = aheadLocal;
                    initialPage = Math.Clamp(aheadLocal.ChapterIndex + 1, 1, _pdfPageCount);
                    _pendingSyncedPositionConflict = (aheadLocal, syncedMarker);
                    _handledSyncedMarkerAt = syncedMarker.SyncedAt;
                }
                else if (Math.Clamp(syncedMarker.ChapterIndex + 1, 1, _pdfPageCount) == initialPage)
                {
                    _activeSyncedMarker = syncedMarker with { ChapterIndex = initialPage - 1 };
                    _handledSyncedMarkerAt = syncedMarker.SyncedAt;
                }
            }
        }
        host.RestoreMobilePageSettings(resume?.Fragment);
        var target = new Uri(new Uri(path).AbsoluteUri + $"#page={initialPage}");
        if (!await host.NavigateAsync(target, cancellationToken))
            throw new InvalidOperationException(host.LastError ?? "阅读器无法加载 PDF。");

        await ApplyPdfZoomAsync(host);
        if (_jump is null) await host.RestoreMobilePositionAsync(resume?.Fragment);
        else await RevealPdfAnchorAsync(host, _jump.Fragment, _jump.ContentPosition?.TextOffset, cancellationToken);
        host.SetResumeMarker(ToResumeMarker(_activeSyncedMarker));
        _pdfPage = host.PageNumber;
        BuildPdfToc(host.CachedDocumentInfo);
        UpdatePdfLabels();
        LoadingPanel.IsVisible = false;
        _ready = true;
        if (_isReaderForeground && !_listeningClock.IsPlaying) _activityClock.Resume(DateTimeOffset.UtcNow);
        RequestNativePresentationFrame();
        NotifyNativeState();
        if (_pendingSyncedPositionConflict is not null)
            _ = ResolvePendingSyncedPositionConflictAsync();
    }

    public void NativePlacePdfNote(bool enabled)
    {
        var pdf = PdfSurface;
        CancelPendingDelayedTap();
        pdf.CancelPointerInteraction();
        ClearSelection();
        _pdfNoteDraft = null;
        _placingPdfNote = enabled;
        SetChromeVisible(false);
    }

    private void StartPdfNote(int page, double x, double y)
    {
        if (!_placingPdfNote || _bookFile is null || page < 1 || page > _pdfPageCount) return;
        _placingPdfNote = false;
        _pdfNoteDraft = new ReaderAnnotation
        {
            BookId = _book.Id, BookFileId = _bookFile.Id, ChapterPath = $"{PdfPageChapterPrefix}{page}",
            Fragment = ReaderPdfPointAnchor.Encode(x, y), SelectedText = FormatPdfPageTitle(page),
            UnderlineStyle = "marker", Color = _shell.Preferences.Current.ReaderHighlightColor
        };
        NotifyNativeState();
        NativeDialogRequested?.Invoke(new NativeReaderDialog("pageNote", UiText.Get("批注"), _pdfNoteDraft.SelectedText,
            _pdfNoteDraft.Id, string.Empty, _pdfNoteDraft.UnderlineStyle, _pdfNoteDraft.Color));
    }

    public async Task NativeSavePdfNoteAsync(Guid id, string note, string? color)
    {
        if (_pdfNoteDraft is not { } draft || draft.Id != id || draft.BookFileId != _bookFile?.Id
            || string.IsNullOrWhiteSpace(note)) throw new InvalidOperationException(UiText.Get("操作失败"));
        draft.Note = note.Trim();
        draft.Color = MobilePreferences.NormalizeReaderHighlightColor(color);
        await SaveAnnotationAsync(draft);
        if (_pdfNoteDraft == draft) _pdfNoteDraft = null;
    }

    public NativePdfNote[] NativePdfNotes()
    {
        var pdf = PdfSurface;
        return _annotations.Select(a => (Note: a, Page: PdfMarkup.Page(a.ChapterPath)))
            .Where(x => x.Page > 0 && x.Page <= pdf.PageCount)
            .OrderBy(x => x.Page).ThenBy(x => x.Note.StartOffset).ThenBy(x => x.Note.CreatedAt)
            .Select(x => new NativePdfNote(x.Note.Id, x.Page, pdf.GetPageLabel(x.Page),
                ReaderPdfPointAnchor.TryParse(x.Note.Fragment, out _, out _) ? string.Empty : x.Note.DisplayQuote,
                x.Note.Note, x.Note.Color)).ToArray();
    }

    public async Task NativeJumpPdfNoteAsync(Guid id)
    {
        var pdf = PdfSurface;
        var note = _annotations.Find(a => a.Id == id);
        var page = note is null ? 0 : PdfMarkup.Page(note.ChapterPath);
        if (page < 1 || page > pdf.PageCount) throw new InvalidOperationException(UiText.Get("批注已不存在。"));
        await NavigatePdfManuallyAsync(() => GoToPdfPageAsync(page, annotation: note));
        if (!_disposed && pdf.PageNumber == page) pdf.SelectAnnotation(id);
    }

    private static async Task RevealPdfAnchorAsync(NativePdfReaderHost pdf, string? fragment, int? offset, CancellationToken token)
    {
        if (ReaderPdfPointAnchor.TryParse(fragment, out var x, out var y)) pdf.ScrollToPdfPoint(x, y);
        else if (offset is >= 0) pdf.ScrollToOffset(offset.Value);
        else return;
        await pdf.RefreshViewportAsync(token);
    }

    public async Task NativePdfHistoryAsync(int direction)
    {
        var pdf = PdfSurface;
        await NavigatePdfManuallyAsync(async () =>
        {
            if (!await pdf.NavigateMobileHistoryAsync(direction, _lifetime.Token) || _disposed) return;
            pdf.SetHandToolMode(IsPdfPannable);
            _pdfPage = pdf.PageNumber;
            UpdatePdfLabels();
            await SaveProgressSoonAsync(force: true);
        });
    }

    private async Task NavigatePdfManuallyAsync(Func<Task> navigate)
    {
        MarkNativeNavigation();
        ClearSelection();
        _tts?.NotifyManualNavigation();
        PauseSpeechForManualNavigation();
        try
        {
            await navigate();
            ScheduleSpeechRestartAfterNavigation();
        }
        finally { ResumePendingSpeechRestartIfIdle(); }
    }

    public async Task NativeCalibratePdfAsync(int? printedPage)
    {
        var pdf = PdfSurface;
        if (printedPage is < 1 or > 1_000_000) throw new InvalidOperationException(UiText.Get("操作失败"));
        pdf.SetPageNumberOffset(printedPage - pdf.PageNumber);
        BuildPdfToc(pdf.CachedDocumentInfo);
        UpdatePdfLabels();
        if (!await SaveProgressSoonAsync(force: true)) throw new InvalidOperationException(UiText.Get("操作失败"));
    }

    public Task NativeJumpPdfLabelAsync(string label)
    {
        var target = PdfSurface.FindLabeledPage(label);
        if (target < 1) throw new InvalidOperationException(UiText.Get("未找到对应书页。"));
        return NativeJumpPdfPageAsync(target);
    }

    public string NativePdfLabel(int page) => PdfSurface.GetPageLabel(page);
    public Task<byte[]?> NativePdfThumbnailAsync(int page, CancellationToken token) => PdfSurface.RenderThumbnailBytesAsync(page, token);
}
