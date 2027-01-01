using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public sealed record NativePageTab(Guid Id, string Title, string Color, string Quote);

public partial class ReaderPage
{
    private readonly PageTabVisibility _pageTabVisibility = new();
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
        var original = Guid.TryParse(id, out var existingId) ? _pageTabs.Find(t => t.Id == existingId) : null;
        if (!LocalPageTab.IsValidLabel(title, color, original?.Title))
            throw new InvalidOperationException(UiText.Get("操作失败"));
        if (!string.IsNullOrWhiteSpace(id))
        {
            if (!Guid.TryParse(id, out var tabId)) throw new InvalidOperationException(UiText.Get("操作失败"));
            return UpdatePageTabsAsync(tabs =>
            {
                var index = tabs.FindIndex(tab => tab.Id == tabId);
                if (index < 0) throw new InvalidOperationException(UiText.Get("操作失败"));
                tabs[index] = tabs[index] with
                {
                    Title = title == original?.Title ? tabs[index].Title : title,
                    Color = color == original?.Color ? tabs[index].Color : color
                };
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
            || _readerHost is not NativeReaderHost host || PageTabVisibility.Resolve(host, tab) is null)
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
        try
        {
            var tabs = await _modules.Reader.Data.UpdatePageTabsAsync(_bookFile.BookId, fileId, change, _lifetime.Token);
            if (_disposed || CurrentBookFileId != fileId) return;
            if (change is null && _pageTabFileId == fileId && _pageTabs.SequenceEqual(tabs)) return;
            _pageTabs = tabs;
            _pageTabFileId = fileId;
            _nativePageTabs = null;
        }
        catch (OperationCanceledException) when (_disposed) { return; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (_disposed) return;
            throw new InvalidOperationException(UiText.Get("操作失败"), error);
        }
        if (selection is not null && ReferenceEquals(selection, _selection)) ClearSelection();
        NativePageTabsChanged?.Invoke();
    }

    public Guid[] NativeCurrentPageTabIds() =>
        SupportsPageTabs && _pageTabFileId == CurrentBookFileId && _pageTabs.Count > 0
        && CanUseCommittedEpubPosition() && _readerHost is NativeReaderHost host
            ? _pageTabVisibility.Current(host, CurrentChapterPath, _pageTabs) : [];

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
                document.Chapters[chapter], indent, tab.Anchor(), request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
        }
        else resolved = PageTabVisibility.Resolve(host, tab);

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
