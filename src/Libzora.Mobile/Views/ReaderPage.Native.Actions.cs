using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

/// <summary>
/// Native annotation actions.
/// </summary>
public partial class ReaderPage
{
    public async Task<bool> NativeJumpToSearchAsync(int id, string? searchId = null, CancellationToken token = default)
    {
        NativeSearchEntry? entry;
        lock (_nativeSearchLock)
        {
            if (searchId is not null && searchId != _nativeSearchId) return false;
            _nativeSearchEntriesById.TryGetValue(id, out entry);
        }
        if (entry is null || _turning) return false;
        using var jump = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        _nativeSearchJumpCancellation = jump;
        try
        {
            var jumped = await JumpToSearchHitAsync(entry.Hit, jump.Token);
            if (!jumped || jump.IsCancellationRequested) return false;
            SetChromeVisible(false);
            return true;
        }
        finally
        {
            Interlocked.CompareExchange(ref _nativeSearchJumpCancellation, null, jump);
        }
    }

    public Task NativeAnnotateAsync(string? note, string? underlineStyle = null, string? color = null)
    {
        if (_selection is not { } selection || _bookFile is null)
            throw new InvalidOperationException(UiText.Get("请先长按并选择正文。"));
        var annotation = NewAnnotation(selection);
        annotation.Note = note ?? string.Empty;
        var parts = (_readerHost as NativePdfReaderHost)?.GetSelectionParts();
        ReaderAnnotation[] batch = parts is { Count: > 1 } ? PdfMarkup.Split(annotation, parts) : [annotation];
        if (batch.Any(candidate => _annotations.Any(item => _isPdf
                ? PdfMarkup.Overlaps(item, candidate)
                : ChapterPathsMatch(item.ChapterPath, candidate.ChapterPath)
                    && candidate.StartOffset < item.EndOffset && candidate.EndOffset > item.StartOffset)))
            throw new InvalidOperationException(UiText.Get("所选文字已有批注，请点击已有划线进行编辑。"));
        ApplyAnnotationStyleAndRemember(annotation, underlineStyle, color);
        foreach (var part in batch)
        {
            part.UnderlineStyle = annotation.UnderlineStyle;
            part.Color = annotation.Color;
        }
        return SaveAnnotationBatchAsync(batch);
    }

    public Task NativeEditAnnotationAsync(Guid id, string note, string? underlineStyle = null, string? color = null)
    {
        var annotation = _annotations.Find(item => item.Id == id)?.Copy()
            ?? throw new InvalidOperationException(UiText.Get("批注已不存在。"));
        annotation.Note = note;
        ApplyAnnotationStyleAndRemember(annotation, underlineStyle, color);
        return SaveAnnotationAsync(annotation);
    }

    private void ApplyAnnotationStyleAndRemember(ReaderAnnotation annotation, string? underlineStyle, string? color)
    {
        var hasStyle = !string.IsNullOrWhiteSpace(underlineStyle);
        var hasColor = !string.IsNullOrWhiteSpace(color);
        if (!hasStyle && !hasColor) return;

        var normalizedStyle = hasStyle
            ? MobilePreferences.NormalizeReaderHighlightStyle(underlineStyle)
            : MobilePreferences.NormalizeReaderHighlightStyle(annotation.UnderlineStyle);
        var normalizedColor = hasColor
            ? MobilePreferences.NormalizeReaderHighlightColor(color)
            : normalizedStyle == "marker"
                ? MobilePreferences.NormalizeReaderHighlightColor(
                    string.Equals(annotation.UnderlineStyle, "marker", StringComparison.OrdinalIgnoreCase)
                        ? annotation.Color
                        : _shell.Preferences.Current.ReaderHighlightColor)
                : "#000000";

        annotation.UnderlineStyle = normalizedStyle;
        annotation.Color = normalizedColor;
        _shell.Preferences.Update(prefs => prefs with
        {
            ReaderHighlightStyle = normalizedStyle,
            ReaderHighlightColor = normalizedStyle == "marker" || hasColor ? normalizedColor : prefs.ReaderHighlightColor
        });
    }

    public Task NativeDeleteAnnotationAsync(Guid id)
    {
        var annotation = _annotations.Find(item => item.Id == id)
            ?? throw new InvalidOperationException(UiText.Get("批注已不存在。"));
        return DeleteAnnotationAsync(annotation, propagateFailure: true);
    }
}
