using System.Globalization;
using Libzora.Core;

namespace Libzora;

/// <summary>
/// Handles live synced reading position updates, planted resume flags, and
/// ahead-position conflict choice prompts in the desktop reader.
/// </summary>
public partial class MainWindow
{
    private (ReaderProgressRow Local, ReaderSyncedPositionMarker Remote)? _readerPendingSyncedPositionConflict;
    private DateTimeOffset? _readerHandledSyncedMarkerAt;
    private bool _readerPromptingSyncedPositionConflict;
    private (long Generation, Guid Id)? _readerOpenedReadingDataReset;
    private bool _readerBookExistedInLibrary;
    private bool _readerSuppressProgressSaveAfterRemoteReset;

    private void ResetDesktopSyncedPositionTracking()
    {
        _readerPendingSyncedPositionConflict = null;
        _readerHandledSyncedMarkerAt = null;
        _readerPromptingSyncedPositionConflict = false;
        _readerOpenedReadingDataReset = null;
        _readerBookExistedInLibrary = false;
        _readerSuppressProgressSaveAfterRemoteReset = false;
    }

    internal Task RefreshOpenReaderAfterS3SyncAsync() =>
        RefreshOpenReaderAfterS3SyncCoreAsync(allowDuringOpenCompletion: false);

    private async Task RefreshOpenReaderAfterS3SyncCoreAsync(bool allowDuringOpenCompletion)
    {
        if (!allowDuringOpenCompletion && _bookOpenInProgress > 0)
        {
            _pendingOpenReaderRefreshAfterS3Sync = true;
            return;
        }
        if (!ReaderRoot.IsVisible || _readerBookFile is not { } file) return;
        var token = _readerSession.GetTokenOr(_lifetimeCancellation.Token);
        if (token.IsCancellationRequested) return;
        try
        {
            if (_readerBookExistedInLibrary && _readerBookCard is { } openCard)
            {
                var currentBook = await _library.GetBookAsync(openCard.Book.Id, token);
                if (token.IsCancellationRequested || _readerBookFile?.Id != file.Id) return;
                if (currentBook is null || !currentBook.Files.Any(candidate => candidate.Id == file.Id))
                {
                    var removedTitle = openCard.Title;
                    await CloseReaderCoreAsync(animate: false, persistState: false);
                    SetTaskStatus(T("《{0}》已在其他设备上移除，已返回书库。", removedTitle));
                    return;
                }
            }

            var currentReset = await _readerData.GetReadingDataResetAsync(token);
            if (token.IsCancellationRequested || _readerBookFile?.Id != file.Id) return;
            if (currentReset != _readerOpenedReadingDataReset)
            {
                _readerOpenedReadingDataReset = currentReset;
                await HandleRemoteReadingDataResetInOpenReaderAsync(file, token);
                if (token.IsCancellationRequested || _readerBookFile?.Id != file.Id) return;
            }

            // An imported Kindle or phone sample can change the weighted pace mid-book.
            if (_readerWords is { } words) await words.LoadAsync();
            token.ThrowIfCancellationRequested();
            await RefreshReaderAnnotationsAsync(token);
            if (SupportsReaderPageTabs) await UpdateReaderPageTabsAsync(file.Id, token);
            if (token.IsCancellationRequested || _readerBookFile?.Id != file.Id) return;
            if (IsLinuxReaderTextFallbackActive())
                ApplyLinuxReaderTextFallbackAnnotationRanges();
            if (_readerIsPdf)
                await ApplySavedReaderPdfAnnotationsAsync(token);
            else if (CurrentReaderHost is { } host)
                await ApplySavedAnnotationsAsync(host, token);
            HideReaderAnnotationHoverPopup();
            await RefreshReaderBookmarksAsync(token);
            await UpdateReaderBookmarkIndicatorAsync();
            // Do not jump reading position or pop up a position-conflict prompt
            // mid-reading; synced reading positions are applied when opening a book.
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private async Task HandleRemoteReadingDataResetInOpenReaderAsync(
        BookFile file,
        CancellationToken token)
    {
        // Discard any debounced checkpoint or reading-time slice captured
        // before the remote reset so closing without further reading does not
        // write pre-reset state into the new reading generation.
        Interlocked.Increment(ref _readerProgressSaveSequence);
        _readerSuppressProgressSaveAfterRemoteReset = true;
        _readerPendingSyncedPositionConflict = null;
        _readerHandledSyncedMarkerAt = null;
        ClearActiveReaderSyncedMarker(clearPersisted: false);
        _readerWords?.StopBookScan();
        ResetReaderReadingTime(DateTimeOffset.UtcNow);

        var bookId = _readerBookCard?.Book.Id ?? file.BookId;
        _readerWords = new ReaderWordSession(_readerData, bookId, file.Id, RefreshReaderPaceLabel, token,
            readingEpoch: _readerOpenedReadingDataReset, guardReset: true);
        _readerChapterIndex = 0;
        _readerPdfPage = 1;
        _readerScrollPosition = 0;
        _readerScrollRatio = 0;
        _readerCurrentFragment = null;
        _readerRestoredProgress = null;

        if (_readerIsPdf)
        {
            if (CurrentReaderHost is not null && _readerPdfPages.Count > 0)
            {
                var startRow = new ReaderProgressRow(
                    bookId, file.Id, "pdf:page:1", null, 0, 0, 0, 0, DateTimeOffset.UtcNow);
                await JumpDesktopReaderToProgressRowAsync(startRow, plantMarker: null, token);
            }
            return;
        }

        if (_readerDocument is { Chapters.Count: > 0 } && CurrentReaderHost is not null)
        {
            var firstChapterPath = Path.GetRelativePath(
                    _readerDocument.RootPath,
                    _readerDocument.Chapters[0])
                .Replace('\\', '/');
            var startRow = new ReaderProgressRow(
                bookId, file.Id, firstChapterPath, null, 0, 0, 0, _readerLayout.FlowMode, DateTimeOffset.UtcNow);
            await JumpDesktopReaderToProgressRowAsync(startRow, plantMarker: null, token);
        }
    }

    private async Task ResolvePendingDesktopSyncedPositionConflictAsync(CancellationToken token)
    {
        var pending = _readerPendingSyncedPositionConflict;
        _readerPendingSyncedPositionConflict = null;
        if (pending is null || !ReaderRoot.IsVisible) return;
        try
        {
            if (_readerOpenTransition is { } transition)
                await transition.Completion.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch
        {
        }
        if (!ReaderRoot.IsVisible || token.IsCancellationRequested) return;
        await PromptDesktopSyncedPositionConflictAsync(pending.Value.Local, pending.Value.Remote, token);
    }

    private async Task PromptDesktopSyncedPositionConflictAsync(
        ReaderProgressRow localPos,
        ReaderSyncedPositionMarker remoteMarker,
        CancellationToken token)
    {
        if (!ReaderRoot.IsVisible || _readerBookFile is null || _readerPromptingSyncedPositionConflict) return;
        _readerPromptingSyncedPositionConflict = true;
        try
        {
            var localLabel = FormatDesktopReadingPositionSummary(localPos);
            var remoteLabel = FormatDesktopReadingPositionSummary(DesktopMarkerToProgressRow(remoteMarker));
            var useRemote = await ConfirmAsync(
                T("同步阅读位置"),
                T("当前设备的阅读位置（{0}）比其他设备同步的位置（{1}）更靠后。请选择以哪个位置为准？",
                    localLabel, remoteLabel),
                primaryText: T("以同步位置为准"),
                cancellationToken: token,
                allowDiagnosticAutoConfirm: false,
                cancelText: T("以本地位置为准"));

            if (!ReaderRoot.IsVisible || token.IsCancellationRequested) return;
            if (useRemote)
            {
                await JumpDesktopReaderToSyncedMarkerAsync(remoteMarker, token);
            }
            else
            {
                await KeepDesktopLocalPositionAfterConflictAsync(localPos, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            _readerPromptingSyncedPositionConflict = false;
        }
    }

    private async Task KeepDesktopLocalPositionAfterConflictAsync(
        ReaderProgressRow localPos,
        CancellationToken token)
    {
        if (!ReaderRoot.IsVisible || _readerBookFile is null) return;
        ClearActiveReaderSyncedMarker(clearPersisted: true);

        var live = BuildDesktopLiveProgressRow();
        if (live is null || !AreSameDesktopProgressRows(live, localPos))
            await JumpDesktopReaderToProgressRowAsync(localPos, plantMarker: null, token);

        var updated = (BuildDesktopLiveProgressRow() ?? localPos) with
        {
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _readerData.SaveProgressAsync(updated, token);
        _localSyncChanges.MarkChanged();
    }

    private async Task JumpDesktopReaderToSyncedMarkerAsync(
        ReaderSyncedPositionMarker remoteMarker,
        CancellationToken token)
    {
        if (!ReaderRoot.IsVisible || _readerBookFile is not { } file) return;
        var target = DesktopMarkerToProgressRow(remoteMarker);
        var cleanMarker = remoteMarker with { PreviousLocalProgress = null };
        await JumpDesktopReaderToProgressRowAsync(target, plantMarker: cleanMarker, token);
        if (remoteMarker.PreviousLocalProgress is not null)
            _ = ObserveReaderTaskAsync(_readerData.ClearSyncedPositionMarkerAsync(file.Id, CancellationToken.None));
    }

    internal async Task JumpDesktopReaderToProgressRowAsync(
        ReaderProgressRow target,
        ReaderSyncedPositionMarker? plantMarker,
        CancellationToken token)
    {
        if (!ReaderRoot.IsVisible || _readerBookFile is null) return;
        if (_readerIsPdf)
        {
            var page = Math.Clamp(target.ChapterIndex + 1, 1, Math.Max(1, _readerPdfPages.Count));
            if (!await NavigatePdfPageCoreAsync(page, token, saveProgress: false, syncTocSelection: true))
                return;
            if (CurrentReaderHost is IPdfReadingHost pdfHost && !string.IsNullOrWhiteSpace(target.Fragment))
                await pdfHost.RestoreViewStateAsync(target.Fragment, target.ScrollPosition);
            if (plantMarker is not null)
            {
                _readerActiveSyncedMarker = plantMarker with { ChapterIndex = _readerPdfPage - 1 };
                (CurrentReaderHost as IReaderResumeMarkerHost)?.SetResumeMarker(ToResumeMarker(_readerActiveSyncedMarker));
                _readerSyncedMarkerScrollOrigin = _readerScrollPosition;
                _readerSyncedMarkerScrollArmed = true;
            }
            else
            {
                ClearActiveReaderSyncedMarker(clearPersisted: true);
            }
            UpdateReaderToolbar();
            await UpdateReaderBookmarkIndicatorAsync();
            return;
        }

        if (_readerDocument is null || CurrentReaderHost is not { } host) return;
        var resolved = ValidateReaderProgress(_readerDocument, target);
        if (resolved is null) return;
        var chapter = Math.Clamp(resolved.ChapterIndex, 0, _readerDocument.Chapters.Count - 1);
        _readerChapterIndex = chapter;
        _readerScrollPosition = resolved.ScrollPosition;
        _readerCurrentFragment = DecodeReaderFragment(resolved.Fragment);
        _readerRestoredProgress = resolved;
        _readerActiveSyncedMarker = plantMarker is not null
            ? plantMarker with
            {
                ChapterIndex = chapter,
                ScrollPosition = resolved.ScrollPosition,
                Fragment = resolved.Fragment,
                ContentPosition = resolved.ContentPosition
            }
            : null;

        var uri = new Uri(_readerDocument.Chapters[chapter]);
        if (resolved.ContentPosition is null
            && resolved.ScrollPosition <= 0
            && !string.IsNullOrWhiteSpace(_readerCurrentFragment))
        {
            uri = new Uri(uri.AbsoluteUri + "#" + Uri.EscapeDataString(_readerCurrentFragment));
        }

        if (!await NavigateReaderHostAndWaitAsync(host, uri, token)) return;
        if (_readerActiveSyncedMarker is not null)
        {
            (host as IReaderResumeMarkerHost)?.SetResumeMarker(ToResumeMarker(_readerActiveSyncedMarker));
            _readerSyncedMarkerScrollOrigin = _readerScrollPosition;
            _readerSyncedMarkerScrollArmed = true;
        }
        else
        {
            ClearActiveReaderSyncedMarker(clearPersisted: true);
        }
        SetReaderTocSelectionForLocation(_readerChapterIndex, _readerCurrentFragment);
        await UpdateReaderScrollStateAsync(host);
        UpdateReaderToolbar();
        await UpdateReaderBookmarkIndicatorAsync();
    }

    private ReaderProgressRow? BuildDesktopLiveProgressRow()
    {
        if (_readerBookCard is null || _readerBookFile is null) return null;
        if (_readerIsPdf)
        {
            return new ReaderProgressRow(
                _readerBookCard.Book.Id,
                _readerBookFile.Id,
                $"pdf:page:{_readerPdfPage}",
                (CurrentReaderHost as IPdfReadingHost)?.CaptureViewState(),
                Math.Max(0, _readerPdfPage - 1),
                Math.Max(0, (int)Math.Round(_readerScrollPosition)),
                CalculateReaderProgressPercent(),
                0,
                DateTimeOffset.UtcNow);
        }

        var nativeReader = CurrentReaderHost as IReaderPositionHost;
        var contentPosition = nativeReader?.CaptureContentPosition()
            ?? _readerRestoredProgress?.ContentPosition;
        var nativeState = nativeReader?.GetScrollState();
        var chapterCount = _readerDocument?.Chapters.Count ?? 0;
        var chapterPercent = nativeState is { } state && chapterCount > 0
            ? Math.Clamp((_readerChapterIndex + state.Ratio) * 100d / chapterCount, 0d, 100d)
            : CalculateReaderProgressPercent();
        return new ReaderProgressRow(
            _readerBookCard.Book.Id,
            _readerBookFile.Id,
            GetReaderChapterPath() ?? string.Empty,
            _readerCurrentFragment,
            Math.Max(0, _readerChapterIndex),
            Math.Max(0, (int)Math.Round(nativeState?.Position ?? _readerScrollPosition)),
            chapterPercent,
            nativeReader is not null ? nativeReader.IsPaginated ? 1 : 0 : _readerLayout.FlowMode,
            DateTimeOffset.UtcNow)
        {
            ContentPosition = ReaderContentPosition.Validate(contentPosition)
        };
    }

    private string FormatDesktopReadingPositionSummary(ReaderProgressRow row)
    {
        var percent = $"{Math.Clamp(row.ProgressPercent, 0, 100):0}%";
        if (_readerIsPdf)
        {
            var page = Math.Clamp(row.ChapterIndex + 1, 1, Math.Max(1, _readerPdfPages.Count));
            return $"{T("第 {0} 页", page)} · {percent}";
        }
        var index = Math.Max(0, row.ChapterIndex);
        var title = _readerDocument?.ChapterTitles.ElementAtOrDefault(index);
        if (string.IsNullOrWhiteSpace(title))
            title = T("第 {0} 章", index + 1);
        return $"{title.Trim()} · {percent}";
    }

    private static ReaderProgressRow DesktopMarkerToProgressRow(ReaderSyncedPositionMarker marker) =>
        new(
            marker.BookId,
            marker.BookFileId,
            marker.ChapterPath,
            marker.Fragment,
            marker.ChapterIndex,
            marker.ScrollPosition,
            marker.ProgressPercent,
            marker.FlowMode,
            marker.SyncedAt)
        {
            ContentPosition = marker.ContentPosition
        };

    internal static bool IsDesktopProgressAheadOfRemote(ReaderProgressRow local, ReaderSyncedPositionMarker remote) =>
        IsDesktopProgressAheadOfRemote(local, DesktopMarkerToProgressRow(remote));

    internal static bool IsDesktopProgressAheadOfRemote(ReaderProgressRow local, ReaderProgressRow remote)
    {
        if (AreSameDesktopProgressRows(local, remote)) return false;

        var isPdf = remote.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase)
            || local.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase);
        if (isPdf)
        {
            if (local.ChapterIndex != remote.ChapterIndex)
                return local.ChapterIndex > remote.ChapterIndex;
            if (TryParseDesktopPdfPanY(local.Fragment, out var ly) && TryParseDesktopPdfPanY(remote.Fragment, out var ry))
                return ly > ry + 0.02;
            return local.ProgressPercent > remote.ProgressPercent + 0.05;
        }

        if (local.ChapterIndex != remote.ChapterIndex)
            return local.ChapterIndex > remote.ChapterIndex;

        if (local.ContentPosition is { } lp && remote.ContentPosition is { } rp)
        {
            if (lp.CompareImagePosition(rp) is { } imageOrder) return imageOrder > 0;
            if (lp.ImageIndex is { } li && rp.ImageIndex is { } ri && li != ri)
                return li > ri;
            if (lp.TextOffset >= 0 && rp.TextOffset >= 0 && lp.TextOffset != rp.TextOffset)
                return lp.TextOffset > rp.TextOffset;
        }

        if (local.ScrollPosition != remote.ScrollPosition)
            return local.ScrollPosition > remote.ScrollPosition;

        return local.ProgressPercent > remote.ProgressPercent + 0.05;
    }

    internal static bool AreSameDesktopReadingPosition(ReaderProgressRow local, ReaderSyncedPositionMarker remote) =>
        AreSameDesktopProgressRows(local, DesktopMarkerToProgressRow(remote));

    private static bool AreSameDesktopProgressRows(ReaderProgressRow local, ReaderProgressRow remote)
    {
        if (local.ChapterIndex != remote.ChapterIndex) return false;
        var isPdf = remote.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase)
            || local.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase);
        if (isPdf)
        {
            if (TryParseDesktopPdfPanY(local.Fragment, out var ly) && TryParseDesktopPdfPanY(remote.Fragment, out var ry))
                return Math.Abs(ly - ry) <= 0.02;
            return true;
        }
        if (local.ContentPosition is { } lp && remote.ContentPosition is { } rp)
        {
            if (lp.CompareImagePosition(rp) is { } imageOrder) return imageOrder == 0;
            if (lp.ImageIndex != rp.ImageIndex) return false;
            if (lp.TextOffset != rp.TextOffset) return false;
            if (lp.TextOffset >= 0 || lp.ImageIndex is not null) return true;
        }
        return local.ScrollPosition == remote.ScrollPosition;
    }

    private static bool TryParseDesktopPdfPanY(string? fragment, out double panY)
    {
        panY = 0;
        if (string.IsNullOrWhiteSpace(fragment) || !fragment.StartsWith("pdf-view:", StringComparison.Ordinal))
            return false;
        var parts = fragment[9..].Split(';');
        return parts.Length >= 3
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out panY)
            && double.IsFinite(panY);
    }
}
