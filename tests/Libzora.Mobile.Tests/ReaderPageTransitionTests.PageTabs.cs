using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Libzora.Core;
using Libzora.Layout;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed partial class ReaderPageTransitionTests
{
    [Fact]
    public Task PageTabSelectionPersistsIndependentlyAndTracksTheReadingSurface() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([50, 5]);
        var reader = f.Reader;
        var slot = reader.FindControl<ContentControl>("ReaderHostSlot")!;
        slot.Padding = new Thickness(11, 23, 17, 0);
        await Render();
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
        Assert.False(tab.Left);
        var origin = f.Host.TranslatePoint(default, reader)!.Value;
        Assert.Equal(origin.X + f.Host.Bounds.Width, tab.X, 3);
        Assert.Equal(origin.Y + rect.MidY, tab.Y, 3);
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
        await ReloadPageTabs(reader);
        Assert.Empty(reader.NativeVisiblePageTabs());
        SetField(reader, "_bookFile", file);
        await ReloadPageTabs(reader);
        f.Host.ScrollByPixel(12);
        Assert.Equal(edited.Y - 12, Assert.Single(reader.NativeVisiblePageTabs()).Y, 3);
        f.Host.ScrollByPixel(300);
        Assert.Empty(reader.NativeVisiblePageTabs());
        await f.Navigate(1);
        Assert.Empty(reader.NativeVisiblePageTabs());
        await f.Navigate(0);
        Assert.Equal(tab.Id, Assert.Single(reader.NativeVisiblePageTabs()).Id);
        var beforeDelete = changes;
        await reader.NativeDeletePageTabAsync(tab.Id);
        Assert.True(changes > beforeDelete);
        Assert.Empty(reader.NativeVisiblePageTabs());
        await ReloadPageTabs(reader);
        Assert.Empty(reader.NativeVisiblePageTabs());
    }, CancellationToken.None);

    [Fact]
    public Task PageTabFromAnnotationStaysOnTheFirstPageOfItsQuote() => session.Session.Dispatch(async () =>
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
        await Task.WhenAll(reader.NativeSavePageTabAsync("", "左", "#F8CDBD", first.Id),
            reader.NativeSavePageTabAsync(null, "右", "#CCE8C6", second.Id));
        marks.Clear();
        await ReloadPageTabs(reader);
        var tabs = reader.NativeVisiblePageTabs();
        Assert.Equal(2, tabs.Count);
        var left = Assert.Single(tabs, tab => tab.Left);
        var right = Assert.Single(tabs, tab => !tab.Left);
        Assert.Equal("左", left.Title);
        Assert.Equal(first.SelectedText, left.Quote);
        Assert.NotEqual(first.Id, left.Id);
        Assert.Equal("右", right.Title);
        Assert.Equal(f.Host.Bounds.Width, right.X - left.X, 3);
        Assert.True(f.Host.TurnPage(1));
        Assert.Empty(reader.NativeVisiblePageTabs());
        Assert.True(f.Host.TurnPage(-1));
        Assert.Equal(tabs, reader.NativeVisiblePageTabs());
        var json = await File.ReadAllTextAsync(Path.Combine(f.Modules.Paths.Root, "page-tabs", $"{f.FileId:N}.json"));
        Assert.DoesNotContain(first.Note, json);
        Assert.DoesNotContain(first.Id.ToString(), json);
        Assert.Empty(await f.Modules.Reader.Data.GetAnnotationsAsync(f.FileId));
    }, CancellationToken.None);

    [Fact]
    public Task PageTabFollowsTheQuoteAndHidesWhenItDisappears() => session.Session.Dispatch(async () =>
    {
        await using var f = await ScrollFixture.Create([8, 2], flow: 1);
        var reader = f.Reader;
        const string quote = "第1章第1段";
        var start = f.Host.BodyText!.IndexOf(quote, StringComparison.Ordinal);
        var source = PageTabSource(f, start, start + quote.Length);
        GetField<List<ReaderAnnotation>>(reader, "_annotations").Add(source);
        await reader.NativeSavePageTabAsync(null, "标题", "#F8CDBD", source.Id);
        var original = Assert.Single(reader.NativeVisiblePageTabs());
        SetField(reader, "_chapterIndex", 1);
        Assert.Empty(reader.NativeVisiblePageTabs());
        SetField(reader, "_chapterIndex", 0);
        var originalPath = f.Chapters[0];
        f.Chapters[0] = originalPath.ToUpperInvariant();
        Assert.Empty(reader.NativeVisiblePageTabs());
        f.Chapters[0] = originalPath;
        await f.Navigate(1);
        await File.WriteAllTextAsync(originalPath, $"<html><body><p>引言</p><p>第一节</p><p>正文</p><p>{quote}</p></body></html>");
        await f.Navigate(0);
        var moved = Assert.Single(reader.NativeVisiblePageTabs());
        Assert.Equal(original.Id, moved.Id);
        Assert.NotEqual(original.Y, moved.Y);
        await f.Navigate(1);
        await File.WriteAllTextAsync(originalPath, "<html><body><p>同样的位置已经变成其他文字，不能回退到失效的偏移。</p></body></html>");
        await f.Navigate(0);
        Assert.Empty(reader.NativeVisiblePageTabs());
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
        BookFileId = f.FileId, ChapterPath = Path.GetFileName(f.Chapters[0]),
        StartOffset = start, EndOffset = end, SelectedText = f.Host.BodyText![start..end], Note = "private note"
    };
}
