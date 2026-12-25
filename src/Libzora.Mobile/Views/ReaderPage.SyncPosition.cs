using System.Globalization;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora.Mobile.Views;

/// <summary>
/// Handles live synced reading position updates, planted resume flags, and
/// user choice prompts when the local reading position is ahead of a synced
/// position received from another device.
/// </summary>
public partial class ReaderPage
{
    private (ReaderProgressRow Local, ReaderSyncedPositionMarker Remote)? _pendingSyncedPositionConflict;
    private DateTimeOffset? _handledSyncedMarkerAt;
    private bool _promptingSyncedPositionConflict;

    /// <summary>
    /// Refreshes annotations, bookmarks and synced reading position in-place
    /// after a background/SSE sync completes while this book is open.
    /// </summary>
    public async Task ApplySyncedRemoteUpdateAsync()
    {
        if (_disposed || !_ready || _bookFile is null) return;
        try
        {
            await NativeRefreshAnnotationsAsync();
            var freshBookmarks = await _modules.Reader.Data.GetBookmarksAsync(_bookFile.Id, _lifetime.Token);
            if (_disposed) return;
            _bookmarks.Clear();
            _bookmarks.AddRange(freshBookmarks);
            RefreshPositionPresentation(notifyNative: true);

            var syncedMarker = await _modules.Reader.Data.GetSyncedPositionMarkerAsync(_bookFile.Id, _lifetime.Token);
            if (_disposed || syncedMarker is null) return;
            if (_handledSyncedMarkerAt is { } handled && syncedMarker.SyncedAt <= handled) return;
            _handledSyncedMarkerAt = syncedMarker.SyncedAt;

            var live = BuildCurrentLiveProgressRow();
            if (live is null) return;

            if (AreSameReadingPosition(live, syncedMarker))
            {
                await _modules.Reader.Data.ClearSyncedPositionMarkerAsync(_bookFile.Id, _lifetime.Token);
                return;
            }

            // If either the current live reading position or the pre-sync local
            // position recorded on the marker is further ahead than the synced
            // position, ask the user which position to keep.
            var aheadCandidate = syncedMarker.PreviousLocalProgress is { } recordedAhead
                && IsLocalProgressAheadOfRemote(recordedAhead, syncedMarker)
                && !IsLocalProgressAheadOfRemote(live, recordedAhead)
                ? recordedAhead
                : live;
            if (IsLocalProgressAheadOfRemote(aheadCandidate, syncedMarker))
            {
                await PromptSyncedPositionConflictAsync(aheadCandidate, syncedMarker);
                return;
            }

            // Remote synced position is ahead of our current position: jump
            // smoothly and plant the "上次阅读位置" flag until the user turns a page.
            await JumpToSyncedMarkerAsync(syncedMarker);
        }
        catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private async Task ResolvePendingSyncedPositionConflictAsync()
    {
        var pending = _pendingSyncedPositionConflict;
        _pendingSyncedPositionConflict = null;
        if (pending is null || _disposed || !_ready) return;
        await PromptSyncedPositionConflictAsync(pending.Value.Local, pending.Value.Remote);
    }

    private async Task PromptSyncedPositionConflictAsync(
        ReaderProgressRow localPos,
        ReaderSyncedPositionMarker remoteMarker)
    {
        if (_disposed || !_ready || _bookFile is null || _promptingSyncedPositionConflict) return;
        _promptingSyncedPositionConflict = true;
        try
        {
            var localLabel = FormatReadingPositionSummary(localPos);
            var remoteLabel = FormatReadingPositionSummary(MarkerToProgressRow(remoteMarker));
            var title = UiText.Get("同步阅读位置");
            var message = UiText.Get(
                "当前设备的阅读位置（{0}）比其他设备同步的位置（{1}）更靠后。请选择以哪个位置为准？",
                localLabel,
                remoteLabel);

            string? choice;
            if (_shell.NativeChoicePrompt is { } prompt)
            {
                choice = await prompt(
                    title,
                    message,
                    [
                        ("local", UiText.Get("以本地位置为准"), false),
                        ("remote", UiText.Get("以同步位置为准"), false)
                    ],
                    _lifetime.Token);
            }
            else
            {
                var useRemote = await _shell.ConfirmAsync(title, message, UiText.Get("以同步位置为准"));
                choice = useRemote ? "remote" : "local";
            }

            if (_disposed || !_ready) return;
            if (string.Equals(choice, "remote", StringComparison.Ordinal))
            {
                await JumpToSyncedMarkerAsync(remoteMarker);
            }
            else
            {
                await KeepLocalPositionAfterConflictAsync(localPos);
            }
        }
        catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _promptingSyncedPositionConflict = false;
        }
    }

