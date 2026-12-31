using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;
using PaperPath = Avalonia.Controls.Shapes.Path;

namespace Libzora;

public partial class MainWindow
{
    private List<LocalPageTab> _readerPageTabs = [];
    private PageTabVisibility _pageTabVisibility = new();
    private Guid[]? _currentPageTabs;
    private Guid? _pageTabFileId;
    private EpubReaderDocument? _pageTabSpine;
    private DispatcherTimer? _pageTabTimer;
    private bool _pageTabsCollapsed;
    private int _pageTabGutter;
    private bool _jumpingToPageTab;

    private bool SupportsReaderPageTabs => !_readerIsPdf && !IsReaderMangaMode && !IsLinuxReaderTextFallbackActive()
        && _readerBookFile is not null && _readerDocument is not null && CurrentReaderHost is NativeReaderHost;

    private void ResetReaderPageTabs()
    {
        _pageTabTimer?.Stop();
        _pageTabFileId = null;
        _pageTabSpine = null;
        _readerPageTabs = [];
        _currentPageTabs = null;
        _pageTabVisibility = new();
        ReaderPageTabRail.IsVisible = false;
        ReaderPageTabRows.Children.Clear();
        ReaderPageTabRail.Offset = default;
    }

    private async Task UpdateReaderPageTabsAsync(Guid fileId, CancellationToken token,
        Action<List<LocalPageTab>>? change = null, Guid? reveal = null)
    {
        try
        {
            var tabs = await LocalPageTabStore.UpdateAsync(_paths.Root, fileId, change, token);
            if (token.IsCancellationRequested || fileId != _readerBookFile?.Id) return;
            _readerPageTabs = tabs;
            _pageTabFileId = fileId;
            _pageTabSpine = null;
            ReaderPageTabRows.Children.Clear();
            RestartPageTabDelay();
            RefreshReaderPageTabs();
            if (reveal is { } id && ReaderPageTabRail.IsVisible)
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested && fileId == _pageTabFileId)
                        ReaderPageTabRows.Children.OfType<Button>().FirstOrDefault(b => b.Tag is LocalPageTab tab && tab.Id == id)?.BringIntoView();
                }, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested) ReaderStatusText.Text = T("操作失败");
        }
    }

    private void ReaderPageTabMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (_suppressReaderAppearanceChange || sender is not RadioButton { IsChecked: true } button
            || !Enum.TryParse<ReaderPageTabMode>(button.Tag?.ToString(), out var mode)
            || mode == _appSettings.ReaderPageTabs) return;
        _appSettings = _appSettings with { ReaderPageTabs = mode };
        RestartPageTabDelay();
        RefreshReaderPageTabs();
        _readerAppearanceSaveTask = SaveReaderAppearanceAsync(globalOnly: true);
    }

    private void ReaderPageTabRail_Interaction(object? sender, RoutedEventArgs e)
    {
        if (_appSettings.ReaderPageTabs != ReaderPageTabMode.Automatic) return;
        RestartPageTabDelay();
        RefreshReaderPageTabs();
    }

    private void RestartPageTabDelay()
    {
        _pageTabTimer?.Stop();
        _currentPageTabs = null;
        _pageTabsCollapsed = _appSettings.ReaderPageTabs == ReaderPageTabMode.Strips;
        if (_readerPageTabs.Count == 0 || _appSettings.ReaderPageTabs != ReaderPageTabMode.Automatic) return;
        _pageTabTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) =>
        {
            _pageTabTimer?.Stop();
            if (ReaderPageTabRail.IsPointerOver || ReaderPageTabRail.IsKeyboardFocusWithin) return;
            _pageTabsCollapsed = true;
            _currentPageTabs = null;
            RefreshReaderPageTabs();
        });
        _pageTabTimer.Start();
    }

    private void RefreshReaderPageTabs()
    {
        if (ReaderPageTabRail is null) return;
        if (_readerPageTabs.Count == 0 || _pageTabFileId != _readerBookFile?.Id || !SupportsReaderPageTabs
            || _appSettings.ReaderPageTabs == ReaderPageTabMode.Hidden || _readerDocument is not { } document
            || CurrentReaderHost is not NativeReaderHost host)
        {
            ReaderPageTabRail.IsVisible = false;
            return;
        }
        if (!ReferenceEquals(document, _pageTabSpine))
        {
            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < document.Chapters.Count; i++)
                order.TryAdd(Path.GetRelativePath(document.RootPath, document.Chapters[i]).Replace('\\', '/'), i);
            ReaderPageTabRows.Children.Clear();
            foreach (var tab in _readerPageTabs.OrderBy(t => order.GetValueOrDefault(t.ChapterPath, int.MaxValue))
                         .ThenBy(t => t.StartOffset).ThenBy(t => t.EndOffset))
                ReaderPageTabRows.Children.Add(CreateReaderPageTab(tab));
            _pageTabSpine = document;
            _currentPageTabs = null;
        }
        ReaderPageTabRail.IsVisible = true;
        var current = _pageTabVisibility.Current(host, GetReaderChapterPath(host) ?? string.Empty, _readerPageTabs);
        // Stay in the existing type area margin, including during live window resizing.
        // The 2 px gap belongs to ReaderWebViewHost; never change the page layout.
        var gutter = Math.Clamp((int)host.HorizontalPageInset + 2, 26, 46);
        if (ReferenceEquals(current, _currentPageTabs) && gutter == _pageTabGutter) return;
        _pageTabGutter = gutter;
        _currentPageTabs = current;
        foreach (var button in ReaderPageTabRows.Children.OfType<Button>())
            if (button.Tag is LocalPageTab tab && button.Content is PageTabPaper paper)
                paper.SetShape(current.Contains(tab.Id), _pageTabsCollapsed, gutter);
    }

    private Button CreateReaderPageTab(LocalPageTab tab)
    {
        var button = new Button
        {
            Width = 48, Height = 76, MinWidth = 0, Padding = default, Tag = tab,
            Content = new PageTabPaper(tab), Cursor = new Cursor(StandardCursorType.Hand)
        };
        button.Classes.Add("pageTab");
        AutomationProperties.SetName(button, tab.Title);
        ToolTip.SetTip(button, tab.Title + "\n" + T("单击跳转，右键编辑"));
        button.Click += async (_, _) => await JumpToReaderPageTabAsync(tab);
        button.ContextRequested += async (_, e) =>
        {
            e.Handled = true;
            await EditReaderPageTabAsync(tab, adding: false);
        };
        return button;
    }

    // The caption stays centered on the rectangular part. Neither the pointer nor
    // retraction changes the button's bounds or the scroll position of the rail.
    private sealed class PageTabPaper : Grid
    {
        private readonly PaperPath _paper = new() { Stroke = new SolidColorBrush(0x30000000), StrokeThickness = 1 };
        private readonly TextBlock _caption = new()
        {
            Foreground = new SolidColorBrush(0xFF302923), FontSize = 15, FontWeight = FontWeight.Medium,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };

        public PageTabPaper(LocalPageTab tab)
        {
            Width = 48;
            Height = 76;
            _paper.Fill = new SolidColorBrush(Color.TryParse(tab.Color, out var color) ? color : Colors.LightYellow);
            Children.Add(_paper);
            if (tab.Title.All(char.IsAscii))
            {
                _caption.Text = tab.Title;
                _caption.MaxWidth = 68;
                Children.Add(new LayoutTransformControl
                {
                    Child = _caption, LayoutTransform = new RotateTransform(90)
                });
            }
            else
            {
                var elements = StringInfo.GetTextElementEnumerator(tab.Title);
                var glyphs = new List<string>();
                while (glyphs.Count < 4 && elements.MoveNext())
                    if (!string.IsNullOrWhiteSpace(elements.GetTextElement())) glyphs.Add(elements.GetTextElement());
                _caption.Text = string.Join('\n', glyphs);
                _caption.LineHeight = 17;
                Children.Add(_caption);
            }
        }

        public void SetShape(bool current, bool collapsed, int gutter)
        {
            _caption.IsVisible = !collapsed;
            var head = collapsed ? 9 : 6 + (gutter - 26) * 6 / 20;
            var left = collapsed ? 34 : 48 - Math.Min(34, gutter - head);
            Children[1].Margin = new Thickness(left, 0, 0, 0);
            var tip = current ? left - head : left;
            _paper.Data = Geometry.Parse($"M {left},1 H 48 V 75 H {left} L {tip},38 Z");
        }
    }

    private async Task JumpToReaderPageTabAsync(LocalPageTab tab)
    {
        if (_jumpingToPageTab || !SupportsReaderPageTabs || _readerDocument is not { } document
            || _pageTabFileId != _readerBookFile?.Id || !_readerPageTabs.Contains(tab)) return;
        var token = ReaderToken;
        _jumpingToPageTab = true;
        try
        {
            var anchor = tab.Anchor();
            if (!TryResolveReaderAnnotationTarget(document, anchor, out var index, out _))
                throw new InvalidOperationException();
            if (_readerEpubPreparationSession is { IsComplete: false } session)
                await session.EnsureChapterReadyAsync(index, token);
            var indent = _readerLayout.ParagraphIndent;
            var offset = await Task.Run(() => NativeReaderHost.ResolveChapterQuoteOffset(
                document.Chapters[index], indent, anchor, token), token);
            if (token.IsCancellationRequested || _pageTabFileId != _readerBookFile?.Id || !_readerPageTabs.Contains(tab)) return;
            if (offset is null) throw new InvalidOperationException();
            await NavigateToReaderAnnotationAsync(anchor);
            if (!token.IsCancellationRequested) RefreshReaderPageTabs();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested) ReaderStatusText.Text = T("操作失败");
        }
        finally { _jumpingToPageTab = false; }
    }
}
