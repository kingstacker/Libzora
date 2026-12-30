using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views.Sheets;

namespace Libzora.Mobile.Views;

/// <summary>
/// Selection bar, annotations and links.
/// </summary>
public partial class ReaderPage
{
    private async Task HandleLinkAsync(string? href, string? footnoteText)
    {
        if (string.IsNullOrWhiteSpace(href)) return;
        if (IsReturnLinkToFootnoteOrigin(href))
        {
            _footnoteJumpBacklink = null;
            await NativeReturnFromFootnoteAsync();
            return;
        }
        if (!string.IsNullOrWhiteSpace(footnoteText))
        {
            if (_usesNativeFrontend)
            {
                NativeDialogRequested?.Invoke(new NativeReaderDialog("info", UiText.Get("注释"), footnoteText));
                return;
            }
            _shell.ShowSheet(UiText.Get("注释"), new InfoSheet(footnoteText), ThemeScope.RequestedThemeVariant);
            return;
        }

        try
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out var external) && external.Scheme is "http" or "https")
            {
                if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(external);
                return;
            }

            if (_readerHost is not NativeReaderHost host || _epubDocument is not { } document
                || !TryResolveChapterHref(href, out var target) || !target.IsFile) return;
            var chapter = FindEpubChapter(document, Path.GetFullPath(target.LocalPath));
            if (chapter < 0) return;
            var generation = BeginReaderNavigation();
            var originChapter = _chapterIndex;
            _tts?.NotifyManualNavigation();
            target = new Uri(new Uri(document.Chapters[chapter]).AbsoluteUri + target.Fragment);
            var fragment = string.IsNullOrWhiteSpace(target.Fragment)
                ? null
                : Uri.UnescapeDataString(target.Fragment.TrimStart('#'));
            if (chapter == _chapterIndex && !string.IsNullOrWhiteSpace(fragment))
            {
                await host.EnsureCompleteLayoutAsync();
                if (!IsReaderNavigationCurrent(generation, host, document, originChapter)) return;
                if (host.TryGetFragmentMediaTarget(fragment, out var mediaPage, out var isOnVisiblePage, out var imagePath, out var tableBlockIndex))
                {
                    if (_usesNativeFrontend && isOnVisiblePage)
                    {
                        if (!string.IsNullOrWhiteSpace(imagePath))
                        {
                            RaiseReaderMedia("image", imagePath);
                            return;
                        }

                        if (tableBlockIndex >= 0)
                        {
                            await OpenTablePreviewAsync(tableBlockIndex);
                            return;
                        }
                    }

                    if (_usesNativeFrontend && mediaPage >= 0 && !isOnVisiblePage)
                    {
                        await JumpToInChapterFragmentWithReturnAsync(host, fragment);
                        return;
                    }
                }
            }

            ClearFootnoteNavigation();
            if (await NavigateToChapterAsync(host, chapter, target))
            {
                UpdateEpubLabels();
                _ = SaveProgressSoonAsync(force: true);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is UriFormatException or InvalidOperationException or TimeoutException)
        {
            _shell.ShowToast(UiText.Localize(exception.Message));
        }
    }

    private void ClearSelection()
    {
        HideSelectionBar();
        (_readerHost as IReaderSelectionHost)?.ClearSelection();
    }

    /// <summary>
    /// Shows the icon toolbar beside the selection instead of a sheet, so the
    /// selected text stays visible while choosing an action.
    /// </summary>
    private void ShowSelection(ReaderSelection selection)
    {
        var chapterPath = CurrentChapterPath;
        _selection = selection;
        if (_usesNativeFrontend)
        {
            _handles = (_readerHost as IReaderTouchSelectionHost)?.TouchHandles();
            NotifyNativeState();
            return;
        }
        var overlaps = _annotations.Any(item => ChapterPathsMatch(item.ChapterPath, chapterPath)
            && selection.Start < item.EndOffset && selection.End > item.StartOffset);
        SelectionHighlightButton.IsVisible = !overlaps;
        SelectionNoteButton.IsVisible = !overlaps;
        SelectionLayer.IsVisible = true;
        PositionSelectionBar(selection);
    }

    private void HideSelectionBar()
    {
        _selectionDrag = null;
        _handles = null;
        _selection = null;
        SelectionLayer.IsVisible = false;
        NotifyNativeState();
    }

    private void PositionSelectionBar(ReaderSelection selection)
    {
        SelectionBar.Measure(Size.Infinity);
        var size = SelectionBar.DesiredSize;
        var width = ReaderPaper.Bounds.Width;
        var height = ReaderPaper.Bounds.Height;
        if (width <= 0 || height <= 0) return;

        // Anchor to the selection's left edge and prefer the space above it;
        // fall below when the first line is too close to the top edge.
        const double inset = 8;
        const double gap = 10;
        var left = selection.X ?? (width - size.Width) / 2;
        left = Math.Clamp(left, inset, Math.Max(inset, width - inset - size.Width));
        var top = (selection.Y ?? height / 2) - size.Height - gap;
        if (top < inset)
            top = (selection.Bottom ?? selection.Y ?? height / 2) + gap;
        top = Math.Clamp(top, inset, Math.Max(inset, height - inset - size.Height));
        Canvas.SetLeft(SelectionBar, left);
        Canvas.SetTop(SelectionBar, top);
    }

    private void OnSelectionHighlightClick(object? sender, RoutedEventArgs e)
    {
        if (_selection is not { } selection) return;
        HideSelectionBar();
        _ = SaveAnnotationAsync(NewAnnotation(selection));
    }

    private void OnSelectionNoteClick(object? sender, RoutedEventArgs e)
    {
        if (_selection is not { } selection) return;
        HideSelectionBar();
        PromptNote(NewAnnotation(selection));
    }

    private void OnSelectionTranslateClick(object? sender, RoutedEventArgs e)
    {
        if (_selection is not { } selection) return;
        ClearSelection();
        _ = TranslateAsync(selection.Text);
    }

    private void OnSelectionAskClick(object? sender, RoutedEventArgs e)
    {
        if (_selection is not { } selection) return;
        ClearSelection();
        ShowAssistant(selection.Text);
    }

    private void OnSelectionCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_selection is not { } selection) return;
        _ = CopyAsync(selection.Text);
    }

    private ReaderAnnotation NewAnnotation(ReaderSelection selection)
    {
        var style = MobilePreferences.NormalizeReaderHighlightStyle(_shell.Preferences.Current.ReaderHighlightStyle);
        var color = style == "marker"
            ? MobilePreferences.NormalizeReaderHighlightColor(_shell.Preferences.Current.ReaderHighlightColor)
            : "#000000";
        return new()
        {
            BookId = _book.Id,
            BookFileId = _bookFile!.Id,
            ChapterPath = CurrentChapterPath,
            Fragment = _isPdf ? (_readerHost as IPdfTextHost)?.SelectionFragment : null,
            StartOffset = selection.Start,
            EndOffset = selection.End,
            SelectedText = selection.Text,
            Prefix = selection.Prefix,
            Suffix = selection.Suffix,
            UnderlineStyle = style,
            Color = color
        };
    }

    private void PromptNote(ReaderAnnotation annotation)
    {
        _shell.ShowSheet(UiText.Get("笔记"), new PromptSheet(annotation.SelectedText, UiText.Get("保存"), async note =>
        {
            annotation.Note = note;
            _shell.HideSheet();
            await SaveAnnotationAsync(annotation);
        }, initialText: annotation.Note, placeholder: UiText.Get("写下你的想法")), ThemeScope.RequestedThemeVariant);
    }

    private Task SaveAnnotationAsync(ReaderAnnotation annotation) => SaveAnnotationBatchAsync([annotation]);

    private async Task SaveAnnotationBatchAsync(ReaderAnnotation[] batch)
    {
        try
        {
            using var operation = MobileDataCoordinator.TryBeginOperation()
                ?? throw new InvalidOperationException(UiText.Get("操作失败"));
            var now = DateTimeOffset.UtcNow;
            foreach (var annotation in batch) annotation.UpdatedAt = now;
            await _modules.Reader.Data.SaveAnnotationsAsync(batch, _lifetime.Token);
            if (_disposed) return;
            ++_annotationRefreshRevision;
            var ids = batch.Select(a => a.Id).ToHashSet();
            _annotations.RemoveAll(item => ids.Contains(item.Id));
            _annotations.AddRange(batch);
            ApplyHostAnnotations();
            if (_usesNativeFrontend) _ = NativeRefreshAnnotationsAsync();
            ClearSelection();
        }
        catch (OperationCanceledException) when (!_usesNativeFrontend && _lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (!_usesNativeFrontend)
        {
            _shell.ShowToast(UiText.Get("保存失败：{0}", UiText.Localize(exception.Message)));
        }
    }

    private void ShowAnnotation(Guid id)
    {
        if (_annotations.Find(item => item.Id == id) is not { } annotation) return;
        if (_usesNativeFrontend)
        {
            var pdfNote = _isPdf && ReaderPdfPointAnchor.TryParse(annotation.Fragment, out _, out _);
            var pageNote = pdfNote || IsMangaMode && MangaPointAnchor.TryParse(annotation.Fragment, out _);
            NativeDialogRequested?.Invoke(new NativeReaderDialog(pageNote ? "editPageNote" : "annotation", UiText.Get("批注"),
                pdfNote ? FormatPdfPageTitle(PdfMarkup.Page(annotation.ChapterPath)) : annotation.DisplayQuote,
                annotation.Id, annotation.Note, annotation.UnderlineStyle, annotation.Color));
            return;
        }
        var title = annotation.DisplayQuote.Length > 24
            ? annotation.DisplayQuote[..24] + "…"
            : annotation.DisplayQuote;
        _shell.ShowSheet(title, new ChoiceSheet(
            [
                new ChoiceItem(annotation.Note.Length > 0 ? UiText.Get("编辑笔记") : UiText.Get("写笔记"), Tag: true),
                new ChoiceItem(UiText.Get("删除"), Tag: false)
            ],
            choice =>
            {
                if (choice.Tag is true)
                {
                    PromptNote(annotation.Copy());
                    return;
                }
                _shell.HideSheet();
                _ = ConfirmAnnotationDeleteAsync(annotation);
            }), ThemeScope.RequestedThemeVariant);
    }

    private async Task ConfirmAnnotationDeleteAsync(ReaderAnnotation annotation)
    {
        if (await _shell.ConfirmAsync(UiText.Get("删除"), UiText.Get("删除后无法恢复，确定删除这条阅读资料吗？"), UiText.Get("删除")))
            await DeleteAnnotationAsync(annotation);
    }

    private int _annotationRefreshRevision;

    private async Task LoadInitialAnnotationsAsync(
        Task<IReadOnlyList<ReaderAnnotation>> initial, int revision, CancellationToken cancellationToken)
    {
        var annotations = await initial;
        while (revision != _annotationRefreshRevision)
        {
            revision = _annotationRefreshRevision;
            annotations = await _modules.Reader.Data.GetAnnotationsAsync(_bookFile!.Id, cancellationToken);
        }
        _annotations.Clear();
        _annotations.AddRange(annotations);
    }

    public async Task NativeRefreshAnnotationsAsync()
    {
        var revision = ++_annotationRefreshRevision;
        if (_bookFile is null || _disposed) return;
        try
        {
            var annotations = await _modules.Reader.Data.GetAnnotationsAsync(_bookFile.Id, _lifetime.Token);
            if (_disposed || revision != _annotationRefreshRevision) return;
            _annotations.Clear();
            _annotations.AddRange(annotations);
            ApplyHostAnnotations();
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception)
        {
            _shell.ShowToast(UiText.Get("操作失败"));
        }
    }

    private async Task DeleteAnnotationAsync(ReaderAnnotation annotation, bool propagateFailure = false)
    {
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null)
        {
            if (propagateFailure) throw new InvalidOperationException(UiText.Get("操作失败"));
            _shell.ShowToast(UiText.Get("操作失败"));
            return;
        }
        try
        {
            await _modules.Reader.Data.DeleteAnnotationAsync(annotation.Id, _lifetime.Token);
            ++_annotationRefreshRevision;
            _annotations.RemoveAll(item => item.Id == annotation.Id);
            ApplyHostAnnotations();
            if (_usesNativeFrontend) _ = NativeRefreshAnnotationsAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested && !propagateFailure)
        {
        }
        catch (Exception exception) when (!propagateFailure)
        {
            _shell.ShowToast(UiText.Get("删除失败：{0}", UiText.Localize(exception.Message)));
        }
    }

    internal static bool ChapterPathsMatch(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        var a = left.Trim().Replace('\\', '/').TrimStart('/');
        var b = right.Trim().Replace('\\', '/').TrimStart('/');
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<ReaderAnnotation> FilterAnnotationsForChapter(
        IEnumerable<ReaderAnnotation> annotations,
        string? chapterPath,
        bool isPdf)
    {
        if (isPdf) return annotations.ToList();
        if (string.IsNullOrWhiteSpace(chapterPath)) return [];
        return annotations
            .Where(item => ChapterPathsMatch(item.ChapterPath, chapterPath)
                && !string.IsNullOrWhiteSpace(item.SelectedText))
            .ToList();
    }

    private void ApplyHostAnnotations(IReaderAnnotationHost? host = null)
    {
        host ??= _readerHost as IReaderAnnotationHost;
        if (host is null) return;
        var isPdf = _isPdf || host is IPdfAnnotationsHost;
        host.SetAnnotations(FilterAnnotationsForChapter(_annotations, CurrentChapterPath, isPdf));
        if (!isPdf && host is NativeReaderHost epubHost)
        {
            epubHost.SetPreviewAnnotations(_annotations
                .Where(item => !string.IsNullOrWhiteSpace(item.ChapterPath)
                    && !string.IsNullOrWhiteSpace(item.SelectedText))
                .ToList());
        }
    }
}
