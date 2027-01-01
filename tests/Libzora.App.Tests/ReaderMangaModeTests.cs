using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed class MangaProgressTests
{
    [Theory]
    [InlineData(1, false, 1, 0)]
    [InlineData(2, false, 1, 0.5)]
    [InlineData(3.1, false, 1, 1)]
    [InlineData(3.9, false, 3, 0)]
    [InlineData(5, false, 4, 0)]
    [InlineData(6, false, 4, 1)]
    [InlineData(2.5, true, 1, 0.5)]
    [InlineData(4, true, 3, 0)]
    [InlineData(4.5, true, 3, 0.5)]
    [InlineData(7, true, 4, 1)]
    public void MapsSheetsAndContinuousProgressSkippingAuxiliarySpineEntries(
        double value, bool webtoon, int chapter, double expectedRatio)
    {
        var target = MainWindow.MapMangaProgress([0, 3, 0, 1, 2, 0], value, webtoon);
        Assert.Equal(chapter, target.Chapter);
        Assert.Equal(expectedRatio, target.Ratio, 6);
    }
}

[Collection("Settings UI")]
[Trait("Category", "Slow")]
public sealed class ReaderMangaModeTests(SettingsUiSession session)
{
    [Fact]
    public Task AutoDetectsComicEpubPersistsPerBookAndPreservesProseLayout() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Path.Combine(scope.Paths.Data, "manga-detect-book");
        Directory.CreateDirectory(root);
        var img1 = CreateSolidPng(Path.Combine(root, "p1.png"), 400, 600, SKColors.Crimson);
        var img2 = CreateSolidPng(Path.Combine(root, "p2.png"), 400, 600, SKColors.RoyalBlue);
        var ch1 = Path.Combine(root, "page1.xhtml");
        var ch2 = Path.Combine(root, "page2.xhtml");
        await File.WriteAllTextAsync(Path.Combine(root, "content.opf"),
            "<package><metadata><meta property=\"rendition:layout\">pre-paginated</meta></metadata><spine page-progression-direction=\"rtl\"/></package>");
        await File.WriteAllTextAsync(ch1, "<html><body><p><img src='p1.png'/></p></body></html>");
        await File.WriteAllTextAsync(ch2, "<html><body><p><img src='p2.png'/></p></body></html>");

        var mangaDoc = new EpubReaderDocument(root, [ch1, ch2], [], []);
        var mangaFile = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub", RelativePath = "manga.epub" };
        var mangaBook = new Book { Id = mangaFile.BookId, Title = "漫画测试", Files = [mangaFile] };
        using var mangaCard = new BookCardViewModel(mangaBook, scope.Paths.Data);

        scope.Set("_readerDocument", mangaDoc);
        scope.Set("_readerBookCard", mangaCard);
        scope.Set("_readerBookFile", mangaFile);
        var settings = scope.Field<AppSettings>("_appSettings");
        scope.Set("_appSettings", settings with
        {
            DefaultReaderLayout = settings.DefaultReaderLayout with { TypographyMode = ReaderTypographyMode.Original }
        });
        await scope.Call<Task>("InitializeReaderInteractionAsync", mangaDoc, CancellationToken.None);
        // Give the real settings popup a visible, measured placement target.
        scope.Get<Control>("LibraryRoot").IsVisible = false;
        scope.Get<Control>("ReaderRoot").IsVisible = true;
        scope.Call("ApplyReaderPanelLayout");
        await Render();
        Assert.Equal(ReaderTypographyMode.Smart, scope.Field<ReaderLayoutSettings>("_readerLayout").TypographyMode);

        Assert.True(scope.Property<bool>("IsReaderMangaMode"));
        Assert.True(scope.Property<bool>("IsReaderRightToLeftPaging"));
        Assert.Equal(0, scope.Field<ReaderLayoutSettings>("_readerLayout").BodyPadding);
        Assert.True(scope.Field<ReaderLayoutSettings>("_readerLayout").MangaMode);
        Assert.Equal(new Thickness(0), scope.Get<Control>("ReaderWebViewHost").Margin);
        Assert.False(scope.Get<Control>("ReaderWebViewBottomCover").IsVisible);

        scope.Call("ReaderLayoutSettingsButton_Click", null, new RoutedEventArgs());
        await Render();
        Assert.True(scope.Get<Control>("ReaderMangaSection").IsVisible);
        Assert.True(scope.Get<ToggleSwitch>("ReaderMangaModeCheck").IsChecked);
        Assert.True(scope.Get<Control>("ReaderMangaOptionsPanel").IsVisible);
        Assert.False(scope.Get<Control>("ReaderTextLayoutPanel").IsVisible);
        Assert.True(scope.Get<RadioButton>("ReaderMangaRtlOption").IsChecked);

