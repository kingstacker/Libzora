using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using Xunit;

namespace Libzora.Ui.Tests;

[Collection("Settings UI")]
public sealed class ReaderDoubleClickSelectionTests(SettingsUiSession session)
{
    [Theory]
    [InlineData(1, null)]
    [InlineData(0, null)]
    [InlineData(1, "chapter-11")]
    [InlineData(0, "chapter-11")]
    public Task CanAddSeveralPageTabsThroughSelectionMenu(int flow, string? fragment) => WithReader(
        new ReaderLayoutSettings(FlowMode: flow, BodyPadding: 52), async (scope, host, _) =>
        {
            var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub" };
            scope.Set("_readerBookFile", file);
            var rows = scope.Get<StackPanel>("ReaderPageTabRows");
            var words = new[] { "English", "readers", "well-known" };
            for (var i = 0; i < words.Length; i++)
            {
                var word = words[i];
                var point = WordPoint(scope, host, host.BodyText!.IndexOf(word, StringComparison.Ordinal), word.Length);
                Click(scope.Window, point);
                Click(scope.Window, point);
                await ReaderTests.Render();
                Assert.Equal(word, scope.Field<string?>("_readerPendingSelection"));
                var add = scope.Get<Button>("ReaderSelectionPageTabButton");
                Assert.True(add.IsEffectivelyVisible);
                var root = TopLevel.GetTopLevel(add)!;
                var action = add.TranslatePoint(new Point(add.Bounds.Width / 2, add.Bounds.Height / 2), root)!.Value;
                root.MouseDown(action, MouseButton.Left);
                root.MouseUp(action, MouseButton.Left);
                await ReaderTests.Render();
                var editor = Assert.Single(scope.Window.OwnedWindows.OfType<Window>());
                var title = Assert.Single(editor.GetVisualDescendants().OfType<TextBox>());
                Assert.Equal(word, title.Text);
                title.Text = $"标签{i + 1}";
                await ReaderTests.Render();
                var save = editor.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault);
                Click(editor, save.TranslatePoint(new Point(save.Bounds.Width / 2, save.Bounds.Height / 2), editor)!.Value);
                for (var j = 0; j < 70 && rows.Children.Count <= i; j++) await Task.Delay(20);
                await ReaderTests.Render();
                Assert.Equal(i + 1, rows.Children.Count);
            }
            Assert.Equal(words, (await scope.Field<ReaderDataService>("_readerData").UpdatePageTabsAsync(file.BookId, file.Id)).Select(t => t.Quote));
            Assert.Null(scope.Field<string?>("_readerPendingSelection"));
        }, fragment: fragment);

    [Fact]
    public Task PageTabsRefreshInOpenDesktopReaderAfterSync() => WithReader(
        new ReaderLayoutSettings(FlowMode: 1), async (scope, host, _) =>
        {
            var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub" };
            scope.Set("_readerBookFile", file);
            var data = scope.Field<ReaderDataService>("_readerData");
            await data.InitializeAsync();
            var start = host.BodyText!.IndexOf("English", StringComparison.Ordinal);
            var tab = new LocalPageTab(Guid.NewGuid(), "Remote", "#FBE6A8", "double-click.xhtml",
                start, start + 7, "English", "", "");
            await data.UpdatePageTabsAsync(file.BookId, file.Id, rows => rows.Add(tab));
            await scope.Call<Task>("RefreshOpenReaderAfterS3SyncAsync");
            await ReaderTests.Render();
            var rows = scope.Get<StackPanel>("ReaderPageTabRows");
            Assert.Equal(tab, Assert.Single(rows.Children.OfType<Button>()).Tag);
            await data.UpdatePageTabsAsync(file.BookId, file.Id, list => list.Clear());
            await scope.Call<Task>("RefreshOpenReaderAfterS3SyncAsync");
            Assert.False(scope.Get<ScrollViewer>("ReaderPageTabRail").IsVisible);
        });

    [Theory]
    [InlineData(24)]
    [InlineData(52)]
    public Task PageTabRailShowsEnglishAndFullChineseTitles(int padding) => WithReader(
        new ReaderLayoutSettings(FlowMode: 1, BodyPadding: padding), async (scope, host, _) =>
        {
            var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub" };
            scope.Set("_readerBookFile", file);
            var titles = new[] { "各类武器", "English", "章末重要线索", "Zora Reader", "括多种火炮，张士诚和他的两个弟弟", "第11章笔记",
                "internationalization", "阅读English笔记", "one two three four five", "café résumé" };
            var start = host.BodyText!.IndexOf("English", StringComparison.Ordinal);
            var viewport = host.Bounds;
            Action<List<LocalPageTab>> add = tabs =>
            {
                foreach (var title in titles)
                    tabs.Add(new LocalPageTab(Guid.NewGuid(), title, "#FBE6A8", "double-click.xhtml",
                        start, start + 7, "English", "", ""));
            };
            await scope.Call<Task>("UpdateReaderPageTabsAsync", file.Id, CancellationToken.None, add);
            await ReaderTests.Render();
            var rows = scope.Get<StackPanel>("ReaderPageTabRows").Children.OfType<Button>().ToArray();
            Assert.Equal(titles.Length, rows.Length);
            Assert.Equal(viewport.Height, host.Bounds.Height);
            Assert.True(viewport.Width >= host.Bounds.Width);
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.InRange(rows[i].Bounds.Height, 76, 110);
                var columns = Columns(i);
                Assert.InRange(columns.Length, 1, 3);
                Assert.Equal(titles[i].Replace(" ", ""), string.Concat(columns).Replace(" ", ""));
                var panel = (StackPanel)((Grid)rows[i].Content!).Children[1];
                foreach (var column in panel.Children.Cast<StackPanel>())
                {
                    Assert.True(column.IsEffectivelyVisible && column.Bounds.Width > 0 && column.Bounds.Height > 0);
                    var origin = column.TranslatePoint(default, rows[i])!.Value;
                    Assert.InRange(origin.Y, 3, 5);
                    Assert.InRange(origin.X, 0, rows[i].Bounds.Width - column.Bounds.Width + 1);
                    Assert.True(origin.Y + column.Bounds.Height <= rows[i].Bounds.Height - 3);
                }
            }
            string[] Columns(int index) => ((StackPanel)((Grid)rows[index].Content!).Children[1]).Children
                .Cast<StackPanel>().Reverse().Select(column => string.Concat(
                    column.GetVisualDescendants().OfType<TextBlock>().Select(l => l.Text))).ToArray();
            Assert.Equal(new[] { "English" }, Columns(1));
            Assert.Equal(new[] { "Zora Reader" }, Columns(3));
            Assert.Equal(new[] { 6, 6, 4 }, Columns(4).Select(c => c.Length));
            Assert.Equal(new[] { "internationalization" }, Columns(6));
            Assert.Contains(Columns(7), c => c.Contains("English"));
            Assert.True(Columns(8).Length > 1);
            Assert.Equal(titles[8], string.Join(" ", Columns(8)));
            Assert.Equal(new[] { "café résumé" }, Columns(9));
            Assert.True(rows[1].Bounds.Height < 110);
            var shortPaper = rows[0].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
            var widePaper = rows[4].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
            var hostMargin = scope.Get<Grid>("ReaderWebViewHost").Margin.Right;
            Assert.True(widePaper.Data!.Bounds.Width <= host.HorizontalPageInset + hostMargin);
            Assert.True(widePaper.Data.Bounds.Width > shortPaper.Data!.Bounds.Width);
            Assert.Equal(110, rows[4].Bounds.Height);
            Assert.Equal(110, rows[2].Bounds.Height);
            var output = Environment.GetEnvironmentVariable("LIBZORA_SELECTION_ARTIFACTS");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                using var frame = scope.Window.CaptureRenderedFrame();
                frame!.Save(Path.Combine(output, $"tab-titles-{padding}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
        }, fragment: "chapter-11");

    [Fact]
    public Task PageTabActionStaysHiddenForRevealedFootnote() => WithReader(
        new ReaderLayoutSettings(), async (scope, host, _) =>
        {
            scope.Set("_readerBookFile", new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub" });
            Assert.True(host.HasExpandedFootnote);
            var point = WordPoint(scope, host, host.BodyText!.IndexOf("English", StringComparison.Ordinal), 7);
            Click(scope.Window, point);
            Click(scope.Window, point);
            await ReaderTests.Render();
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            Assert.False(scope.Get<Button>("ReaderSelectionPageTabButton").IsVisible);
        }, "<p>正文</p><aside id='footnote-1'><p>English note</p></aside>", "footnote-1");

    [Theory]
    [InlineData(false, "solid")]
    [InlineData(false, "marker")]
    [InlineData(true, "wavy")]
    public Task OnlyNotesHaveASingleClickableIconOnTheirLastPage(bool vertical, string style) => WithReader(
        new ReaderLayoutSettings(FlowMode: 1, VerticalWriting: vertical), async (scope, host, messages) =>
        {
            var layout = Layout(host);
            var pages = layout.Pages;
            var start = pages[0].TextStartOffset + 5;
            var end = pages[1].TextStartOffset + 14;
            var annotation = new ReaderAnnotation { StartOffset = start, EndOffset = end,
                SelectedText = host.BodyText![start..end], UnderlineStyle = style };
            var method = typeof(NativeReaderHost).GetMethod("AnnotationOverlaysFor", BindingFlags.Instance | BindingFlags.NonPublic)!;
            TypesetAnnotationOverlay Read(int index) => Assert.Single(
                (IReadOnlyList<TypesetAnnotationOverlay>)method.Invoke(host, [pages[index]])!);
            host.SetAnnotations([annotation]);
            Assert.Null(Read(0).NoteIcon);
            Assert.Null(Read(1).NoteIcon);
            annotation.Note = "正文批注";
            host.SetAnnotations([annotation]);
            Assert.Null(Read(0).NoteIcon);
            var last = Read(1);
            var icon = Assert.IsType<SkiaSharp.SKRect>(last.NoteIcon);
            Assert.InRange(icon.Left, last.Bands[^1].Right - 2, last.Bands[^1].Right + 2);
            Assert.InRange(icon.Top, last.Bands[^1].Bottom - 2, last.Bands[^1].Bottom + 2);
            Assert.True(host.TurnPage(1));
            await ReaderTests.Render();
            var origin = (Point)typeof(NativeReaderHost).GetMethod("PageOrigin", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(host, [1])!;
            var center = origin + new Vector(icon.MidX, icon.MidY);
            scope.Window.MouseMove(host.TranslatePoint(center, scope.Window)!.Value);
            await ReaderTests.Render();
            Assert.Contains(messages, item => MessageType(item) == "annotationHover");
            var marked = await host.CaptureVisiblePageAsync(CancellationToken.None);
            annotation.Note = "  ";
            host.SetAnnotations([annotation]);
            Assert.Null(Read(1).NoteIcon);
            var unmarked = await host.CaptureVisiblePageAsync(CancellationToken.None);
            Assert.False(marked!.SequenceEqual(unmarked!));
        });

    [Fact]
    public Task PageTabFromSelectionPersistsAndPointsOnlyToItsPage() => WithReader(
        new ReaderLayoutSettings(FlowMode: 1, BodyPadding: 52), async (scope, host, _) =>
        {
            var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub" };
            scope.Set("_readerBookFile", file);
            var start = host.BodyText!.IndexOf("English", StringComparison.Ordinal);
            var point = WordPoint(scope, host, start, 7);
            Click(scope.Window, point);
            Click(scope.Window, point);
            await ReaderTests.Render();
            var add = scope.Get<Button>("ReaderSelectionPageTabButton");
            Assert.True(add.IsEffectivelyVisible);
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await ReaderTests.Render();
            var editor = Assert.Single(scope.Window.OwnedWindows.OfType<Window>());
            var input = Assert.Single(editor.GetVisualDescendants().OfType<TextBox>());
            input.Text = "重点";
            editor.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var rail = scope.Get<ScrollViewer>("ReaderPageTabRail");
            for (var i = 0; i < 50 && !rail.IsVisible; i++) await Task.Delay(20);
            await ReaderTests.Render();
            Assert.True(rail.IsEffectivelyVisible);
            var tab = Assert.Single(await scope.Field<ReaderDataService>("_readerData").UpdatePageTabsAsync(file.BookId, file.Id));
            Assert.Equal("重点", tab.Title);
            Assert.Equal("English", tab.Quote);
            var rows = scope.Get<StackPanel>("ReaderPageTabRows");
            var row = Assert.IsType<Button>(Assert.Single(rows.Children));
            Assert.True(row.Bounds.Width >= 44 && row.Bounds.Height >= 72);
            var paper = row.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
            Assert.Equal(2, paper.Data!.Bounds.Left);
            Assert.True(host.TurnPage(1));
            await ReaderTests.Render();
            Assert.Equal(14, paper.Data!.Bounds.Left);
            Click(scope.Window, row.TranslatePoint(new Point(40, 35), scope.Window)!.Value);
            for (var i = 0; i < 100 && (host.CurrentPage != 0 || scope.Field<bool>("_jumpingToPageTab")); i++)
                await Task.Delay(20);
            Assert.Equal(0, host.CurrentPage);
            Assert.Equal(2, paper.Data!.Bounds.Left);
            var nextOffset = host.BodyText!.IndexOf("English", Layout(host).Pages[1].TextStartOffset, StringComparison.Ordinal);
            Action<List<LocalPageTab>> addTabs = tabs =>
            {
                var titles = new[] { "人物", "伏笔", "重读", "索引" };
                var colors = new[] { "#CCE8C6", "#DFD0F1", "#C9DFF3", "#F8CDBD" };
                for (var i = 0; i < titles.Length; i++)
                {
                    tabs.Add(tab with { Id = Guid.NewGuid(), Title = titles[i], Color = colors[i],
                        StartOffset = nextOffset, EndOffset = nextOffset + 7, Prefix = "", Suffix = "" });
                }
            };
            await scope.Call<Task>("UpdateReaderPageTabsAsync", file.Id, CancellationToken.None, addTabs);
            await ReaderTests.Render();
            Assert.Equal(5, rows.Children.Count);
            var output = Environment.GetEnvironmentVariable("LIBZORA_SELECTION_ARTIFACTS");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                using var frame = scope.Window.CaptureRenderedFrame();
                frame!.Save(Path.Combine(output, "desktop-page-tabs.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            var modes = scope.Get<Panel>("ReaderPageTabModes").Children.OfType<RadioButton>().ToArray();
            modes.Single(b => b.Tag?.ToString() == "Strips").IsChecked = true;
            await ReaderTests.Render();
            Assert.Equal(25, rows.Children[0].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single().Data!.Bounds.Left);
            modes.Single(b => b.Tag?.ToString() == "Hidden").IsChecked = true;
            Assert.False(rail.IsVisible);
            Assert.Equal(0, host.CurrentPage);
            await scope.Field<Task>("_readerAppearanceSaveTask");
            Assert.Equal(ReaderPageTabMode.Hidden, (await new AppSettingsStore(scope.Paths).LoadAsync()).ReaderPageTabs);
            scope.Call("ResetReaderPageTabs");
            Assert.False(rail.IsVisible);
            Assert.Empty(rows.Children);
        });

    [Theory]
    [InlineData(1, false, false, false, "English")]
    [InlineData(0, false, false, false, "English")]
    [InlineData(1, false, true, false, "English")]
    [InlineData(1, false, true, true, "English")]
    [InlineData(1, true, false, false, "English")]
    [InlineData(1, false, false, false, "don't")]
    [InlineData(1, false, false, false, "well-known")]
    public Task DoubleClickSelectsTheWholeWordAndOpensTheFloatingMenu(
        int flowMode, bool vertical, bool spread, bool secondPage, string word) => WithReader(
        new ReaderLayoutSettings(FlowMode: flowMode, VerticalWriting: vertical, TwoPageMode: spread),
        async (scope, host, messages) =>
        {
            var layout = Layout(host);
            var page = layout.Pages[secondPage ? 1 : 0];
            var start = host.BodyText!.IndexOf(word, page.TextStartOffset, StringComparison.Ordinal);
            Assert.InRange(start, page.TextStartOffset, page.TextEndOffset - word.Length);
            var point = WordPoint(scope, host, start, word.Length);

            Click(scope.Window, point);
            Assert.False(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            Click(scope.Window, point);
            await ReaderTests.Render();

            Assert.Equal(word, scope.Field<string?>("_readerPendingSelection"));
            Assert.Equal(start, scope.Field<int>("_readerPendingSelectionStartOffset"));
            Assert.Equal(start + word.Length, scope.Field<int>("_readerPendingSelectionEndOffset"));
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            Assert.True(scope.Get<Border>("ReaderSelectionPopupBar").IsEffectivelyVisible);
            var selection = messages.Last(message => MessageType(message) == "selection");
            Assert.Equal(word, selection.GetProperty("text").GetString());
            Assert.True(selection.GetProperty("bottom").GetDouble() > selection.GetProperty("y").GetDouble());

            await WaitForDoubleClickWindow(host);
            if (host.IsPaginated)
                Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");
            Assert.Equal(0, host.CurrentPage);
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
        });

    [Theory]
    [InlineData("don't", 3)]
    [InlineData("well-known", 4)]
    public Task DoubleClickOnAnInternalConnectorSelectsTheWholeWord(string word, int characterIndex) =>
        WithReader(new ReaderLayoutSettings(), async (scope, host, _) =>
        {
            var start = host.BodyText!.IndexOf(word, StringComparison.Ordinal);
            var point = WordPoint(scope, host, start, characterIndex + 1);
            Click(scope.Window, point);
            Click(scope.Window, point);
            await ReaderTests.Render();

            Assert.Equal(word, scope.Field<string?>("_readerPendingSelection"));
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
        });

    [Theory]
    [InlineData("<p>first</p><p>second</p>", "first")]
    [InlineData("<p>first</p><p>second</p>", "second")]
    [InlineData("<p>first<br/>second</p>", "first")]
    [InlineData("<p>first<br/>second</p>", "second")]
    [InlineData("<p>'first'</p><p>second</p>", "first")]
    [InlineData("<p>Eng<em>li</em>sh, reader.</p>", "English")]
    public Task WordBoundariesRespectParagraphsAndLineBreaksButNotInlineEmphasis(string body, string word) =>
        WithReader(new ReaderLayoutSettings(), async (scope, host, _) =>
        {
            var start = host.BodyText!.IndexOf(word, StringComparison.Ordinal);
            var point = WordPoint(scope, host, start, word.Length);
            Click(scope.Window, point);
            Click(scope.Window, point);
            await ReaderTests.Render();

            Assert.Equal(word, scope.Field<string?>("_readerPendingSelection"));
            Assert.Equal(start, scope.Field<int>("_readerPendingSelectionStartOffset"));
            Assert.Equal(start + word.Length, scope.Field<int>("_readerPendingSelectionEndOffset"));
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
        }, body);

    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    public Task DoubleClickInAPageTurnZoneDoesNotTurnThePage(string side) => WithReader(
        new ReaderLayoutSettings(), async (scope, host, messages) =>
        {
            Assert.True(host.TurnPage(1));
            await ReaderTests.Render();
            var page = host.CurrentPage;
            var point = WordPointInSide(scope, host, side);

            Click(scope.Window, point);
            Click(scope.Window, point);
            await WaitForDoubleClickWindow(host);

            Assert.Equal(page, host.CurrentPage);
            Assert.Equal("English", scope.Field<string?>("_readerPendingSelection"));
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");
        });

    [Fact]
    public Task SingleClickOnTextStillTurnsAfterTheDoubleClickWindow() => WithReader(
        new ReaderLayoutSettings(), async (scope, host, messages) =>
        {
            var page = host.CurrentPage;
            Click(scope.Window, WordPointInSide(scope, host, "right"));

            Assert.Equal(page, host.CurrentPage);
            Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");
            await WaitForDoubleClickWindow(host);

            Assert.Equal(page + 1, host.CurrentPage);
            Assert.Single(messages, message => MessageType(message) == "pageClick");
            Assert.False(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
        });

    [Fact]
    public Task SingleClickOnBlankSpaceStillTurnsImmediately() => WithReader(
        new ReaderLayoutSettings(), async (scope, host, messages) =>
        {
            Assert.True(host.TurnPage(1));
            var point = host.TranslatePoint(new Point(4, 4), scope.Window)!.Value;
            Click(scope.Window, point);

            Assert.Single(messages, message => MessageType(message) == "pageClick");
            await ReaderTests.Render();
            Assert.Equal(0, host.CurrentPage);
        });

    [Fact]
    public Task DragOnTheSecondClickSelectsWholeWords() => WithReader(
        new ReaderLayoutSettings(), async (scope, host, messages) =>
        {
            var start = host.BodyText!.IndexOf("English", StringComparison.Ordinal);
            var first = Layout(host).GetCharRect(0, start + 1)!.Value;
            var last = Layout(host).GetCharRect(0, start + 4)!.Value;
            var from = host.TranslatePoint(new Point(first.Left + 1, first.MidY), scope.Window)!.Value;
            var to = host.TranslatePoint(new Point(last.Right - 1, last.MidY), scope.Window)!.Value;

            Click(scope.Window, from);
            scope.Window.MouseDown(from, MouseButton.Left);
            scope.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            scope.Window.MouseUp(to, MouseButton.Left);
            await WaitForDoubleClickWindow(host);

            Assert.Equal("English", scope.Field<string?>("_readerPendingSelection"));
            Assert.Equal(start, scope.Field<int>("_readerPendingSelectionStartOffset"));
            Assert.Equal(start + "English".Length, scope.Field<int>("_readerPendingSelectionEndOffset"));
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");
        });

    [Theory]
    [InlineData(0, false, "<p>English, readers don't skip well-known!</p>", "English", "readers", "English, readers")]
    [InlineData(0, true, "<p>English, readers don't skip well-known!</p>", "English", "readers", "English, readers")]
    [InlineData(1, false, "<p>English, readers don't skip well-known!</p>", "don't", "well-known", "don't skip well-known")]
    [InlineData(1, true, "<p>English, readers don't skip well-known!</p>", "don't", "well-known", "don't skip well-known")]
    [InlineData(0, false, "<p>first</p><p>second</p><p>third</p>", "second", "second", "second")]
    [InlineData(0, true, "<p>first<br/>second<br/>third</p>", "second", "second", "second")]
    [InlineData(0, false, "<p>Eng<em>li</em>sh, reader.</p>", "English", "English", "English")]
    [InlineData(0, false, "<p>中文阅读</p>", "中文", "阅读", "文阅")]
    [InlineData(0, true, "<p>中文阅读</p>", "中文", "阅读", "文阅")]
    [InlineData(0, false, "<p>curious</p><p>readers</p>", "curious", "readers", "curiousreaders")]
    [InlineData(0, true, "<p>curious</p><p>readers</p>", "curious", "readers", "curiousreaders")]
    public Task MouseDragSnapsWordEndpointsWithoutJoiningStructuralBreaks(
        int flowMode, bool reverse, string body, string firstWord, string lastWord, string expected) => WithReader(
        new ReaderLayoutSettings(FlowMode: flowMode), async (scope, host, messages) =>
        {
            var text = host.BodyText!;
            var start = text.IndexOf(firstWord, StringComparison.Ordinal) + 1;
            var end = text.IndexOf(lastWord, StringComparison.Ordinal) + lastWord.Length - 1;
            var from = CaretPoint(scope, host, start, trailing: false);
            var to = CaretPoint(scope, host, end - 1, trailing: true);
            scope.Window.MouseDown(reverse ? to : from, MouseButton.Left);
            scope.Window.MouseMove(reverse ? from : to, RawInputModifiers.LeftMouseButton);
            scope.Window.MouseUp(reverse ? from : to, MouseButton.Left);
            await ReaderTests.Render();

            Assert.Equal(expected, scope.Field<string?>("_readerPendingSelection"));
            var selection = messages.Last(message => MessageType(message) == "selection");
            var selectedStart = selection.GetProperty("startOffset").GetInt32();
            var selectedEnd = selection.GetProperty("endOffset").GetInt32();
            Assert.Equal(expected, text[selectedStart..selectedEnd]);
            Assert.Equal(selectedStart, scope.Field<int>("_readerPendingSelectionStartOffset"));
            Assert.Equal(selectedEnd, scope.Field<int>("_readerPendingSelectionEndOffset"));
            Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");

            var output = Environment.GetEnvironmentVariable("LIBZORA_SELECTION_ARTIFACTS");
            if (!string.IsNullOrWhiteSpace(output) && firstWord == "English" && lastWord == "readers")
            {
                Directory.CreateDirectory(output);
                using var frame = scope.Window.CaptureRenderedFrame();
                frame!.Save(Path.Combine(output, $"desktop-whole-word-{flowMode}-{reverse}.png"),
                    Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
        }, body);

    private static Point CaretPoint(ReaderTestWindow scope, NativeReaderHost host, int offset, bool trailing)
    {
        var layout = Layout(host);
        var page = layout.GetPageIndexOfOffset(offset);
        var rect = layout.GetCharRect(page, offset)!.Value;
        var origin = (Point)typeof(NativeReaderHost)
            .GetMethod("PageOrigin", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host, [page])!;
        return host.TranslatePoint(origin + new Vector(trailing ? rect.Right - 0.1 : rect.Left + 0.1, rect.MidY), scope.Window)!.Value;
    }

    [Fact]
    public Task StoppingTheReaderCancelsADeferredTextClick() => WithReader(
        new ReaderLayoutSettings(), async (scope, host, messages) =>
        {
            Click(scope.Window, WordPointInSide(scope, host, "right"));
            host.Stop();
            await WaitForDoubleClickWindow(host);

            Assert.Equal(0, host.CurrentPage);
            Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");
        });

    [Fact]
    public Task MouseLongPressSelectsTheWholeWordAndOpensTheFloatingMenu() => WithReader(
        new ReaderLayoutSettings(), async (scope, host, messages) =>
        {
            var start = host.BodyText!.IndexOf("well-known", StringComparison.Ordinal);
            Assert.True(start >= 0);
            var point = WordPoint(scope, host, start, "well-known".Length);

            scope.Window.MouseDown(point, MouseButton.Left);
            Assert.False(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            await Task.Delay(520);
            await ReaderTests.Render();

            var selStart = (int)typeof(NativeReaderHost)
                .GetField("_selectionStart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
            var selEnd = (int)typeof(NativeReaderHost)
                .GetField("_selectionEnd", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
            Assert.Equal("well-known", host.BodyText![selStart..selEnd]);
            scope.Window.MouseUp(point, MouseButton.Left);
            await ReaderTests.Render();

            Assert.Equal("well-known", scope.Field<string?>("_readerPendingSelection"));
            Assert.True(scope.Get<Popup>("ReaderSelectionHostPopup").IsOpen);
            Assert.True(scope.Get<Border>("ReaderSelectionPopupBar").IsEffectivelyVisible);
            await WaitForDoubleClickWindow(host);
            Assert.DoesNotContain(messages, message => MessageType(message) == "pageClick");
        });

    private Task WithReader(ReaderLayoutSettings settings,
        Func<ReaderTestWindow, NativeReaderHost, List<JsonElement>, Task> action, string? body = null, string? fragment = null) =>
        session.Session.Dispatch(async () =>
        {
            await using var scope = await ReaderTestWindow.Create();
            using var host = new NativeReaderHost();
            var path = Path.Combine(scope.Paths.ReaderCache, "double-click.xhtml");
            var paragraph = "English, readers don't skip well-known! "
                + string.Join(" ", Enumerable.Repeat("English", 30));
            await File.WriteAllTextAsync(path, "<html><body>"
                + (fragment == "chapter-11" ? "<h1 id='chapter-11'>第十一章</h1>" : "")
                + (body ?? string.Concat(Enumerable.Repeat("<p>" + paragraph + "</p>", 30)))
                + "</body></html>");
            scope.Set("_readerLayout", settings);
            scope.Set("_readerPageAnimation", 0);
            scope.Set("_readerDocument", new EpubReaderDocument(scope.Paths.ReaderCache, [path], [], []));
            scope.Set("_readerActiveHost", host);
            scope.Get<ContentControl>("ReaderActiveHostSlot").Content = host;
            scope.Get<Control>("LibraryRoot").IsVisible = false;
            scope.Get<Control>("ReaderRoot").IsVisible = true;
            scope.Call("ApplyReaderPanelLayout");
            await ReaderTests.Render();

            var messages = new List<JsonElement>();
            EventHandler<ReaderWebMessageReceivedEventArgs> handler = (_, args) =>
            {
                using var message = JsonDocument.Parse(args.Body!);
                messages.Add(message.RootElement.Clone());
                scope.Call("ReaderHost_WebMessageReceived", host, args);
            };
            host.WebMessageReceived += handler;
            try
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                host.NavigationCompleted += (_, args) => { if (args.IsSuccess) ready.TrySetResult(); };
                host.Navigate(new UriBuilder(new Uri(path)) { Fragment = fragment ?? "" }.Uri, settings, false);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await ReaderTests.Render();
                messages.Clear();
                await action(scope, host, messages);
            }
            finally
            {
                host.WebMessageReceived -= handler;
                scope.Call("HideReaderSelectionPopup");
                scope.Get<ContentControl>("ReaderActiveHostSlot").Content = null;
                scope.Set("_readerActiveHost", null);
            }
            return true;
        }, CancellationToken.None);

    private static Point WordPoint(ReaderTestWindow scope, NativeReaderHost host, int start, int length)
    {
        var layout = Layout(host);
        var offset = start + length - 1;
        var page = layout.GetPageIndexOfOffset(offset);
        var rect = layout.GetCharRect(page, offset)!.Value;
        var origin = (Point)typeof(NativeReaderHost)
            .GetMethod("PageOrigin", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host, [page])!;
        // The trailing half of the final glyph must select this word, not the
        // punctuation or space after the caret boundary.
        var local = host.Vertical
            ? new Point(rect.MidX, rect.Bottom - 1)
            : new Point(rect.Right - 1, rect.MidY);
        return host.TranslatePoint(origin + new Vector(local.X, local.Y), scope.Window)!.Value;
    }

    private static Point WordPointInSide(ReaderTestWindow scope, NativeReaderHost host, string side)
    {
        var page = Layout(host).Pages[host.CurrentPage];
        var text = host.BodyText!;
        for (var offset = text.IndexOf("English", page.TextStartOffset, StringComparison.Ordinal);
             offset >= 0 && offset + 7 <= page.TextEndOffset;
             offset = text.IndexOf("English", offset + 7, StringComparison.Ordinal))
        {
            var point = WordPoint(scope, host, offset, 7);
            var local = scope.Window.TranslatePoint(point, host)!.Value;
            if (side == "left" ? local.X < host.Bounds.Width / 3 : local.X > host.Bounds.Width * 2 / 3)
                return point;
        }
        throw new InvalidOperationException($"No English word in the {side} page-turn zone.");
    }

    private static void Click(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static async Task WaitForDoubleClickWindow(NativeReaderHost host)
    {
        var interval = host.GetPlatformSettings()?.GetDoubleTapTime(PointerType.Mouse)
            ?? TimeSpan.FromMilliseconds(400);
        await Task.Delay(interval + TimeSpan.FromMilliseconds(200));
        await ReaderTests.Render();
    }

    private static ChapterLayout Layout(NativeReaderHost host) => (ChapterLayout)typeof(NativeReaderHost)
        .GetField("_layout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;

    private static string? MessageType(JsonElement message) => message.GetProperty("type").GetString();
}
