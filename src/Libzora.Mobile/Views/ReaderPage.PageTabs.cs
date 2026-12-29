using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Libzora.Core;

namespace Libzora.Mobile.Views;

public sealed record NativePageTab(Guid Id, string Title, string Color, string Quote, double X, double Y, bool Left);

// Only the original text evidence travels with a tab. Notes, highlighting styles
// and the source annotation's identity stay out of this local file.
internal sealed record LocalPageTab(Guid Id, string Title, string Color, string ChapterPath,
    int StartOffset, int EndOffset, string Quote, string Prefix, string Suffix);

[JsonSerializable(typeof(List<LocalPageTab>))]
internal partial class PageTabJsonContext : JsonSerializerContext;

public partial class ReaderPage
{
    // A reader being closed and another opening the same file can overlap.
    private static readonly SemaphoreSlim PageTabGate = new(1, 1);
    private List<LocalPageTab> _pageTabs = [];
    private readonly List<(LocalPageTab Tab, ReaderAnnotation Point)> _chapterPageTabs = [];
    private string? _pageTabBody;
    private string? _pageTabChapter;

    public event Action? NativePageTabsChanged;

    private bool SupportsPageTabs => !_disposed && _ready && !_isPdf && !IsMangaMode
        && _bookFile is not null && _readerHost is NativeReaderHost && _epubDocument is not null;

    private async Task LoadPageTabsAsync()
    {
        try
        {
            await UpdatePageTabsAsync(null);
        }
        catch (InvalidOperationException) when (!_disposed)
        {
            _shell.ShowToast(UiText.Get("操作失败"));
        }
    }

    public Task NativeSavePageTabAsync(string? id, string title, string color, Guid? annotationId = null)
    {
        if (!SupportsPageTabs) throw new InvalidOperationException(UiText.Get("操作失败"));
        title = title.Trim();
        color = color.Trim();
        if (title.Length == 0 || title.Any(char.IsControl)
            || new System.Globalization.StringInfo(title).LengthInTextElements > 16
            || color.Length != 7 || color[0] != '#' || color.Skip(1).Any(c => !char.IsAsciiHexDigit(c)))
            throw new InvalidOperationException(UiText.Get("操作失败"));
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (!Guid.TryParse(id, out var tabId)) throw new InvalidOperationException(UiText.Get("操作失败"));
            return UpdatePageTabsAsync(tabs =>
            {
                var index = tabs.FindIndex(tab => tab.Id == tabId);
                if (index < 0) throw new InvalidOperationException(UiText.Get("操作失败"));
                tabs[index] = tabs[index] with { Title = title, Color = color };
            }, _selection);
        }