    private async Task KeepLocalPositionAfterConflictAsync(ReaderProgressRow localPos)
    {
        if (_disposed || !_ready || _bookFile is null) return;
        ClearActiveSyncedMarker(clearPersisted: true);

        var live = BuildCurrentLiveProgressRow();
        if (live is null || !AreSameProgressRows(live, localPos))
        {
            await JumpToProgressRowAsync(localPos, plantMarker: null);
        }

        var updatedLocal = (BuildCurrentLiveProgressRow() ?? localPos) with
        {
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _modules.Reader.Data.SaveProgressAsync(updatedLocal, _lifetime.Token);
        _lastSavedProgress = updatedLocal;
    }

    private async Task JumpToSyncedMarkerAsync(ReaderSyncedPositionMarker remoteMarker)
    {
        if (_disposed || !_ready || _bookFile is null) return;
        var target = MarkerToProgressRow(remoteMarker);
        var cleanMarker = remoteMarker with { PreviousLocalProgress = null };
        await JumpToProgressRowAsync(target, plantMarker: cleanMarker);
        // Clear the persisted conflict record now that the user jumped to it;
        // the planted flag stays visible on screen until the user turns a page.
        if (remoteMarker.PreviousLocalProgress is not null)
            _ = _modules.Reader.Data.ClearSyncedPositionMarkerAsync(_bookFile.Id, CancellationToken.None);
    }

    private async Task JumpToProgressRowAsync(
        ReaderProgressRow target,
        ReaderSyncedPositionMarker? plantMarker)
    {
        if (_disposed || !_ready || _bookFile is null) return;
        BeginReaderNavigation();
        ClearFootnoteNavigation();
        _tts?.NotifyManualNavigation();
        PauseSpeechForManualNavigation();
        try
        {
            if (_isPdf)
            {
                var page = Math.Clamp(target.ChapterIndex + 1, 1, Math.Max(1, _pdfPageCount));
                double? top = TryParsePdfPanY(target.Fragment, out var panY) ? panY : null;
                await GoToPdfPageAsync(page, top, _lifetime.Token);
                if (plantMarker is not null)
                {
                    _activeSyncedMarker = plantMarker with { ChapterIndex = page - 1 };
                    (_readerHost as IReaderResumeMarkerHost)?.SetResumeMarker(ToResumeMarker(_activeSyncedMarker));
                }
                else
                {
                    ClearActiveSyncedMarker(clearPersisted: true);
                }
                return;
            }

            if (_readerHost is not NativeReaderHost epub || _epubDocument is null) return;
            var resolved = ResolvePosition(target);
            if (resolved is null) return;
            var chapter = Math.Clamp(resolved.ChapterIndex, 0, _epubDocument.Chapters.Count - 1);
            var chapterPath = _epubDocument.Chapters[chapter];
            var uri = new Uri(chapterPath);
            if (resolved.ScrollPosition <= 0 && !string.IsNullOrWhiteSpace(resolved.Fragment))
                uri = new Uri(uri.AbsoluteUri + "#" + Uri.EscapeDataString(resolved.Fragment));

            _chapterIndex = chapter;
            SyncScrollNextChapterPath(epub, _chapterIndex);
            var composeOffset = resolved.ContentPosition is { TextOffset: >= 0 } pos ? pos.TextOffset : (int?)null;
            if (!await NavigateEpubAsync(
                    epub, uri, _lifetime.Token, composeOffset,
                    allowPartialCompose: composeOffset is not null,
                    startLayoutCompletion: false))
                return;

            await epub.Configure(
                _layout,
                resolved.ScrollPosition,
                resolved.Fragment,
                restoreFromProgress: true,
                showVerticalDebugBoxes: false,
                contentPosition: resolved.ContentPosition);

            if (plantMarker is not null)
            {
                _activeSyncedMarker = plantMarker with
                {
                    ChapterIndex = chapter,
                    ScrollPosition = resolved.ScrollPosition,
                    Fragment = resolved.Fragment,
                    ContentPosition = resolved.ContentPosition
                };
                epub.SetResumeMarker(ToResumeMarker(_activeSyncedMarker));
                _syncedMarkerScrollOrigin = _epubPosition;
            }
            else
            {
                ClearActiveSyncedMarker(clearPersisted: true);
            }

            UpdateEpubLabels();
            RequestNativePresentationFrame();
            NotifyNativeState();
            epub.CompleteLayoutInBackground();
        }
        finally
        {
            ResumePendingSpeechRestartIfIdle();
        }
    }

    private ReaderProgressRow? BuildCurrentLiveProgressRow()
    {
        if (_bookFile is null) return null;
        if (_isPdf)
        {
            var percent = _pdfPageCount > 0 ? Math.Clamp((double)_pdfPage / _pdfPageCount * 100d, 0d, 100d) : _overallProgress * 100d;
            return new ReaderProgressRow(
                _book.Id,
                _bookFile.Id,
                $"{PdfPageChapterPrefix}{_pdfPage}",
                _lastSavedProgress?.Fragment,
                Math.Max(0, _pdfPage - 1),
                0,
                percent,
                0,
                DateTimeOffset.UtcNow);
        }

        var contentPosition = (_readerHost as IReaderPositionHost)?.CaptureContentPosition()
            ?? _lastSavedProgress?.ContentPosition;
        return new ReaderProgressRow(
            _book.Id,
            _bookFile.Id,
            CurrentChapterPath,
            _lastSavedProgress?.Fragment,
            Math.Max(0, _chapterIndex),
            Math.Max(0, (int)Math.Round(_epubPosition)),
            Math.Clamp(_overallProgress * 100d, 0d, 100d),
            _layout.FlowMode,
            DateTimeOffset.UtcNow)
        {
            ContentPosition = ReaderContentPosition.Validate(contentPosition)
        };
    }

    private string FormatReadingPositionSummary(ReaderProgressRow row)
    {
        var percent = $"{Math.Clamp(row.ProgressPercent, 0, 100):0}%";
        if (_isPdf)
        {
            var page = Math.Clamp(row.ChapterIndex + 1, 1, Math.Max(1, _pdfPageCount));
            return $"{FormatPdfPageTitle(page)} · {percent}";
        }
        var chapterIndex = Math.Max(0, row.ChapterIndex);
        var title = _epubDocument?.ChapterTitles.ElementAtOrDefault(chapterIndex);
        if (string.IsNullOrWhiteSpace(title))
            title = UiText.Get("第 {0} 章", chapterIndex + 1);
        return $"{title.Trim()} · {percent}";
    }

    private static ReaderProgressRow MarkerToProgressRow(ReaderSyncedPositionMarker marker) =>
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

    internal static bool IsLocalProgressAheadOfRemote(ReaderProgressRow local, ReaderSyncedPositionMarker remote) =>
        IsLocalProgressAheadOfRemote(local, MarkerToProgressRow(remote));

    internal static bool IsLocalProgressAheadOfRemote(ReaderProgressRow local, ReaderProgressRow remote)
    {
        if (AreSameProgressRows(local, remote)) return false;

        var isPdf = remote.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase)
            || local.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase);
        if (isPdf)
        {
            if (local.ChapterIndex != remote.ChapterIndex)
                return local.ChapterIndex > remote.ChapterIndex;
            if (TryParsePdfPanY(local.Fragment, out var ly) && TryParsePdfPanY(remote.Fragment, out var ry))
                return ly > ry + 0.02;
            return local.ProgressPercent > remote.ProgressPercent + 0.05;
        }

