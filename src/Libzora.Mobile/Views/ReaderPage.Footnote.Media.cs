using System.Text.Json;
using System.Text.RegularExpressions;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

/// <summary>
/// In-chapter figure and table floating card preview, full-screen media
/// expansion, and jump-to-figure navigation for the native reader frontend.
/// </summary>
public partial class ReaderPage
{
    private static readonly Regex FigureTableLabelRegex = new(
        @"^\s*(?:[▲▼△▽●○■□◆◇★☆※►▸▹•·\-—–]+\s*)*(?:[\[［【〔(（]\s*)?(?<label>(?:附图|附圖|附表|插图|插圖|图|圖|表|Fig(?:ure)?s?\.?|Tab(?:le)?s?\.?)\s*(?:[0-9０-９]{1,4}(?:\s*[-.．—–_－]\s*[0-9０-９]{1,4})*[a-zA-ZＡ-Ｚａ-ｚ]?|[一二三四五六七八九十百零〇]{1,6}|[IVXLCDM]{1,6}))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record ChapterMediaTarget(
        string Href,
        string Fragment,
        int TargetPage,
        bool IsOnVisiblePage,
        string Kind,
        string? ImagePath,
        int TableBlockIndex,
        string? CaptionText);

    private readonly Dictionary<string, string> _footnoteTablePreviewCache = new(StringComparer.Ordinal);
    private string? _activeFootnoteMediaKind;
    private string? _activeFootnoteMediaLabel;
    private int _activeFootnoteMediaTableBlockIndex = -1;

    private bool TryMatchInChapterMediaLink(string? href, out ChapterMediaTarget target)
    {
        target = null!;
        if (_readerHost is not NativeReaderHost host
            || _epubDocument is not { } document
            || _chapterIndex < 0
            || _chapterIndex >= document.Chapters.Count
            || !TryResolveChapterHref(href, out var uri)
            || !uri.IsFile
            || string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var path = Path.GetFullPath(uri.LocalPath);
        if (!IsPathInside(document.RootPath, path)
            || FindEpubChapter(document, path) != _chapterIndex)
        {
            return false;
        }

        var fragment = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        if (string.IsNullOrWhiteSpace(fragment)
            || !host.TryGetFragmentMediaTarget(
                fragment,
                out var mediaPage,
                out var isOnVisiblePage,
                out var imagePath,
                out var tableBlockIndex,
                out var captionText))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(imagePath))
        {
            var resolvedImage = Path.GetFullPath(imagePath);
            if (!IsPathInside(document.RootPath, resolvedImage) || !File.Exists(resolvedImage))
            {
                imagePath = null;
            }
            else
            {
                imagePath = resolvedImage;
            }
        }
        else
        {
            imagePath = null;
        }

        if (imagePath is not null)
        {
            target = new ChapterMediaTarget(
                uri.AbsoluteUri,
                fragment,
                mediaPage,
                isOnVisiblePage,
                "image",
                imagePath,
                -1,
                captionText);
            return true;
        }

        if (tableBlockIndex >= 0)
        {
            target = new ChapterMediaTarget(
                uri.AbsoluteUri,
                fragment,
                mediaPage,
                isOnVisiblePage,
                "table",
                null,
                tableBlockIndex,
                captionText);
            return true;
        }

        return false;
    }

