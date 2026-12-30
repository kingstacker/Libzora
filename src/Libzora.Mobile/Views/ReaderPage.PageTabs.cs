using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public sealed record NativePageTab(Guid Id, string Title, string Color, string Quote);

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
    private Guid? _pageTabFileId;
    private EpubReaderDocument? _pageTabDocument;
    private readonly Dictionary<string, int> _pageTabChapters = new(StringComparer.Ordinal);
    private NativePageTab[]? _nativePageTabs;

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
            _pageTabFileId = fileId;
            _nativePageTabs = null;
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

    private static ReaderAnnotation PageTabAnchor(LocalPageTab tab) => new()
    {
        Id = tab.Id, ChapterPath = tab.ChapterPath, StartOffset = tab.StartOffset, EndOffset = tab.EndOffset,
        SelectedText = tab.Quote, Prefix = tab.Prefix, Suffix = tab.Suffix
    };

    private static int? ResolvePageTab(NativeReaderHost host, LocalPageTab tab)
    {
        if (string.IsNullOrWhiteSpace(tab.Quote) || host.BodyText is not { } body
            || !host.TryGetAnnotationRange(PageTabAnchor(tab), out var start, out var end)) return null;
        // The annotation resolver accepts bare offsets as a last resort. Never
        // jump to unrelated text when the original quote has disappeared.
        var range = body.AsSpan(start, end - start);
        if (!range.Trim().Equals(tab.Quote.AsSpan().Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        return start + (range.Length - range.TrimStart().Length);
    }

    private void IndexPageTabChapters(EpubReaderDocument document)
    {
        // Progressive preparation can replace the opening spine. Index its paths
        // once, without opening any chapter or depending on the current layout.
        if (ReferenceEquals(_pageTabDocument, document)) return;
        _pageTabChapters.Clear();
        for (var index = 0; index < document.Chapters.Count; index++)
            _pageTabChapters.TryAdd(ChapterPathAt(index), index);
        _pageTabDocument = document;
        _nativePageTabs = null;
    }

    public IReadOnlyList<NativePageTab> NativeVisiblePageTabs()
    {
        if (!SupportsPageTabs || _pageTabFileId != CurrentBookFileId || _pageTabs.Count == 0) return [];
        IndexPageTabChapters(_epubDocument!);
        // Stable sorting preserves file order for identical anchors. Keep even
        // unresolved tabs editable, after the chapters in the current spine.
        return _nativePageTabs ??= _pageTabs
            .OrderBy(tab => _pageTabChapters.GetValueOrDefault(tab.ChapterPath, int.MaxValue))
            .ThenBy(tab => tab.StartOffset)
            .ThenBy(tab => tab.EndOffset)
            .Select(tab => new NativePageTab(tab.Id, tab.Title, tab.Color, PageTabExcerpt(tab.Quote)))
            .ToArray();
    }

    private static string PageTabExcerpt(string quote)
    {
        // The editor needs only a preview; relocation uses the full local quote.
        if (quote.Length <= 256) return quote;
        return quote[..(char.IsHighSurrogate(quote[255]) ? 255 : 256)];
    }

    public async Task NativeJumpToPageTabAsync(Guid id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!SupportsPageTabs || _pageTabFileId != CurrentBookFileId || _turning
            || _readerHost is not NativeReaderHost host || _epubDocument is not { } document
            || _pageTabs.Find(item => item.Id == id) is not { } tab)
            throw new InvalidOperationException(UiText.Get("操作失败"));
        IndexPageTabChapters(document);
        if (!_pageTabChapters.TryGetValue(tab.ChapterPath, out var chapter) || ChapterPathAt(chapter) != tab.ChapterPath)
            throw new InvalidOperationException(UiText.Get("操作失败"));

        StopScrollInertia();
        var generation = _readerNavigationGeneration;
        var navigate = chapter != _chapterIndex || host.HasLoadedFootnoteFragment || !CanUseCommittedEpubPosition();
        int? resolved;
        if (navigate)
        {
            // Validate only the requested chapter before navigation can emit any
            // position changes. Never use a path supplied by the local tab file.
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            if (_epubPreparationSession is { IsComplete: false } preparation)
                await preparation.EnsureChapterReadyAsync(chapter, request.Token);
            var indent = _layout.ParagraphIndent;
            resolved = await Task.Run(() => NativeReaderHost.ResolveChapterQuoteOffset(
                document.Chapters[chapter], indent, PageTabAnchor(tab), request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
        }
        else resolved = ResolvePageTab(host, tab);

        bool Current() => generation == _readerNavigationGeneration && SupportsPageTabs && _readerHost == host
            && _pageTabFileId == CurrentBookFileId && _pageTabs.Contains(tab) && ChapterPathAt(chapter) == tab.ChapterPath;
        if (!Current() || resolved is not { } offset)
            throw new InvalidOperationException(UiText.Get("操作失败"));
        ClearSelection();
        ClearFootnoteNavigation();
        ClearActiveSyncedMarker();
        _tts?.NotifyManualNavigation();
        PauseSpeechForManualNavigation();
        try
        {
            if (navigate)
            {
                if (!await NavigateToChapterAsync(host, chapter, new Uri(document.Chapters[chapter]), offset))
                    throw new InvalidOperationException(UiText.Get("操作失败"));
            }
            else BeginReaderNavigation();

            generation = _readerNavigationGeneration;
            await EnsureLayoutCompleteAsync(token);
            if (!Current() || _chapterIndex != chapter || !CanUseCommittedEpubPosition()
                || host.BodyText is not { } body || offset >= body.Length
                || !body.AsSpan(offset).StartsWith(tab.Quote.AsSpan().Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(UiText.Get("操作失败"));
            host.ScrollToOffset(offset);
            UpdateEpubLabels();
            _ = SaveProgressSoonAsync(force: true);
            ScheduleSpeechRestartAfterNavigation();
        }
        finally
        {
            ResumePendingSpeechRestartIfIdle();
        }
    }
}