        if (local.ChapterIndex != remote.ChapterIndex)
            return local.ChapterIndex > remote.ChapterIndex;

        if (local.ContentPosition is { } lp && remote.ContentPosition is { } rp)
        {
            if (lp.ImageIndex is { } li && rp.ImageIndex is { } ri && li != ri)
                return li > ri;
            if (lp.TextOffset >= 0 && rp.TextOffset >= 0 && lp.TextOffset != rp.TextOffset)
                return lp.TextOffset > rp.TextOffset;
        }

        if (local.ScrollPosition != remote.ScrollPosition)
            return local.ScrollPosition > remote.ScrollPosition;

        return local.ProgressPercent > remote.ProgressPercent + 0.05;
    }

    internal static bool AreSameReadingPosition(ReaderProgressRow local, ReaderSyncedPositionMarker remote) =>
        AreSameProgressRows(local, MarkerToProgressRow(remote));

    private static bool AreSameProgressRows(ReaderProgressRow local, ReaderProgressRow remote)
    {
        if (local.ChapterIndex != remote.ChapterIndex) return false;
        var isPdf = remote.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase)
            || local.ChapterPath.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase);
        if (isPdf)
        {
            if (TryParsePdfPanY(local.Fragment, out var ly) && TryParsePdfPanY(remote.Fragment, out var ry))
                return Math.Abs(ly - ry) <= 0.02;
            return true;
        }
        if (local.ContentPosition is { } lp && remote.ContentPosition is { } rp)
        {
            if (lp.ImageIndex != rp.ImageIndex) return false;
            if (lp.TextOffset != rp.TextOffset) return false;
            if (lp.TextOffset >= 0 || lp.ImageIndex is not null) return true;
        }
        return local.ScrollPosition == remote.ScrollPosition;
    }

    private static bool TryParsePdfPanY(string? fragment, out double panY)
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
