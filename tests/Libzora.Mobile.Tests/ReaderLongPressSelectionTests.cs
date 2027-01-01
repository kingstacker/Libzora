using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class ReaderLongPressSelectionTests(MobileUiSession session)
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public Task LongPressSelectsOneCharacterAndReleaseKeepsTheToolbar(int flow, bool vertical) =>
        session.Session.Dispatch<bool>(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "libzora-reader-long-press-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var paths = new AppPaths(root);
            var services = new MobileServices(paths, new TestProtector(), new BookMetadataService(),
                new UnavailableBookFormatConverter(), new NoFileImportSource());
            using var modules = MobileComposition.Create(services);
            var shell = new MobileShell(modules, services, new MobilePreferencesStore(paths));
            var reader = new ReaderPage(new Book { Id = Guid.NewGuid(), Title = "长按选择回归" }, modules, shell);
            reader.UseNativeFrontend();
            typeof(ReaderPage).GetField("_started", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(reader, true);

            using var host = new NativeReaderHost { Focusable = false };
            var handler = typeof(ReaderPage)
                .GetMethod("OnReaderWebMessage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<EventHandler<ReaderWebMessageReceivedEventArgs>>(reader);
            host.WebMessageReceived += handler;
            typeof(ReaderPage).GetField("_readerHost", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(reader, host);
            reader.FindControl<ContentControl>("ReaderHostSlot")!.Content = host;
            var states = new List<NativeReaderState>();
            reader.NativeStateChanged += states.Add;
            var window = new Window { Width = 390, Height = 844, Content = reader };
            try
            {
                var chapterPath = Path.Combine(root, "chapter.xhtml");
                await File.WriteAllTextAsync(chapterPath,
                    "<html><body><p>中文长按只选一个字，English words stay whole.</p><p>清风徐来</p>"
                    + string.Concat(Enumerable.Repeat("<p>傍晚的风吹过窗帘，远处传来清脆的铃响。桂花树的枝叶探进窗台。</p>", 80))
                    + "</body></html>");
                window.Show();
                await Render();

                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                host.NavigationCompleted += (_, args) => { if (args.IsSuccess) ready.TrySetResult(); };
                host.Navigate(new Uri(chapterPath));
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await Render();

                await host.Configure(new ReaderLayoutSettings { FlowMode = flow, VerticalWriting = vertical },
                    0, null, false, false);
                await Render();

                var layout = (ChapterLayout)typeof(NativeReaderHost)
                    .GetField("_layout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                var bodyText = host.BodyText!;
                var offset = bodyText.IndexOf('中');
                Assert.True(offset >= 0);
                var page = layout.GetPageIndexOfOffset(offset);
                var rect = layout.GetCharRect(page, offset);
                Assert.NotNull(rect);

                // Press just past the glyph's midpoint: the long press must
                // still select 中, not the caret boundary before 文.
                var point = host.TranslatePoint(
                    new Point(rect.Value.Right - 1, (rect.Value.Top + rect.Value.Bottom) / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                typeof(ReaderPage).GetMethod("OnLongPress", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(reader, [null, EventArgs.Empty]);
                await Render();

                // Ink is painted immediately; the native bar is published
                // on release, after the initial long-press drag has settled.
                var selectionStart = (int)typeof(NativeReaderHost)
                    .GetField("_selectionStart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                var selectionEnd = (int)typeof(NativeReaderHost)
                    .GetField("_selectionEnd", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
                Assert.Equal((offset, offset + 1), (selectionStart, selectionEnd));

                window.MouseUp(point, MouseButton.Left);
                await Render();
                var selected = states[^1];
                Assert.Equal("中", selected.SelectedText);
                Assert.NotNull(selected.SelectionBounds);
                Assert.True(selected.SelectionBounds!.X >= 0);

                // Tapping the highlight must not clear it, including on a
                // single CJK character where the two hit targets overlap.
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Render();
                Assert.Equal("中", states[^1].SelectedText);

                async Task Drag(bool start, int character)
                {
                    var bounds = states[^1].SelectionBounds!;
                    var grip = (start ? bounds.Start : bounds.End)!.Value;
                    Assert.Equal(vertical, grip.DX != 0);
                    var drop = host.TranslatePoint(new Point(grip.X + grip.DX, grip.Y + grip.DY), window)!.Value;
                    var target = layout.GetCharRect(page, offset + character)!.Value;
                    var nearEnd = start ? 1 : -1;
                    var x = vertical ? target.MidX : (start ? target.Left : target.Right) + nearEnd;
                    var y = vertical ? (start ? target.Top : target.Bottom) + nearEnd : target.MidY;
                    var next = host.TranslatePoint(new Point(x + grip.DX, y + grip.DY), window)!.Value;
                    window.MouseDown(drop, MouseButton.Left);
                    window.MouseMove(next);
                    window.MouseUp(next, MouseButton.Left);
                    await Render();
                    Assert.False(states[^1].ChromeVisible);
                }

                await Drag(false, 5);
                Assert.Equal("中文长按只选", states[^1].SelectedText);
                await Drag(true, 3);
                Assert.Equal("按只选", states[^1].SelectedText);
                await Drag(true, 1);
                Assert.Equal("文长按只选", states[^1].SelectedText);
                await Drag(false, 0);
                Assert.Equal("文", states[^1].SelectedText);
                await Drag(false, 4);
                await Drag(true, 6);
                Assert.Equal("只", states[^1].SelectedText);
                reader.NativeAdjustSelection(true, -1);
                reader.NativeAdjustSelection(false, 1);
                Assert.Equal("按只选", states[^1].SelectedText);
                Assert.Equal(offset + 3, (int)typeof(NativeReaderHost)
                    .GetField("_selectionStart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!);
                Assert.Equal(offset + 6, (int)typeof(NativeReaderHost)
                    .GetField("_selectionEnd", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!);

                var second = bodyText.IndexOf('清');
                await Drag(false, second + 1 - offset);
                Assert.Equal(bodyText[(offset + 3)..(second + 2)], states[^1].SelectedText);
                var interior = layout.GetCharRect(page, offset + 8)!.Value;
                var tap = host.TranslatePoint(new Point(interior.MidX, interior.MidY), window)!.Value;
                window.MouseDown(tap, MouseButton.Left);
                window.MouseUp(tap, MouseButton.Left);
                await Render();
                Assert.Equal(bodyText[(offset + 3)..(second + 2)], states[^1].SelectedText);

                Assert.Equal(0x111111, states[^1].SelectionBounds!.InkRGB);
                var editor = (IReaderTouchSelectionHost)host;
                var anchor = offset + 3;
                if (flow == 1)
                {
                    Assert.True(layout.Pages.Count > 2);
                    var nextPage = layout.Pages[1];
                    var endDrop = states[^1].SelectionBounds!.End!.Value;
                    var down = host.TranslatePoint(new(endDrop.X + endDrop.DX, endDrop.Y + endDrop.DY), window)!.Value;
                    var edge = host.TranslatePoint(new(vertical ? 6 : host.Bounds.Width - 6, 260), window)!.Value;
                    window.MouseDown(down, MouseButton.Left);
                    window.MouseMove(edge);
                    window.MouseUp(edge, MouseButton.Left);
                    await Task.Delay(650);
                    await Render();
                    Assert.False(states[^1].SelectionBounds!.Start!.Value.Offscreen);
                    var settled = states[^1].SelectionBounds!.End!.Value;
                    down = host.TranslatePoint(new(settled.X + settled.DX, settled.Y + settled.DY), window)!.Value;
                    window.MouseDown(down, MouseButton.Left);
                    window.MouseMove(host.TranslatePoint(new(host.Bounds.Width / 2, 260), window)!.Value);
                    window.MouseMove(edge);
                    await Task.Delay(1350);
                    await Render();
                    window.MouseUp(edge, MouseButton.Left);
                    await Render();
                    // One dwell must never select the rest of the new page
                    // or immediately advance again while the finger is still.
                    var selectedEnd = anchor + states[^1].SelectedText!.Length;
                    Assert.InRange(selectedEnd, nextPage.TextStartOffset + 1, nextPage.TextStartOffset + 3);
                    Assert.Equal(bodyText[anchor..selectedEnd], states[^1].SelectedText);
                    Assert.True(states[^1].SelectionBounds!.Start!.Value.Offscreen);
                    Assert.False(states[^1].SelectionBounds!.End!.Value.Offscreen);
                    Assert.False(states[^1].SelectionBounds!.BlocksMarkup);
                    reader.NativeAdjustSelection(false, 1);
                    Assert.Equal(bodyText[anchor..(selectedEnd + 1)], states[^1].SelectedText);
                    Assert.True(editor.TurnSelection(false, -1));
                    Assert.False(editor.TouchHandles()!.Value.Start.Offscreen);
                    Assert.False(editor.TurnSelection(true, -1));
                    Assert.True(editor.TurnSelection(false, 1));
                    var middle = nextPage.TextStartOffset + 12;
                    var middleRect = layout.GetCharRect(1, middle)!.Value;
                    Assert.True(host.SelectWordAt(middleRect.MidX, middleRect.MidY));
                    Assert.True(editor.TurnSelection(true, -1));
                    Assert.True(editor.TouchHandles()!.Value.End.Offscreen);
                    Assert.Equal(middle + 1, (int)typeof(NativeReaderHost)
                        .GetField("_selectionEnd", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!);
                }
                else
                {
                    Assert.True(editor.TurnSelection(false, 1));
                    Assert.Equal(anchor, (int)typeof(NativeReaderHost)
                        .GetField("_selectionStart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!);
                }

                // A tap outside the selection dismisses it and must not turn
                // the page or open the reader chrome.
                window.MouseDown(new Point(4, 4), MouseButton.Left);
                window.MouseUp(new Point(4, 4), MouseButton.Left);
                await Render();
                Assert.Null(states[^1].SelectedText);
                Assert.False(states[^1].ChromeVisible);
                return true;
            }
            finally
            {
                reader.NativeStateChanged -= states.Add;
                host.WebMessageReceived -= handler;
                window.Close();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }, CancellationToken.None);

    [Theory]
    [InlineData(ReaderTheme.Classic, 0x111111, 0x000000)]
    [InlineData(ReaderTheme.Green, 0x29382D, 0x110C13)]
    [InlineData(ReaderTheme.Beige, 0x303030, 0x0B0D13)]
    [InlineData(ReaderTheme.Ink, 0xDEDEDE, 0xF1F1F1)]
    public Task HandlesMatchTheRenderedSelection(ReaderTheme theme, int prose, int pdf) =>
        session.Session.Dispatch(() =>
        {
            using var textHost = new NativeReaderHost();
            using var pdfHost = new NativePdfReaderHost(new SelectionPdf());
            textHost.SetAppearance(new() { Theme = theme });
            pdfHost.SetAppearance(new() { Theme = theme });
            Assert.Equal(prose, ((IReaderTouchSelectionHost)textHost).SelectionInkRGB);
            Assert.Equal(pdf, ((IReaderTouchSelectionHost)pdfHost).SelectionInkRGB);
        }, CancellationToken.None);

    [Theory]
    [InlineData("e\u0301")]
    [InlineData("📚")]
    [InlineData("👨‍👩‍👧‍👦")]
    public void HandlesStayOnWholeTextElements(string cluster)
    {
        var text = "前" + cluster + "后";
        var last = text.Length - 1;
        Assert.Equal((0, last), SelectionCharacters.Adjust(text, 0, 1, false, 2, 0));
        Assert.Equal((1, text.Length), SelectionCharacters.Adjust(text, last, text.Length, true, 2, 0));
        Assert.Equal((1, last), SelectionCharacters.Adjust(text, 1, last, false, 0, 0));
        Assert.Equal((1, last), SelectionCharacters.Adjust(text, 1, last, true, text.Length, 0));
        Assert.Equal((1, last), SelectionCharacters.Adjust(text, 0, last, true, null, 1));
    }

    [Fact]
    public Task PdfHandlesUsePageTransformAndPreserveTheOppositeGlyph() =>
        session.Session.Dispatch<bool>(async () =>
        {
            using var host = new NativePdfReaderHost(new SelectionPdf());
            var editor = (IReaderTouchSelectionHost)host;
            var window = new Window { Width = 390, Height = 844, Content = host };
            try
            {
                window.Show();
                await Render();
                Assert.True(await host.NavigateAsync(new Uri(Path.GetFullPath("selection.pdf"))), host.LastError);
                for (var rotation = 0; rotation < 4; rotation++)
                {
                    var target = host.GetRangeBounds(1, 2).Single().Center;
                    Assert.True(host.SelectWordAt(target.X, target.Y));
                    Assert.Equal("乙", host.GetSelectedTextForCopy());
                    var handles = editor.TouchHandles()!.Value;
                    Assert.Equal(rotation % 2 == 1, handles.Start.DX != 0);
                    Assert.True(editor.SelectionContains(target));
                    Assert.True(editor.MoveHandle(false, null, 1));
                    Assert.Equal("乙丙", host.GetSelectedTextForCopy());
                    Assert.True(editor.MoveHandle(true, null, -1));
                    Assert.Equal("甲乙丙", host.GetSelectedTextForCopy());
                    Assert.True(editor.MoveHandle(true, host.GetRangeBounds(3, 4).Single().Center, 0));
                    Assert.Equal("丙", host.GetSelectedTextForCopy());
                    await host.RotateClockwiseAsync();
                    Assert.Null(editor.TouchHandles());
                }
                host.SelectRange(1, 2);
                Assert.Equal(0, editor.SelectionInkRGB);
                await editor.PrepareTurnAsync(1);
                Assert.True(editor.TurnSelection(false, 1));
                Assert.Equal("乙丙丁\n春", host.GetSelectedTextForCopy());
                Assert.False(editor.BlocksMarkup);
                var parts = host.GetSelectionParts();
                Assert.Equal(new[] { "乙丙丁", "春" }, parts.Select(x => x.Text));
                var batch = PdfMarkup.Split(new ReaderAnnotation { Note = "two pages", Color = "#00FF00" }, parts);
                Assert.Equal(new[] { "pdf:page:1", "pdf:page:2" }, batch.Select(a => a.ChapterPath));
                Assert.Equal((1, 4), (batch[0].StartOffset, batch[0].EndOffset));
                Assert.Equal((0, 1), (batch[1].StartOffset, batch[1].EndOffset));
                Assert.Equal("two pages", batch[0].Note);
                Assert.Empty(batch[1].Note);
                Assert.All(batch, part => Assert.Equal("#00FF00", part.Color));
                Assert.True(editor.TouchHandles()!.Value.Start.Offscreen);
                Assert.True(editor.MoveHandle(false, null, 1));
                Assert.Equal("乙丙丁\n春夏", host.GetSelectedTextForCopy());
                await editor.PrepareTurnAsync(1);
                Assert.True(editor.TurnSelection(false, 1));
                Assert.Equal("乙丙丁\n春夏秋冬\n东", host.GetSelectedTextForCopy());
                Assert.False(editor.TurnSelection(false, 1));
                await editor.PrepareTurnAsync(-1);
                Assert.True(editor.TurnSelection(false, -1));
                Assert.Equal("乙丙丁\n春夏秋冬", host.GetSelectedTextForCopy());
                host.ClearSelection();
                Assert.False(editor.BlocksMarkup);
                host.SelectRange(1, 2);
                await editor.PrepareTurnAsync(-1);
                Assert.True(editor.TurnSelection(true, -1));
                Assert.Equal("丁\n春夏", host.GetSelectedTextForCopy());
                Assert.True(editor.MoveHandle(true, null, -1));
                Assert.Equal("丙丁\n春夏", host.GetSelectedTextForCopy());
                Assert.True(editor.TouchHandles()!.Value.End.Offscreen);
                await editor.PrepareTurnAsync(1);
                Assert.True(editor.TurnSelection(true, 1));
                Assert.False(editor.BlocksMarkup);
                Assert.Equal("春夏", host.GetSelectedTextForCopy());
                return true;
            }
            finally { window.Close(); }
        }, CancellationToken.None);

    [Fact]
    public Task PdfPanningStillPicksNotesAndLinksButDraggingDoesNot() => session.Session.Dispatch<bool>(async () =>
    {
        using var host = new NativePdfReaderHost(new SelectionPdf());
        var window = new Window { Width = 390, Height = 620, Content = host };
        try
        {
            window.Show();
            await Render();
            Assert.True(await host.NavigateAsync(new Uri(Path.GetFullPath("selection.pdf"))));
            await host.SetDisplayModeAsync(PdfReaderDisplayMode.Continuous);
            await host.SetFitModeAsync(PdfReaderFitMode.Width);
            await host.SetZoomAsync(2);
            host.SetHandToolMode(true);
            var note = new ReaderAnnotation { ChapterPath = "pdf:page:1", StartOffset = 2, EndOffset = 3 };
            host.SetAnnotations([note]);
            await Render();
            var messages = new List<string>();
            host.WebMessageReceived += (_, args) => messages.Add(args.Body!);
            var target = host.TranslatePoint(host.GetRangeBounds(2, 3).Single().Center, window)!.Value;
            window.MouseDown(target, MouseButton.Left);
            window.MouseUp(target, MouseButton.Left);
            Assert.Contains(messages, m => m.Contains(note.Id.ToString()));
            var link = host.TranslatePoint(host.GetRangeBounds(3, 4).Single().Center, window)!.Value;
            window.MouseDown(link, MouseButton.Left);
            window.MouseUp(link, MouseButton.Left);
            Assert.Contains(messages, m => m.Contains("pdfLink"));
            messages.Clear();
            var moved = target + new Vector(0, -55);
            window.MouseDown(target, MouseButton.Left);
            window.MouseMove(moved);
            window.MouseUp(moved, MouseButton.Left);
            Assert.DoesNotContain(messages, m => m.Contains(note.Id.ToString()) || m.Contains("pdfLink"));
            host.SetPageNumberOffset(10);
            var state = host.CaptureViewState();
            var top = host.PageBounds.Top;
            host.ScrollBy(70);
            await host.RestoreMobilePositionAsync(state);
            Assert.Equal(top, host.PageBounds.Top, 1);
            Assert.Equal("11", host.GetPageLabel(1));
            return true;
        }
        finally { window.Close(); }
    }, CancellationToken.None);

    [Fact]
    public Task PdfSpreadSupportsCrossPageDragAndHistory() => session.Session.Dispatch<bool>(async () =>
    {
        using var host = new NativePdfReaderHost(new SelectionPdf());
        var window = new Window { Width = 1000, Height = 600, Content = host };
        try
        {
            window.Show();
            await Render();
            var source = new Uri(Path.GetFullPath("selection.pdf"));
            Assert.True(await host.NavigateAsync(source));
            await host.SetDisplayModeAsync(PdfReaderDisplayMode.TwoPage);
            await host.SetFitModeAsync(PdfReaderFitMode.Page);
            await Render();
            var a = host.GetRangeBounds(1, 1, 2).Single();
            var b = host.GetRangeBounds(2, 1, 2).Single();
            var first = host.TranslatePoint(new Point(a.Left + 1, a.Center.Y), window)!.Value;
            var last = host.TranslatePoint(new Point(b.Right - 1, b.Center.Y), window)!.Value;
            window.MouseDown(first, MouseButton.Left);
            window.MouseMove(last);
            window.MouseUp(last, MouseButton.Left);
            Assert.Equal(new[] { "乙丙丁", "春夏" }, host.GetSelectionParts().Select(x => x.Text));
            Assert.Equal(3, host.GetAdjacentPage(1));
            Assert.True(await host.NavigateAsync(new Uri(source.AbsoluteUri + "#page=3")));
            Assert.Empty(host.GetSelectionParts());
            Assert.True(await host.NavigateMobileHistoryAsync(-1, CancellationToken.None));
            Assert.Equal(1, host.PageNumber);
            Assert.True(await host.NavigateMobileHistoryAsync(1, CancellationToken.None));
            Assert.Equal(3, host.PageNumber);
            return true;
        }
        finally { window.Close(); }
    }, CancellationToken.None);

    [Fact]
    public Task PdfNativePageNotesSpreadTurnsAndFailedEditsUseTheLiveReader() => session.Session.Dispatch<bool>(async () =>
    {
        var root = Directory.CreateTempSubdirectory("libzora-pdf-reader-").FullName;
        var paths = new AppPaths(root);
        var services = new MobileServices(paths, new TestProtector(), new BookMetadataService(),
            new UnavailableBookFormatConverter(), new NoFileImportSource());
        using var modules = MobileComposition.Create(services);
        await modules.Library.Books.InitializeAsync();
        await modules.Reader.Data.InitializeAsync();
        var preferences = new MobilePreferencesStore(paths);
        preferences.Update(p => p with { PdfDisplayMode = 2, ReaderPageAnimation = MobilePageAnimation.None });
        var shell = new MobileShell(modules, services, preferences);
        var book = new Book { Id = Guid.NewGuid(), Title = "PDF" };
        var file = new BookFile { BookId = book.Id, Id = Guid.NewGuid(), Format = "pdf", RelativePath = "test.pdf" };
        var reader = new ReaderPage(book, modules, shell);
        reader.UseNativeFrontend();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string name, object value) => typeof(ReaderPage).GetField(name, flags)!.SetValue(reader, value);
        using var host = new NativePdfReaderHost(new SelectionPdf()) { Focusable = false };
        Set("_started", true);
        Set("_bookFile", file);
        Set("_readerHost", host);
        Set("_isPdf", true);
        Set("_pdfPageCount", 3);
        reader.FindControl<ContentControl>("ReaderHostSlot")!.Content = host;
        var handler = typeof(ReaderPage).GetMethod("OnReaderWebMessage", flags)!
            .CreateDelegate<EventHandler<ReaderWebMessageReceivedEventArgs>>(reader);
        host.WebMessageReceived += handler;
        var window = new Window { Width = 1000, Height = 600, Content = reader };
        try
        {
            window.Show();
            await Render();
            Assert.True(await host.NavigateAsync(new Uri(modules.Library.Books.GetAbsoluteFilePath(file))));
            await host.SetDisplayModeAsync(PdfReaderDisplayMode.TwoPage);
            await host.SetFitModeAsync(PdfReaderFitMode.Page);
            Set("_ready", true);
            await reader.TurnAsync(1);
            Assert.Equal(3, reader.GetNativeState().PdfPage);
            await reader.NativePdfHistoryAsync(-1);
            Assert.Equal(1, reader.GetNativeState().PdfPage);
            await reader.NativeCalibratePdfAsync(11);
            Assert.Equal("12", reader.NativePdfLabel(2));
            NativeReaderDialog? dialog = null;
            reader.NativeDialogRequested += value => dialog = value;
            reader.NativePlacePageNote(true);
            var point = host.TranslatePoint(host.GetPageBounds(2).Center, window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal("pageNote", dialog?.Kind);
            var id = dialog!.AnnotationId!.Value;
            await reader.NativeSavePageNoteAsync(id, "remember", "#FFD54F");
            await reader.NativeRefreshAnnotationsAsync();
            var item = Assert.Single(reader.NativePageNotes());
            Assert.Equal(2, item.Page);
            Assert.Equal("12", item.Label);
            var saved = Assert.Single(await modules.Reader.Data.GetAnnotationsAsync(file.Id));
            Assert.True(ReaderPdfPointAnchor.TryParse(saved.Fragment, out var x, out var y));
            Assert.InRange(x, .49, .51);
            Assert.InRange(y, .49, .51);
            await reader.NativeJumpPdfPageAsync(3);
            await reader.NativeJumpPageNoteAsync(id);
            Assert.Equal(2, host.PageNumber);
            Assert.Equal(id, host.SelectedAnnotationId);
            await reader.PauseAsync();
            var progress = await modules.Reader.Data.GetProgressAsync(file.Id);
            Assert.Equal(host.CaptureViewState(), progress!.Fragment);
            using (var barrier = await MobileDataCoordinator.BeginRestoreAsync())
            {
                Assert.NotNull(barrier);
                await Assert.ThrowsAsync<InvalidOperationException>(() => reader.NativeEditAnnotationAsync(id, "unsaved"));
                Assert.Equal("remember", Assert.Single(reader.NativePageNotes()).Note);
            }
            return true;
        }
        finally
        {
            Set("_ready", false);
            host.WebMessageReceived -= handler;
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }, CancellationToken.None);

    private sealed class SelectionPdf : IPdfDocumentFactory, IPdfDocument
    {
        public IPdfDocument Open(string path) => this;
        public int PageCount => 3;
        public PdfDocumentInfo ReadInfo(CancellationToken cancellationToken = default) => new(PageCount, "", "", []);
        public string ReadPageText(int pageNumber, CancellationToken cancellationToken = default) =>
            pageNumber switch { 1 => "甲乙丙丁", 2 => "春夏秋冬", _ => "东西南北" };
        public PdfPageContent ReadPage(int pageNumber, CancellationToken cancellationToken = default) =>
            new(400, 400, ReadPageText(pageNumber), Enumerable.Range(0, 4)
                .Select(i => new PdfTextGlyph(i, 1, new(0.2 + i * 0.06, 0.4, 0.06, 0.06))).ToArray())
            { Links = [new PdfPageLink(new(0.38, 0.4, 0.06, 0.06), PageNumber: 2)] };
        public PdfRenderedPage RenderPage(int pageNumber, int maxWidth = 1600, int maxHeight = 2000,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PdfRasterRegion RenderRegion(int pageNumber, int pagePixelWidth, int pagePixelHeight, int left, int top,
            int width, int height, CancellationToken cancellationToken = default, int rotation = 0) =>
            new(pageNumber, pagePixelWidth, pagePixelHeight, left, top, width, height, new byte[width * height * 4], rotation);
        public void Dispose() { }
    }

    private static async Task Render()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private sealed class TestProtector : ISecretProtector
    {
        public byte[] Protect(byte[] value) => value.ToArray();
        public byte[] Unprotect(byte[] value) => value.ToArray();
    }
}
