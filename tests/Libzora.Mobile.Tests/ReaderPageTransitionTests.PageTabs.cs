using System.Reflection;
using Libzora.Core;
using Libzora.Layout;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Fact]
    public Task PageTabsRefreshInOpenMobileReaderWithoutTruncatingDesktopTitles() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([50, 5]);
        var reader = f.Reader;
        var file = GetField<BookFile>(reader, "_bookFile");
        var tab = new Infrastructure.LocalPageTab(Guid.NewGuid(), "An English title from the desktop", "#FBE6A8",
            "chapter.xhtml", 1, 6, "quote", "a", "b");
        var changes = 0;
        reader.NativePageTabsChanged += () => changes++;
        await f.Modules.Reader.Data.UpdatePageTabsAsync(file.BookId, file.Id, rows => rows.Add(tab));
        await reader.ApplySyncedRemoteUpdateAsync();
        Assert.Equal(tab.Title, Assert.Single(reader.NativeVisiblePageTabs()).Title);
        await reader.ApplySyncedRemoteUpdateAsync();
        Assert.Equal(1, changes);
        await reader.NativeSavePageTabAsync(tab.Id.ToString(), tab.Title, "#FFA800");
        Assert.Equal(tab.Title, Assert.Single(reader.NativeVisiblePageTabs()).Title);
        await f.Modules.Reader.Data.UpdatePageTabsAsync(file.BookId, file.Id, rows => rows.Clear());
        await reader.ApplySyncedRemoteUpdateAsync();
        Assert.Empty(reader.NativeVisiblePageTabs());
    }, CancellationToken.None);

    [Fact]
    public Task PageTabSelectionPersistsWhileHiddenAndStaysScopedToItsFile() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([50, 5]);
        var reader = f.Reader;
        GetField<MobileShell>(reader, "_shell").Preferences.Update(p => p with { ReaderPageTabMode = 3 });
        await f.Host.EnsureCompleteLayoutAsync();
        var offset = f.Host.BodyText!.IndexOf('正');
        var rect = GetField<ChapterLayout>(f.Host, "_layout").GetCharRect(0, offset)!.Value;
        SetField(reader, "_expectSelection", true);
        Assert.True(f.Host.SelectWordAt(rect.MidX, rect.MidY));
        Assert.Equal("正", reader.GetNativeState().SelectedText);
        var changes = 0;
        reader.NativePageTabsChanged += () => changes++;
        await reader.NativeSavePageTabAsync(null, "段落", "#FFA800");
        Assert.True(changes > 0);
        Assert.Null(reader.GetNativeState().SelectedText);
        Assert.Empty(await f.Modules.Reader.Data.GetAnnotationsAsync(f.FileId));
        var tab = Assert.Single(reader.NativeVisiblePageTabs());
        Assert.Equal("正", tab.Quote);
        var beforeEdit = changes;
        await reader.NativeSavePageTabAsync(tab.Id.ToString(), "新标题", "#FF7766");
        Assert.True(changes > beforeEdit);
        var edited = tab with { Title = "新标题", Color = "#FF7766" };
        Assert.Equal(edited, Assert.Single(reader.NativeVisiblePageTabs()));

        // Reload from disk with no in-memory records, then check a different file.
        GetField<System.Collections.IList>(reader, "_pageTabs").Clear();
        var beforeLoad = changes;
        await ReloadPageTabs(reader);
        Assert.True(changes > beforeLoad);
        Assert.Equal(edited, Assert.Single(reader.NativeVisiblePageTabs()));
        var file = GetField<BookFile>(reader, "_bookFile");
        SetField(reader, "_bookFile", new BookFile { Id = Guid.NewGuid(), BookId = file.BookId });
        Assert.Empty(reader.NativeVisiblePageTabs());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeJumpToPageTabAsync(tab.Id));
        await ReloadPageTabs(reader);
        Assert.Empty(reader.NativeVisiblePageTabs());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeJumpToPageTabAsync(tab.Id));
        SetField(reader, "_bookFile", file);
        await ReloadPageTabs(reader);
        var snapshot = reader.NativeVisiblePageTabs();
        Assert.Equal(edited, Assert.Single(snapshot));
        Assert.Equal(tab.Id, Assert.Single(reader.NativeCurrentPageTabIds()));
        var beforeScroll = changes;
        f.Host.ScrollByPixel(1200);
        var original = new ReaderContentPosition { TextOffset = offset };
        Assert.False(f.Host.IsContentPositionVisible(original));
        Assert.Same(snapshot, reader.NativeVisiblePageTabs());
        Assert.Equal(beforeScroll, changes);
        Assert.Empty(reader.NativeCurrentPageTabIds());
        await reader.NativeJumpToPageTabAsync(tab.Id);
        Assert.True(f.Host.IsContentPositionVisible(original));
        Assert.Equal(tab.Id, Assert.Single(reader.NativeCurrentPageTabIds()));
        await f.Navigate(1);
        Assert.Empty(reader.NativeCurrentPageTabIds());
        Assert.Same(snapshot, reader.NativeVisiblePageTabs());
        await reader.NativeJumpToPageTabAsync(tab.Id);
        Assert.Equal(f.Chapters[0], f.Host.LoadedChapterPath);
        Assert.True(f.Host.IsContentPositionVisible(original));
        Assert.Same(snapshot, reader.NativeVisiblePageTabs());
        var beforeDelete = changes;
        await reader.NativeDeletePageTabAsync(tab.Id);
        Assert.True(changes > beforeDelete);
        Assert.Empty(reader.NativeVisiblePageTabs());
        await ReloadPageTabs(reader);
        Assert.Empty(reader.NativeVisiblePageTabs());
    }, CancellationToken.None);

    [Fact]
    public Task PageTabsFollowSourceOrderAcrossSpreadsAndReflowWithoutAnnotations() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([100], flow: 1);
        var reader = f.Reader;
        var layout = new ReaderLayoutSettings { FlowMode = 1, TwoPageMode = true };
        SetField(reader, "_layout", layout);
        await f.Host.Configure(layout, 0, null, false, false);
        await f.Host.EnsureCompleteLayoutAsync();
        var pages = GetField<ChapterLayout>(f.Host, "_layout").Pages;
        var first = PageTabSource(f, pages[0].TextStartOffset, pages[2].TextEndOffset);
        var second = PageTabSource(f, pages[1].TextStartOffset, pages[1].TextEndOffset);
        var marks = GetField<List<ReaderAnnotation>>(reader, "_annotations");
        marks.AddRange([first, second]);
        await Task.WhenAll(reader.NativeSavePageTabAsync(null, "右", "#CCE8C6", second.Id),
            reader.NativeSavePageTabAsync("", "左", "#F8CDBD", first.Id));
        marks.Clear();
        await ReloadPageTabs(reader);
        var tabs = reader.NativeVisiblePageTabs();
        Assert.Equal(new[] { "左", "右" }, tabs.Select(tab => tab.Title));
        Assert.Equal(first.SelectedText[..256], tabs[0].Quote);
        Assert.NotEqual(first.Id, tabs[0].Id);
        await reader.NativeJumpToPageTabAsync(tabs[1].Id);
        Assert.Equal(0, f.Host.CurrentPage);
        Assert.Equal(2, reader.NativeCurrentPageTabIds().Length);
        Assert.True(f.Host.TurnPage(1));
        Assert.Empty(reader.NativeCurrentPageTabIds());
        Assert.Same(tabs, reader.NativeVisiblePageTabs());
        await reader.NativeJumpToPageTabAsync(tabs[0].Id);
        Assert.Equal(0, f.Host.CurrentPage);

        layout = layout with { TwoPageMode = false, FontScale = 1.7 };
        SetField(reader, "_layout", layout);
        await f.Host.Configure(layout, 0, null, false, false);
        await f.Host.EnsureCompleteLayoutAsync();
        f.Host.SeekToRatio(1);
        var target = new ReaderContentPosition { TextOffset = second.StartOffset };
        Assert.False(f.Host.IsContentPositionVisible(target));
        await reader.NativeJumpToPageTabAsync(tabs[1].Id);
        Assert.True(f.Host.IsContentPositionVisible(target));
        Assert.Same(tabs, reader.NativeVisiblePageTabs());
        Assert.False(File.Exists(Path.Combine(f.Modules.Paths.Root, "page-tabs", $"{f.FileId:N}.json")));
        var json = System.Text.Json.JsonSerializer.Serialize(await f.Modules.Reader.Data.UpdatePageTabsAsync(GetField<BookFile>(reader, "_bookFile").BookId, f.FileId));
        Assert.DoesNotContain(first.Note, json);
        Assert.DoesNotContain(first.Id.ToString(), json);
        Assert.Empty(await f.Modules.Reader.Data.GetAnnotationsAsync(f.FileId));
    }, CancellationToken.None);

    [Fact]
    public Task PageTabsJumpAcrossChaptersByQuoteContextAndRejectMissingTextBeforeMoving() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([80, 80], flow: 1);
        var reader = f.Reader;
        var marks = GetField<List<ReaderAnnotation>>(reader, "_annotations");
        await f.Navigate(1);
        const string quote = "正文";
        var start = f.Host.BodyText!.IndexOf(quote, StringComparison.Ordinal);
        var source = PageTabSource(f, start, start + quote.Length);
        source.Prefix = "第2章第1段。";
        source.Suffix = "随手指移动";
        marks.Add(source);
        await reader.NativeSavePageTabAsync(null, "第二章", "#F8CDBD", source.Id);
        await f.Navigate(0);
        var firstStart = f.Host.BodyText!.IndexOf("第1章第40段", StringComparison.Ordinal);
        var first = PageTabSource(f, firstStart, firstStart + 7);
        marks.Add(first);
        await reader.NativeSavePageTabAsync(null, "第一章", "#CCE8C6", first.Id);
        marks.Clear();
        await ReloadPageTabs(reader);
        var tabs = reader.NativeVisiblePageTabs();
        Assert.Equal(new[] { "第一章", "第二章" }, tabs.Select(tab => tab.Title));
        var saved = await f.Modules.Reader.Data.UpdatePageTabsAsync(GetField<BookFile>(reader, "_bookFile").BookId, f.FileId);

        // A nearer duplicate has the wrong context; the saved quote moved many pages.
        var filler = string.Concat(Enumerable.Repeat("<p>新增内容使段落位置发生变化。</p>", 70));
        await File.WriteAllTextAsync(f.Chapters[1], $"<html><body><p>另一处正文</p>{filler}<p>第2章第1段。正文随手指移动</p></body></html>");
        await reader.NativeJumpToPageTabAsync(tabs[1].Id);
        Assert.Equal(f.Chapters[1], f.Host.LoadedChapterPath);
        var moved = f.Host.BodyText!.LastIndexOf(quote, StringComparison.Ordinal);
        Assert.True(moved > start);
        Assert.Equal(tabs[1].Id, Assert.Single(reader.NativeCurrentPageTabIds()));
        Assert.True(f.Host.IsContentPositionVisible(new ReaderContentPosition { TextOffset = moved }));
        Assert.False(f.Host.IsContentPositionVisible(new ReaderContentPosition { TextOffset = start }));
        await reader.NativeJumpToPageTabAsync(tabs[0].Id);
        Assert.Equal(f.Chapters[0], f.Host.LoadedChapterPath);
        Assert.True(f.Host.IsContentPositionVisible(new ReaderContentPosition { TextOffset = firstStart }));

        await File.WriteAllTextAsync(f.Chapters[1], "<html><body><p>同样的位置已经变成其他文字，不能回退到失效的偏移。</p></body></html>");
        var prior = f.Host.GetScrollState();
        var progress = GetField<double>(reader, "_overallProgress");
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeJumpToPageTabAsync(tabs[1].Id));
        Assert.Equal(f.Chapters[0], f.Host.LoadedChapterPath);
        Assert.Equal(prior, f.Host.GetScrollState());
        Assert.Equal(progress, GetField<double>(reader, "_overallProgress"));
        Assert.Same(tabs, reader.NativeVisiblePageTabs());
        Assert.Equal(saved, await f.Modules.Reader.Data.UpdatePageTabsAsync(GetField<BookFile>(reader, "_bookFile").BookId, f.FileId));
        Assert.Empty(await f.Modules.Reader.Data.GetAnnotationsAsync(f.FileId));
    }, CancellationToken.None);

    [Fact]
    public Task PageTabRejectsMissingQuotesAndPreservesUnreadableFiles() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([5], flow: 1);
        var reader = f.Reader;
        var source = PageTabSource(f, 0, 3);
        GetField<List<ReaderAnnotation>>(reader, "_annotations").Add(source);
        var quote = source.SelectedText;
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeSavePageTabAsync(null, "  ", "#F8CDBD", source.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeSavePageTabAsync(null, "标题", "#FFFFFFF", source.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeSavePageTabAsync(null, new string('a', 17), "#F8CDBD", source.Id));
        source.SelectedText = "missing passage";
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeSavePageTabAsync(null, "标题", "#F8CDBD", source.Id));
        source.SelectedText = quote;
        await reader.NativeSavePageTabAsync(null, "标题", "#F8CDBD", source.Id);
        var tab = Assert.Single(reader.NativeVisiblePageTabs());
        var path = Path.Combine(f.Modules.Paths.Root, "page-tabs", $"{f.FileId:N}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "[");
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeDeletePageTabAsync(tab.Id));
        Assert.Equal("[", await File.ReadAllTextAsync(path));
        Assert.Equal(tab, Assert.Single(reader.NativeVisiblePageTabs()));
        SetField(reader, "_isPdf", true);
        Assert.Empty(reader.NativeVisiblePageTabs());
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeSavePageTabAsync(null, "标题", "#F8CDBD", source.Id));
    }, CancellationToken.None);

    private static Task ReloadPageTabs(ReaderPage reader) => (Task)typeof(ReaderPage)
        .GetMethod("LoadPageTabsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(reader, null)!;

    private static ReaderAnnotation PageTabSource(ScrollFixture f, int start, int end) => new()
    {
        BookFileId = f.FileId, ChapterPath = Path.GetFileName(f.Host.LoadedChapterPath!),
        StartOffset = start, EndOffset = end, SelectedText = f.Host.BodyText![start..end], Note = "private note"
    };
}