        var selection = _selection;
        var source = annotationId is { } anchorId
            ? _annotations.Find(item => item.Id == anchorId && item.BookFileId == _bookFile!.Id)
                ?? throw new InvalidOperationException(UiText.Get("批注已不存在。"))
            : NewAnnotation(selection ?? throw new InvalidOperationException(UiText.Get("请先长按并选择正文。")));
        var tab = new LocalPageTab(Guid.NewGuid(), title, color, CurrentChapterPath, source.StartOffset,
            source.EndOffset, source.SelectedText, source.Prefix, source.Suffix);
        if (!ChapterPathsMatch(source.ChapterPath, tab.ChapterPath) || !CanUseCommittedEpubPosition()
            || _readerHost is not NativeReaderHost host || ResolvePageTab(host, tab) is null)
            throw new InvalidOperationException(UiText.Get("请先长按并选择正文。"));
        return UpdatePageTabsAsync(tabs => tabs.Add(tab), selection);
    }

    public Task NativeDeletePageTabAsync(Guid id)
    {
        if (!SupportsPageTabs) throw new InvalidOperationException(UiText.Get("操作失败"));
        return UpdatePageTabsAsync(tabs =>
        {
            if (tabs.RemoveAll(tab => tab.Id == id) == 0)
                throw new InvalidOperationException(UiText.Get("操作失败"));
        });
    }

    private async Task UpdatePageTabsAsync(Action<List<LocalPageTab>>? change, ReaderSelection? selection = null)
    {
        using var operation = MobileDataCoordinator.TryBeginOperation()
            ?? throw new InvalidOperationException(UiText.Get("操作失败"));
        var fileId = _bookFile!.Id;
        // ApplicationModules.Paths is already scoped to the active region. Stay
        // outside both the synced library and the disposable reader cache.
        var path = Path.Combine(_modules.Paths.Root, "page-tabs", $"{fileId:N}.json");
        await PageTabGate.WaitAsync();
        try
        {
            var tabs = await Task.Run(() => ReadAndUpdatePageTabs(path, change));
            if (_disposed || CurrentBookFileId != fileId) return;
            _pageTabs = tabs;
            _pageTabBody = null;
            _chapterPageTabs.Clear();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (_disposed) return;
            throw new InvalidOperationException(UiText.Get("操作失败"), error);
        }
        finally
        {
            PageTabGate.Release();
        }
        if (selection is not null && ReferenceEquals(selection, _selection)) ClearSelection();
        NativePageTabsChanged?.Invoke();
    }

    private static List<LocalPageTab> ReadAndUpdatePageTabs(string path, Action<List<LocalPageTab>>? change)
    {
        var type = PageTabJsonContext.Default.ListLocalPageTab;
        List<LocalPageTab> tabs;
        try
        {
            using var input = File.OpenRead(path);
            tabs = JsonSerializer.Deserialize(input, type) ?? throw new JsonException();
            var ids = new HashSet<Guid>();
            if (tabs.Any(tab => tab is null || tab.Id == Guid.Empty || !ids.Add(tab.Id)
                || string.IsNullOrWhiteSpace(tab.ChapterPath) || string.IsNullOrWhiteSpace(tab.Quote)
                || tab.Title is null || tab.Color is null)) throw new JsonException();
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            tabs = [];
        }
        if (change is null) return tabs;
        change(tabs);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, tabs, type);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return tabs;
    }

    private static ReaderAnnotation? ResolvePageTab(NativeReaderHost host, LocalPageTab tab)
    {
        var anchor = new ReaderAnnotation
        {
            Id = tab.Id, ChapterPath = tab.ChapterPath, StartOffset = tab.StartOffset, EndOffset = tab.EndOffset,
            SelectedText = tab.Quote, Prefix = tab.Prefix, Suffix = tab.Suffix
        };
        if (string.IsNullOrWhiteSpace(tab.Quote) || host.BodyText is not { } body
            || !host.TryGetAnnotationRange(anchor, out var start, out var end)) return null;
        // The annotation resolver accepts bare offsets as a last resort. A tab
        // must disappear if its quote no longer matches the text at that range.
        var range = body.AsSpan(start, end - start);
        if (!range.Trim().Equals(tab.Quote.AsSpan().Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        start += range.Length - range.TrimStart().Length;
        // Only query the first character. Asking for the full selection would
        // make its continuation acquire a second tab after a page turn.
        return new ReaderAnnotation { Id = tab.Id, ChapterPath = tab.ChapterPath, StartOffset = start, EndOffset = start + 1 };
    }

    public IReadOnlyList<NativePageTab> NativeVisiblePageTabs()
    {
        if (!SupportsPageTabs || _pageTabs.Count == 0 || _readerHost is not NativeReaderHost host
            || host.BodyText is not { } body || host.IsNavigationPending
            || host.Bounds is not { Width: > 0, Height: > 0 } surface
            || host.TranslatePoint(default, this) is not { } origin) return [];

        // During a chapter handoff the navigation index and painted body can
        // change at different times. Never project the old text into the new chapter.
        if (_epubDocument is not { } document || _chapterIndex < 0 || _chapterIndex >= document.Chapters.Count
            || document.Chapters[_chapterIndex] != host.LoadedChapterPath) return [];
        if (!ReferenceEquals(_pageTabBody, body) || _pageTabChapter != host.LoadedChapterPath)
        {
            var chapter = CurrentChapterPath;
            _chapterPageTabs.Clear();
            foreach (var tab in _pageTabs)
                if (tab.ChapterPath == chapter && ResolvePageTab(host, tab) is { } point)
                    _chapterPageTabs.Add((tab, point));
            _pageTabBody = body;
            _pageTabChapter = host.LoadedChapterPath;
        }

        var visible = new List<NativePageTab>();
        foreach (var (tab, point) in _chapterPageTabs)
        {
            var line = host.GetAnnotationBounds(point).FirstOrDefault();
            if (line.Width <= 0 || line.Height <= 0 || line.Right <= 0 || line.Left >= surface.Width
                || line.Center.Y < 0 || line.Center.Y >= surface.Height) continue;
            var left = host.IsPaginated && !host.Vertical && _layout.TwoPageMode && line.Center.X < surface.Width / 2;
            visible.Add(new NativePageTab(tab.Id, tab.Title, tab.Color, tab.Quote,
                origin.X + (left ? 0 : surface.Width), origin.Y + line.Center.Y, left));
        }
        return visible;
    }
}