        scope.Get<RadioButton>("ReaderMangaTwoPageOption").IsChecked = true;
        Assert.True(scope.Get<Control>("ReaderMangaSpreadOptions").IsVisible);
        scope.Get<ToggleSwitch>("ReaderMangaCoverAloneCheck").IsChecked = true;
        scope.Get<ToggleSwitch>("ReaderMangaSmartSpreadCheck").IsChecked = false;
        scope.Get<ToggleSwitch>("ReaderMangaSpreadOffsetCheck").IsChecked = true;
        scope.Get<RadioButton>("ReaderMangaFitWidthOption").IsChecked = true;
        await Render();
        Assert.True(scope.Get<Control>("ReaderMangaSection").Bounds.Width > 0);
        scope.Get<Control>("ReaderMangaFitWidthOption").BringIntoView();
        await ReaderTests.Render();
        ReaderSettingsPanelTests.Capture(scope, "manga-spreads");
        scope.Get<RadioButton>("ReaderMangaWebtoonOption").IsChecked = true;
        Assert.True(scope.Get<Control>("ReaderMangaWebtoonPanel").IsVisible);
        Assert.False(scope.Get<Control>("ReaderMangaSpreadPanel").IsVisible);
        Assert.False(scope.Field<ReaderLayoutSettings>("_readerLayout").TwoPageMode);
        Assert.True(scope.Field<MangaBookSettings>("_readerMangaSettings").TwoPageSpread);
        scope.Get<Slider>("ReaderMangaImageGapSlider").Value = 12;
        scope.Get<Slider>("ReaderMangaAutoScrollSpeedSlider").Value = 80;
        scope.Get<Slider>("ReaderMangaSharpnessSlider").Value = 21;
        scope.Get<Slider>("ReaderMangaContrastSlider").Value = 110;
        await Until(() => scope.Field<ReaderLayoutSettings>("_readerLayout").MangaContrast == 110);
        await Render();
        scope.Get<Slider>("ReaderMangaSharpnessSlider").BringIntoView();
        await ReaderTests.Render();
        ReaderSettingsPanelTests.Capture(scope, "manga-webtoon");
        scope.Get<RadioButton>("ReaderMangaLtrOption").IsChecked = true;
        var mangaLayout = scope.Field<ReaderLayoutSettings>("_readerLayout");
        Assert.True(mangaLayout.TwoPageMode);
        Assert.True(mangaLayout.MangaCoverAlone);
        Assert.False(mangaLayout.MangaSmartSpread);
        Assert.True(mangaLayout.MangaSpreadOffset);
        Assert.Equal(1, mangaLayout.MangaFitMode);
        Assert.Equal(12, mangaLayout.MangaImageGap);
        Assert.Equal(80, mangaLayout.MangaAutoScrollSpeed);
        Assert.Equal(21, mangaLayout.MangaSharpness);
        Assert.Equal(110, mangaLayout.MangaContrast);

        // Toggle pure black background on and verify pure black #000000 canvas.
        scope.Get<ToggleSwitch>("ReaderMangaBlackBgCheck").IsChecked = true;
        await Until(() => ((ISolidColorBrush)scope.Window.Resources["ReaderPageBrush"]!).Color == Colors.Black);
        await Render();
        Assert.True(scope.Property<bool>("IsReaderMangaBlackCanvas"));
        Assert.Equal(Colors.Black, ((ISolidColorBrush)scope.Window.Resources["ReaderPageBrush"]!).Color);

        // Toggle manga mode off: prose typography controls return with default BodyPadding intact.
        scope.Get<ToggleSwitch>("ReaderMangaModeCheck").IsChecked = false;
        await Until(() => scope.Get<Control>("ReaderTextLayoutPanel").IsVisible);
        await Render();
        Assert.Equal(ReaderTypographyMode.Original, scope.Field<ReaderLayoutSettings>("_readerLayout").TypographyMode);
        Assert.True(scope.Get<RadioButton>("ReaderTypographyOriginalOption").IsChecked);
        Assert.False(scope.Property<bool>("IsReaderMangaMode"));
        Assert.True(scope.Get<Control>("ReaderTextLayoutPanel").IsVisible);
        Assert.False(scope.Get<Control>("ReaderMangaOptionsPanel").IsVisible);
        Assert.Equal(ReaderLayoutDefaults.DefaultBodyPadding, scope.Field<ReaderLayoutSettings>("_readerLayout").BodyPadding);
        Assert.Equal(ReaderTheme.Classic, scope.Property<ReaderAppearanceSettings>("CurrentReaderAppearance").Theme);

        // Persisted per-book decision (disabled) stays remembered, while a novel has no manga entry.
        var saveGate = scope.Field<SemaphoreSlim>("_appSettingsSaveGate");
        await saveGate.WaitAsync();
        saveGate.Release();
        var stored = await new AppSettingsStore(scope.Paths).LoadAsync();
        Assert.True(stored.TryGetMangaSettings(mangaFile.Id, out var savedManga));
        Assert.False(savedManga.Enabled);
        Assert.True(savedManga.TwoPageSpread);
        Assert.Equal(1, savedManga.FitMode);
        Assert.Equal(12, savedManga.ImageGap);
        Assert.Equal(80, savedManga.AutoScrollSpeed);
        Assert.Equal(110, savedManga.Contrast);
        Assert.Equal(21, savedManga.Sharpness);