    private async Task ShowMediaFootnoteAsync(JsonElement root, ChapterMediaTarget mediaTarget)
    {
        if (_readerHost is not NativeReaderHost host || _epubDocument is not { } document)
        {
            return;
        }

        var inlineText = ReadFootnoteString(root, "footnoteText");
        var anchor = ReadFootnoteAnchor(root);
        var id = ++_footnotePreviewId;
        _footnotePreviewCancellation?.Cancel();
        _footnotePreviewCancellation?.Dispose();
        _footnotePreviewCancellation = null;
        _activeFootnoteMarker = null;
        _activeFootnoteBacklink = null;

        var caption = !string.IsNullOrWhiteSpace(inlineText)
            ? inlineText.Trim()
            : mediaTarget.CaptionText;
        _activeFootnoteMediaKind = mediaTarget.Kind;
        _activeFootnoteMediaLabel = ExtractFigureTableLabel(caption);
        _activeFootnoteMediaTableBlockIndex = mediaTarget.TableBlockIndex;
        var title = FootnoteCardTitle();

        if (mediaTarget.Kind == "image")
        {
            PublishFootnote(new NativeReaderFootnote(
                id,
                true,
                title,
                mediaTarget.Href,
                caption,
                false,
                true,
                anchor,
                null,
                MediaKind: "image",
                MediaPath: mediaTarget.ImagePath));
            return;
        }

        var width = Math.Max(720, ReaderHostSlot.Bounds.Width * 2.4);
        var cacheKey = $"{_chapterIndex}:{mediaTarget.TableBlockIndex}:{CurrentTheme}:{_layout.FontScale:F2}:{_layout.FontFamily}:{_layout.LineHeight:F2}:{(int)Math.Round(width)}";
        if (_footnoteTablePreviewCache.TryGetValue(cacheKey, out var cachedPath) && File.Exists(cachedPath))
        {
            PublishFootnote(new NativeReaderFootnote(
                id,
                true,
                title,
                mediaTarget.Href,
                caption,
                false,
                true,
                anchor,
                null,
                MediaKind: "table",
                MediaPath: cachedPath));
            return;
        }

        PublishFootnote(new NativeReaderFootnote(
            id,
            true,
            title,
            mediaTarget.Href,
            caption,
            true,
            true,
            anchor,
            null,
            MediaKind: "table",
            MediaPath: null));

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _footnotePreviewCancellation = cancellation;
        var generation = _readerNavigationGeneration;
        var chapter = _chapterIndex;
        try
        {
            var path = await host.RenderTablePreviewAsync(
                mediaTarget.TableBlockIndex,
                width,
                cancellation.Token);
            if (cancellation.IsCancellationRequested
                || id != _footnotePreviewId
                || !IsReaderNavigationCurrent(generation, host, document, chapter))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                var hasCaption = !string.IsNullOrWhiteSpace(caption);
                PublishFootnote(
                    new NativeReaderFootnote(
                        id,
                        true,
                        title,
                        mediaTarget.Href,
                        caption,
                        false,
                        true,
                        anchor,
                        hasCaption ? null : UiText.Get("这个表格暂时无法单独显示"),
                        MediaKind: "table",
                        MediaPath: null),
                    hasCaption ? null : () => UiText.Get("这个表格暂时无法单独显示"));
                return;
            }

            _footnoteTablePreviewCache[cacheKey] = path;
            PublishFootnote(new NativeReaderFootnote(
                id,
                true,
                title,
                mediaTarget.Href,
                caption,
                false,
                true,
                anchor,
                null,
                MediaKind: "table",
                MediaPath: path));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (cancellation.IsCancellationRequested
                || id != _footnotePreviewId
                || !IsReaderNavigationCurrent(generation, host, document, chapter))
            {
                return;
            }

            var hasCaption = !string.IsNullOrWhiteSpace(caption);
            PublishFootnote(
                new NativeReaderFootnote(
                    id,
                    true,
                    title,
                    mediaTarget.Href,
                    caption,
                    false,
                    true,
                    anchor,
                    hasCaption ? null : UiText.Get("无法打开表格"),
                    MediaKind: "table",
                    MediaPath: null),
                hasCaption ? null : () => UiText.Get("无法打开表格"));
            Console.WriteLine($"[Libzora] floating table preview failed: {exception.Message}");
        }
    }

    public async Task NativeOpenFootnoteMediaAsync()
    {
        if (!_ready || _isPdf || _activeFootnote is not { MediaKind: "image" or "table" } footnote)
        {
            return;
        }

        var kind = footnote.MediaKind!;
        var path = footnote.MediaPath;
        var tableBlockIndex = _activeFootnoteMediaTableBlockIndex;
        NativeDismissFootnote();

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            RaiseReaderMedia(kind, path);
            return;
        }

        if (kind == "table" && tableBlockIndex >= 0)
        {
            await OpenTablePreviewAsync(tableBlockIndex);
            return;
        }

        if (kind == "image")
        {
            _shell.ShowToast(UiText.Get("图片文件已丢失"));
        }
    }

    private async Task TryJumpMediaFootnoteAsync(
        NativeReaderHost host,
        EpubReaderDocument document,
        string fragment,
        long generation,
        int originChapter)
    {
        await host.EnsureCompleteLayoutAsync();
        if (!IsReaderNavigationCurrent(generation, host, document, originChapter))
        {
            return;
        }

        if (!host.TryGetFragmentMediaTarget(fragment, out var mediaPage, out var isOnVisiblePage, out _, out _)
            || mediaPage < 0)
        {
            NativeDismissFootnote();
            _shell.ShowToast(UiText.Get("无法定位图表"));
            return;
        }

        if (isOnVisiblePage)
        {
            NativeDismissFootnote();
            if (IsEpubScrollMode)
            {
                host.ScrollToFragment(fragment);
            }
            return;
        }

        _tts?.NotifyManualNavigation();
        await JumpToInChapterFragmentWithReturnAsync(host, fragment);
    }

    private void ClearFootnoteTablePreviewCache() => _footnoteTablePreviewCache.Clear();

    private static bool IsPathInside(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string? ExtractFigureTableLabel(string? caption)
    {
        if (string.IsNullOrWhiteSpace(caption))
        {
            return null;
        }

        var match = FigureTableLabelRegex.Match(caption);
        if (!match.Success)
        {
            return null;
        }

        var label = match.Groups["label"].Value.Trim();
        if (label.Length == 0)
        {
            return null;
        }

        return label.Length <= 16 ? label : label[..16];
    }
}