        scope.Get<Popup>("ReaderLayoutSettingsPopup").IsOpen = false;
        await ReaderTests.Render();
        _ = img1;
        _ = img2;
    });

    [Fact]
    public Task RtlTwoPageSpreadPaintsEarlierPageOnRightAndHandlesZoomPanAndFlowMenu() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Path.Combine(scope.Paths.Data, "manga-spread-book");
        Directory.CreateDirectory(root);
        CreateSolidPng(Path.Combine(root, "p1.png"), 400, 600, SKColors.Red);
        CreateSolidPng(Path.Combine(root, "p2.png"), 400, 600, SKColors.Blue);
        var chapter = Path.Combine(root, "chapter.xhtml");
        await File.WriteAllTextAsync(chapter,
            "<html><body><p><img src='p1.png'/></p><p><img src='p2.png'/></p></body></html>");

        var doc = new EpubReaderDocument(root, [chapter], [], []);
        var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub", RelativePath = "spread.epub" };
        var book = new Book { Id = file.BookId, Title = "双页漫画", Files = [file] };
        using var card = new BookCardViewModel(book, scope.Paths.Data);

        scope.Set("_readerDocument", doc);
        scope.Set("_readerBookCard", card);
        scope.Set("_readerBookFile", file);
        await scope.Call<Task>("InitializeReaderInteractionAsync", doc, CancellationToken.None);
        scope.Get<Control>("LibraryRoot").IsVisible = false;
        scope.Get<Control>("ReaderRoot").IsVisible = true;
        scope.Call("ApplyReaderPanelLayout");
        await (Task)scope.Call("EnsureReaderHostsAsync")!;
        await Render();

        var host = Assert.IsType<NativeReaderHost>(scope.Field<IReaderHost?>("_readerActiveHost"));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.NavigationCompleted += (_, args) => { if (args.IsSuccess) ready.TrySetResult(); };
        host.Navigate(new Uri(chapter), scope.Field<ReaderLayoutSettings>("_readerLayout"), false);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Render();

        // Enable Manga Mode + Two-Page RTL Spread.
        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", new MangaBookSettings
        {
            Enabled = true,
            Direction = MangaReadingDirection.RightToLeft,
            TwoPageSpread = true
        }, true);
        await Render();

        Assert.Equal(2, host.PageCount);
        Assert.True(scope.Get<MenuItem>("ReaderTwoPageModeItem").IsChecked);
        Assert.Equal("−", scope.Get<Button>("ReaderZoomOutButton").Content);
        Assert.Equal("+", scope.Get<Button>("ReaderZoomInButton").Content);
        Assert.Equal("100%", scope.Get<TextBlock>("ReaderZoomText").Text);

        // In RTL two-page spread, page 0 (Red) is on the right half and page 1 (Blue) is on the left half.
        await Until(() => host.IsMangaImageWarm(Path.Combine(root, "p1.png"))
            && host.IsMangaImageWarm(Path.Combine(root, "p2.png")));
        await Render();
        using (var snap = SKBitmap.Decode(await host.CaptureVisiblePageAsync(CancellationToken.None)))
        {
            Assert.NotNull(snap);
            var leftPixel = snap!.GetPixel(snap.Width / 4, snap.Height / 2);
            var rightPixel = snap.GetPixel(snap.Width * 3 / 4, snap.Height / 2);
            Assert.True(leftPixel.Blue > leftPixel.Red, $"Expected Blue on left half, got {leftPixel}");
            Assert.True(rightPixel.Red > rightPixel.Blue, $"Expected Red on right half, got {rightPixel}");
        }

        // Double-click zooms in-place to 200% instead of opening modal lightbox; Escape resets to 100%.
        var center = host.TranslatePoint(new Point(host.Bounds.Width / 2, host.Bounds.Height / 2), scope.Window)!.Value;
        scope.Window.MouseDown(center, MouseButton.Left);
        scope.Window.MouseUp(center, MouseButton.Left);
        scope.Window.MouseDown(center, MouseButton.Left);
        scope.Window.MouseUp(center, MouseButton.Left);
        await Render();

        Assert.False(scope.Get<Control>("ReaderImageZoomOverlay").IsVisible);
        Assert.Equal(2.0, host.MangaZoom, 2);
        Assert.Equal("200%", scope.Get<TextBlock>("ReaderZoomText").Text);

        // Toolbar + zooms to 225% and Escape resets back to 100%.
        scope.Get<Button>("ReaderZoomInButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Render();
        Assert.Equal(2.25, host.MangaZoom, 2);
        Assert.Equal("225%", scope.Get<TextBlock>("ReaderZoomText").Text);
        Assert.Equal(2.25, scope.Field<ReaderLayoutSettings>("_readerLayout").MangaZoom, 2);
        Assert.True(scope.Field<AppSettings>("_appSettings").TryGetMangaSettings(file.Id, out var zoomed));
        Assert.Equal(2.25, zoomed.Zoom, 2);

        scope.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Render();
        Assert.Equal(1.0, host.MangaZoom, 2);
        Assert.Equal("100%", scope.Get<TextBlock>("ReaderZoomText").Text);

        // Switch via toolbar flow menu to Webtoon vertical scroll.
        scope.Call("ReaderFlowModeItem_Click", scope.Get<MenuItem>("ReaderScrollModeItem"), new RoutedEventArgs());
        // The async menu handler persists the choice before configuring the host.
        await Until(() => !host.IsPaginated && scope.Field<SemaphoreSlim>("_readerLayoutGate").CurrentCount == 1);
        await Render();
        Assert.True(scope.Property<bool>("IsReaderMangaVerticalScroll"));
        Assert.Equal(0, scope.Field<ReaderLayoutSettings>("_readerLayout").FlowMode);
        Assert.False(host.IsPaginated);
        Assert.True(scope.Field<MangaBookSettings>("_readerMangaSettings").TwoPageSpread);
        scope.Call("ReaderLayoutSettingsButton_Click", null, new RoutedEventArgs());
        await Render();
        var play = scope.Get<Button>("ReaderMangaAutoScrollButton");
        Assert.True(play.IsVisible);
        Assert.True(scope.Get<Control>("ReaderMangaWebtoonPanel").IsVisible);
        host.SetMangaZoom(2);
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, host.MangaZoom, 2);
        Assert.True(host.IsMangaAutoScrolling);
        Assert.True(host.IsAutoScrolling);
        Assert.True(scope.Get<Control>("ReaderMangaPauseIcon").IsVisible);
        Assert.False(scope.Get<Popup>("ReaderLayoutSettingsPopup").IsOpen);
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(host.IsMangaAutoScrolling);
        Assert.False(host.IsAutoScrolling);
        Assert.True(scope.Get<Control>("ReaderMangaPlayIcon").IsVisible);

        scope.Call("ReleaseReaderHosts");
    });

    [Fact]
    public Task ProseAutoScrollSwitchesToScrollModeSavesSpeedAndStopsOnManualInput() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Path.Combine(scope.Paths.Data, "prose-autoscroll-book");
        Directory.CreateDirectory(root);
        var paragraphs = string.Concat(Enumerable.Range(1, 60).Select(i => $"<p>第 {i} 段正文内容，用于验证桌面端正文自动滚动功能是否平滑前进并在手动输入后停止。</p>"));
        var chapter = Path.Combine(root, "ch1.xhtml");
        await File.WriteAllTextAsync(chapter, $"<html><body>{paragraphs}</body></html>");

        var doc = new EpubReaderDocument(root, [chapter], [], []);
        var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub", RelativePath = "novel.epub" };
        var book = new Book { Id = file.BookId, Title = "正文自动滚动测试", Files = [file] };
        using var card = new BookCardViewModel(book, scope.Paths.Data);

        scope.Set("_readerDocument", doc);
        scope.Set("_readerBookCard", card);
        scope.Set("_readerBookFile", file);
        await scope.Call<Task>("InitializeReaderInteractionAsync", doc, CancellationToken.None);
        scope.Get<Control>("LibraryRoot").IsVisible = false;
        scope.Get<Control>("ReaderRoot").IsVisible = true;
        scope.Call("ApplyReaderPanelLayout");
        await (Task)scope.Call("EnsureReaderHostsAsync")!;
        await Render();

        var host = Assert.IsType<NativeReaderHost>(scope.Field<IReaderHost?>("_readerActiveHost"));
        await scope.Call<Task>("NavigateReaderHostAndWaitAsync", host, new Uri(chapter), CancellationToken.None, false);
        await Render();

        scope.Call("ReaderLayoutSettingsButton_Click", null, new RoutedEventArgs());
        await Render();
        var speed = scope.Get<Slider>("ReaderProseAutoScrollSpeedSlider");
        speed.Value = 95;
        await Until(() => scope.Field<ReaderLayoutSettings>("_readerBaseLayout").AutoScrollSpeed == 95);

        var start = scope.Get<Button>("ReaderProseAutoScrollButton");
        Assert.True(start.IsEffectivelyVisible);
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => host.IsAutoScrolling && !host.IsPaginated);
        Assert.False(host.IsMangaAutoScrolling);
        Assert.Equal(0, scope.Field<ReaderLayoutSettings>("_readerLayout").FlowMode);
        Assert.Equal(95, scope.Field<ReaderLayoutSettings>("_readerLayout").AutoScrollSpeed);
        Assert.False(scope.Get<Popup>("ReaderLayoutSettingsPopup").IsOpen);
        await Until(() => host.GetScrollState().Position > 2);

        host.ScrollByPixel(10);
        Assert.False(host.IsAutoScrolling);
        scope.Call("ReleaseReaderHosts");
    });

    [Fact]
    public Task MangaScrubPreviewsWithoutTurningUntilReleaseAndDiscardsClosedRequests() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Path.Combine(scope.Paths.Data, "manga-scrub");
        Directory.CreateDirectory(root);
        CreateSolidPng(Path.Combine(root, "first.png"), 300, 480, SKColors.Red);
        CreateSolidPng(Path.Combine(root, "last.png"), 300, 480, SKColors.Blue);
        var chapter = Path.Combine(root, "comic.xhtml");
        await File.WriteAllTextAsync(chapter,
            "<html><body><p><img src='first.png'/></p><p><img src='last.png'/></p></body></html>");
        var doc = new EpubReaderDocument(root, [chapter], [], []);
        scope.Set("_readerDocument", doc);
        await scope.Call<Task>("InitializeReaderInteractionAsync", doc, CancellationToken.None);
        scope.Get<Control>("LibraryRoot").IsVisible = false;
        scope.Get<Control>("ReaderRoot").IsVisible = true;
        scope.Call("ApplyReaderPanelLayout");
        await scope.Call<Task>("EnsureReaderHostsAsync");
        await Render();
        var host = Assert.IsType<NativeReaderHost>(scope.Property<IReaderHost?>("CurrentReaderHost"));
        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", new MangaBookSettings { Enabled = true }, false);
        await scope.Call<Task>("NavigateReaderHostAndWaitAsync", host, new Uri(chapter), CancellationToken.None, false);
        scope.Call("UpdateReaderToolbar");
        await Render();
        var slider = scope.Get<Slider>("ReaderProgressSlider");
        Assert.Equal(2, slider.Maximum);
        var thumb = scope.Call<Thumb>("GetReaderProgressThumb");
        var point = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), scope.Window)!.Value;
        var end = slider.TranslatePoint(new Point(slider.Bounds.Width - 1, slider.Bounds.Height / 2), scope.Window)!.Value;
        var image = scope.Get<Image>("ReaderMangaPreviewImage");
        scope.Window.MouseDown(point, MouseButton.Left);
        try
        {
            scope.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            await Until(() => slider.Value > 1.5 && image.Source is not null);
            Assert.True(scope.Get<Popup>("ReaderChapterPreviewPopup").IsOpen);
            Assert.Equal(0, host.CurrentPage);
        }
        finally { scope.Window.MouseUp(end, MouseButton.Left); }
        await Until(() => host.CurrentPage == 1);
        scope.Call("UpdateReaderSliderPreview", thumb);
        scope.Call("CloseReaderSliderPreview");
        await Render();
        Assert.Null(image.Source);
        Assert.False(image.IsVisible);
        scope.Call("ReleaseReaderHosts");
    });

    [Fact]
    public Task SinglePagePerChapterMangaPairsCompanionSpreadAndStepsByTwo() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Path.Combine(scope.Paths.Data, "manga-single-page-chapters");
        Directory.CreateDirectory(root);
        var colors = new[] { SKColors.Red, SKColors.Blue, SKColors.Green, SKColors.Gold };
        var chapters = new string[colors.Length];
        for (var i = 0; i < colors.Length; i++)
        {
            CreateSolidPng(Path.Combine(root, $"p{i + 1}.png"), 400, 600, colors[i]);
            var chapterPath = Path.Combine(root, $"page{i + 1}.xhtml");
            await File.WriteAllTextAsync(chapterPath, $"<html><body><p><img src='p{i + 1}.png'/></p></body></html>");
            chapters[i] = chapterPath;
        }

        var doc = new EpubReaderDocument(root, chapters, [], []);
        var file = new BookFile { Id = Guid.NewGuid(), BookId = Guid.NewGuid(), Format = "epub", RelativePath = "single-page-manga.epub" };
        var book = new Book { Id = file.BookId, Title = "分章漫画双页", Files = [file] };
        using var card = new BookCardViewModel(book, scope.Paths.Data);

        scope.Set("_readerDocument", doc);
        scope.Set("_readerBookCard", card);
        scope.Set("_readerBookFile", file);
        scope.Set("_readerChapterIndex", 0);
        await scope.Call<Task>("InitializeReaderInteractionAsync", doc, CancellationToken.None);
        scope.Get<Control>("LibraryRoot").IsVisible = false;
        scope.Get<Control>("ReaderRoot").IsVisible = true;
        scope.Call("ApplyReaderPanelLayout");
        await (Task)scope.Call("EnsureReaderHostsAsync")!;
        await Render();

        var activeHost = Assert.IsType<NativeReaderHost>(scope.Field<IReaderHost?>("_readerActiveHost"));
        await scope.Call<Task>("NavigateReaderHostAndWaitAsync", activeHost, new Uri(chapters[0]), CancellationToken.None, false);
        await Render();

        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", new MangaBookSettings
        {
            Enabled = true,
            Direction = MangaReadingDirection.RightToLeft,
            TwoPageSpread = true
        }, true);
        await Render();

        Assert.True(activeHost.IsShowingCompanionSpread);
        await Until(() => activeHost.IsMangaImageWarm(Path.Combine(root, "p1.png"))
            && activeHost.IsMangaImageWarm(Path.Combine(root, "p2.png")));
        await Render();
        using (var snap = SKBitmap.Decode(await activeHost.CaptureVisiblePageAsync(CancellationToken.None)))
        {
            Assert.NotNull(snap);
            var leftPixel = snap!.GetPixel(snap.Width / 4, snap.Height / 2);
            var rightPixel = snap.GetPixel(snap.Width * 3 / 4, snap.Height / 2);
            Assert.True(leftPixel.Blue > 200 && leftPixel.Red < 50, $"Expected Blue companion page on left half, got {leftPixel}");
            Assert.True(rightPixel.Red > 200 && rightPixel.Blue < 50, $"Expected Red primary page on right half, got {rightPixel}");
        }

        await scope.Call<Task>("TurnReaderPageCoreAsync", 1, false);
        await Render();
        Assert.Equal(2, scope.Field<int>("_readerChapterIndex"));
        var secondHost = Assert.IsType<NativeReaderHost>(scope.Property<IReaderHost?>("CurrentReaderHost"));
        Assert.True(secondHost.IsShowingCompanionSpread);
        await Until(() => secondHost.IsMangaImageWarm(Path.Combine(root, "p3.png"))
            && secondHost.IsMangaImageWarm(Path.Combine(root, "p4.png")));
        await Render();
        using (var snap = SKBitmap.Decode(await secondHost.CaptureVisiblePageAsync(CancellationToken.None)))
        {
            Assert.NotNull(snap);
            var leftPixel = snap!.GetPixel(snap.Width / 4, snap.Height / 2);
            var rightPixel = snap.GetPixel(snap.Width * 3 / 4, snap.Height / 2);
            Assert.True(leftPixel.Red > 200 && leftPixel.Green > 150 && leftPixel.Blue < 50, $"Expected Gold page 4 on left half, got {leftPixel}");
            Assert.True(rightPixel.Green > 100 && rightPixel.Red < 50 && rightPixel.Blue < 50, $"Expected Green page 3 on right half, got {rightPixel}");
        }

        await scope.Call<Task>("TurnReaderPageCoreAsync", -1, false);
        await Render();
        Assert.Equal(0, scope.Field<int>("_readerChapterIndex"));

        // Clicking the left third in RTL manga turns forward immediately without
        // waiting for the double-click timer, and rapid clicks keep turning
        // instead of locking into 200% zoom.
        var preloadSlot = scope.Get<ContentControl>("ReaderPreloadHostSlot");
        Assert.True(preloadSlot.IsVisible);
        Assert.Equal(0, preloadSlot.Opacity);
        Assert.False(preloadSlot.IsHitTestVisible);

        var leftPoint = secondHost.TranslatePoint(new Point(40, secondHost.Bounds.Height / 2), scope.Window)!.Value;
        scope.Window.MouseDown(leftPoint, MouseButton.Left);
        scope.Window.MouseUp(leftPoint, MouseButton.Left);
        await Until(() => scope.Field<int>("_readerChapterIndex") == 2);
        var turnedHost = Assert.IsType<NativeReaderHost>(scope.Property<IReaderHost?>("CurrentReaderHost"));
        Assert.Equal(1.0, turnedHost.MangaZoom, 2);

        // Even a double-click in the outer third stays at 100% zoom and keeps turning.
        var rightPoint = turnedHost.TranslatePoint(new Point(turnedHost.Bounds.Width - 40, turnedHost.Bounds.Height / 2), scope.Window)!.Value;
        scope.Window.MouseDown(rightPoint, MouseButton.Left);
        scope.Window.MouseUp(rightPoint, MouseButton.Left);
        scope.Window.MouseDown(rightPoint, MouseButton.Left);
        scope.Window.MouseUp(rightPoint, MouseButton.Left);
        await Until(() => scope.Field<int>("_readerChapterIndex") == 0);
        var backHost = Assert.IsType<NativeReaderHost>(scope.Property<IReaderHost?>("CurrentReaderHost"));
        Assert.Equal(1.0, backHost.MangaZoom, 2);

        // Switching to a solitary cover shifts the rest of the book. The
        // final unpaired sheet must turn back to the pair, not its last half.
        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", new MangaBookSettings
        {
            Enabled = true, Direction = MangaReadingDirection.LeftToRight,
            TwoPageSpread = true, CoverAlone = true
        }, true);
        await Render();
        Assert.False(backHost.IsShowingCompanionSpread);
        await scope.Call<Task>("TurnReaderPageCoreAsync", 1, false);
        await Render();
        Assert.Equal(1, scope.Field<int>("_readerChapterIndex"));
        var shifted = Assert.IsType<NativeReaderHost>(scope.Property<IReaderHost?>("CurrentReaderHost"));
        Assert.True(shifted.IsShowingCompanionSpread);
        await Until(() => shifted.IsMangaImageWarm(Path.Combine(root, "p2.png"))
            && shifted.IsMangaImageWarm(Path.Combine(root, "p3.png")));
        await Render();
        using (var snap = SKBitmap.Decode(await shifted.CaptureVisiblePageAsync(CancellationToken.None)))
        {
            Assert.NotNull(snap);
            var left = snap.GetPixel(snap.Width / 4, snap.Height / 2);
            var right = snap.GetPixel(snap.Width * 3 / 4, snap.Height / 2);
            Assert.True(left.Blue > 200 && left.Red < 50);
            Assert.True(right.Green > 100 && right.Blue < 50);
        }
        await scope.Call<Task>("TurnReaderPageCoreAsync", 1, false);
        Assert.Equal(3, scope.Field<int>("_readerChapterIndex"));
        await scope.Call<Task>("TurnReaderPageCoreAsync", -1, false);
        Assert.Equal(1, scope.Field<int>("_readerChapterIndex"));

        scope.Call("ReleaseReaderHosts");
    });

    [Fact]
    public Task WebtoonPositionSurvivesPagingResizeAndReopeningWithRepeatedImages() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.Paths.Data, "manga-progress")).FullName;
        CreateSolidPng(Path.Combine(root, "panel.png"), 390, 1560, SKColors.Blue);
        var chapter = Path.Combine(root, "chapter.xhtml");
        await File.WriteAllTextAsync(chapter,
            "<html><body><div><img src='panel.png'/></div><div><img src='panel.png'/></div></body></html>");
        var strip = new ReaderLayoutSettings(FlowMode: 0) { MangaMode = true };
        var paged = strip with { FlowMode = 1 };
        async Task Open(NativeReaderHost reader, int width, int height)
        {
            reader.Measure(new Size(width, height));
            reader.Arrange(new Rect(0, 0, width, height));
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            reader.NavigationCompleted += (_, args) => ready.TrySetResult(args.IsSuccess);
            reader.Navigate(new Uri(chapter), strip, false);
            Assert.True(await ready.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        }

        using var host = new NativeReaderHost();
        await Open(host, 390, 844);
        Assert.False(host.SeamlessWebtoonChapters);
        host.ScrollByPixel(280);
        var first = Assert.IsType<ReaderContentPosition>(host.CaptureContentPosition());
        host.SeekToPixelScroll(0);
        await host.Configure(strip, 280, null, true, false, first);
        Assert.Equal(280, host.GetScrollState().Position, 3);
        host.SeekToPixelScroll(1020);
        var middle = Assert.IsType<ReaderContentPosition>(host.CaptureContentPosition());
        Assert.Equal(0, middle.ImageIndex);
        Assert.Equal(1020d / 1560, middle.ImageFraction!.Value, 6);
        Assert.False(host.IsContentPositionVisible(first));
        await host.Configure(paged, 0, null, false, false);
        Assert.Equal(2, host.PageCount);
        Assert.Equal(0, host.CurrentPage);
        Assert.Equal(middle.ImageFraction, host.CaptureContentPosition()!.ImageFraction);
        await host.Configure(strip, 0, null, false, false);
        Assert.Equal(1020, host.GetScrollState().Position, 3);

        // The second occurrence starts inside the same tile as the first image's tail.
        host.SeekToPixelScroll(1638);
        var second = Assert.IsType<ReaderContentPosition>(host.CaptureContentPosition());
        Assert.Equal(1, second.ImageIndex);
        Assert.Equal(0.05, second.ImageFraction!.Value, 6);
        var before = host.RelayoutTask;
        host.Measure(new Size(780, 422));
        host.Arrange(new Rect(0, 0, 780, 422));
        await Until(() => !ReferenceEquals(before, host.RelayoutTask));
        await host.RelayoutTask;
        Assert.Equal(3276, host.GetScrollState().Position, 2);
        Assert.True(host.IsContentPositionVisible(second));

        using var reopened = new NativeReaderHost();
        await Open(reopened, 585, 600);
        await reopened.Configure(strip, 1638, null, true, false, second);
        Assert.Equal(2457, reopened.GetScrollState().Position, 2);
        await reopened.Configure(paged, 0, null, false, false);
        Assert.Equal(1, reopened.CurrentPage);
        // A v1 slice ordinal still resolves on the original viewport, then upgrades.
        using var legacy = new NativeReaderHost();
        await Open(legacy, 390, 844);
        Assert.True(legacy.RestoreContentPosition(middle with { ImageIndex = 1, ImageFraction = null }));
        Assert.Equal(1020, legacy.GetScrollState().Position, 3);
        await legacy.Configure(paged, 0, null, false, false);
        Assert.Equal(0, legacy.CurrentPage);
    });

    [Fact]
    public Task DesktopWebtoonReusesTilesAndCarriesBothDirectionsAcrossReadingChapters() => Run(async () =>
    {
        await using var scope = await ReaderTestWindow.Create();
        var root = Directory.CreateDirectory(Path.Combine(scope.Paths.Data, "webtoon-runway")).FullName;
        var chapters = new List<string>();
        foreach (var color in new[] { SKColors.Red, SKColors.Green, SKColors.Blue, SKColors.Gold })
        {
            var name = $"panel{chapters.Count}";
            CreateSolidPng(Path.Combine(root, name + ".png"), 400, 800, color);
            chapters.Add(Path.Combine(root, name + ".xhtml"));
            await File.WriteAllTextAsync(chapters[^1], $"<html><body><img src='{name}.png'/></body></html>");
        }
        var doc = new EpubReaderDocument(root, chapters, [], []) { AuxiliaryChapters = [chapters[1]] };
        scope.Set("_readerDocument", doc);
        scope.Set("_readerChapterIndex", 0);
        await scope.Call<Task>("InitializeReaderInteractionAsync", doc, CancellationToken.None);
        scope.Get<Control>("LibraryRoot").IsVisible = false;
        scope.Get<Control>("ReaderRoot").IsVisible = true;
        scope.Call("ApplyReaderPanelLayout");
        await scope.Call<Task>("EnsureReaderHostsAsync");
        await Render();
        var host = Assert.IsType<NativeReaderHost>(scope.Property<IReaderHost?>("CurrentReaderHost"));
        var strip = new MangaBookSettings { Enabled = true, Direction = MangaReadingDirection.VerticalScroll };
        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", strip, false);
        Assert.True(await scope.Call<Task<bool>>("NavigateReaderHostAndWaitAsync", host, new Uri(chapters[0]),
            CancellationToken.None, false));
        await Render();
        Assert.True(host.SeamlessWebtoonChapters);
        Assert.True(host.UseCachedScrollRendering);
        object? Field(string name) => typeof(NativeReaderHost).GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host);
        void Draw()
        {
            using var target = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(1, 1), new Vector(96, 96));
            using var context = target.CreateDrawingContext();
            host.Render(context);
        }
        await Until(() => host.IsMangaImageWarm(Path.Combine(root, "panel0.png")));
        Draw();
        var cache = Assert.IsType<NativeReaderScrollTileCache>(Field("_scrollTiles"));
        var hits = cache.HitCount;
        host.ScrollByPixel(8);
        Draw();
        Assert.True(cache.HitCount > hits);
        Assert.InRange(cache.Snapshot.Bytes, 1, 32L * 1024 * 1024);
        var next = Field("_scrollNextChapterLayout");
        Assert.NotNull(next);
        var state = host.GetScrollState();
        var seam = state.ScrollHeight - state.ClientHeight;
        host.SeekToPixelScroll(seam - state.ClientHeight / 2);
        await Until(() => host.IsMangaImageWarm(Path.Combine(root, "panel2.png")));
        using (var image = SKBitmap.Decode(await host.CaptureVisiblePageAsync(CancellationToken.None)))
        {
            Assert.NotNull(image);
            var top = image.GetPixel(image.Width / 2, image.Height / 4);
            var bottom = image.GetPixel(image.Width / 2, image.Height * 3 / 4);
            Assert.True(top.Red > top.Blue && bottom.Blue > bottom.Red);
        }
        bool Settled(int index) => scope.Field<int>("_readerChapterIndex") == index
            && !scope.Field<bool>("_readerScrollPollRunning") && !host.IsNavigationPending;
        host.ScrollByPixel(state.ClientHeight / 2 + 31.5);
        await Until(() => Settled(2));
        Assert.Same(host, scope.Property<IReaderHost?>("CurrentReaderHost"));
        Assert.Same(next, Field("_layout"));
        Assert.Equal(31.5, host.GetScrollState().Position, 2);
        host.ScrollByPixel(-52);
        await Until(() => Settled(0));
        Assert.Equal(seam - 20.5, host.GetScrollState().Position, 2);

        // A second wheel event can reverse before the asynchronous load commits.
        host.ScrollByPixel(25);
        host.ScrollByPixel(-40);
        await Until(() => Settled(0));
        Assert.Equal(seam - 35.5, host.GetScrollState().Position, 2);
        Assert.NotNull(host.CaptureContentPosition());
        host.ScrollByPixel(seam + 55.5);
        await Until(() => Settled(3));
        Assert.Equal(20, host.GetScrollState().Position, 2);

        host.SetPowerSavingMode(true);
        await scope.Call<Task>("ConfigureReaderHostAsync", host, CancellationToken.None);
        Assert.False(host.UseCachedScrollRendering);
        Assert.False(host.SeamlessWebtoonChapters);
        Assert.Null(Field("_scrollTiles"));
        host.SetPowerSavingMode(false);
        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", strip with { Direction = MangaReadingDirection.RightToLeft }, false);
        Assert.True(host.IsPaginated);
        Assert.False(host.UseCachedScrollRendering);
        await scope.Call<Task>("ApplyReaderMangaSettingsChangeAsync", strip with { Enabled = false }, false);
        Assert.False(host.SeamlessWebtoonChapters);
        Assert.False(host.UseCachedScrollRendering);
        scope.Call("ReleaseReaderHosts");
    });

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static string CreateSolidPng(string path, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    // Select the async overload, not Dispatch<Task>(Func<Task>), which can
    // reset the dispatcher while the popup and its save are still running.
    private Task Run(Func<Task> action) => session.Session.Dispatch<bool>(async () =>
    {
        // Resolve the bundled faces before the cold headless window measures its first
        // bold label. Otherwise a font failure is masked by dispatcher teardown.
        var family = new Avalonia.Media.FontFamily(Libzora.App.BundledUiFontFamilyName);
        foreach (var weight in new[] { Avalonia.Media.FontWeight.Normal, Avalonia.Media.FontWeight.Bold })
            Assert.True(Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(
                new Avalonia.Media.Typeface(family, Avalonia.Media.FontStyle.Normal, weight), out _));
        await action();
        return true;
    }, CancellationToken.None);

    private static async Task Render()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
