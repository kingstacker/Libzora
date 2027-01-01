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
    private int _pageTabExtraInset;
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
        SetPageTabInset(0);
    }

    private async Task UpdateReaderPageTabsAsync(Guid fileId, CancellationToken token,
        Action<List<LocalPageTab>>? change = null, Guid? reveal = null)
    {
        try
        {
            if (_readerBookFile is not { } file || file.Id != fileId) return;
            var tabs = await _readerData.UpdatePageTabsAsync(file.BookId, fileId, change, token);
            if (token.IsCancellationRequested || fileId != _readerBookFile?.Id) return;
            if (change is null && _pageTabFileId == fileId && _readerPageTabs.SequenceEqual(tabs)) return;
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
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
            SetPageTabInset(0);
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
        // Size short tabs from the configured gutter, not the extra space reserved for long labels.
        var gutter = Math.Clamp((int)host.HorizontalPageInset + 2, 26, 52);
        if (ReferenceEquals(current, _currentPageTabs) && gutter == _pageTabGutter) return;
        _pageTabGutter = gutter;
        _currentPageTabs = current;
        var required = 0;
        foreach (var button in ReaderPageTabRows.Children.OfType<Button>())
        {
            if (button.Tag is not LocalPageTab tab || button.Content is not PageTabPaper paper) continue;
            paper.SetShape(current.Contains(tab.Id), _pageTabsCollapsed, gutter);
            required = Math.Max(required, paper.ExpandedWidth);
        }
        // Never reflow on hover, automatic collapse or page turns. Reserve only the
        // space missing from the book's minimum margin for the widest title.
        SetPageTabInset(_appSettings.ReaderPageTabs == ReaderPageTabMode.Strips ? 0
            : Math.Max(0, required - (int)_readerLayout.BodyPadding - 2));
    }

    private void SetPageTabInset(int inset)
    {
        if (_pageTabExtraInset == inset) return;
        _pageTabExtraInset = inset;
        UpdateReaderBookmarkCornerSurface();
    }

    private Button CreateReaderPageTab(LocalPageTab tab)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 0, Padding = default, Tag = tab,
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

    // Let the rail measure the widest title. Keep each label and its hit area flush right.
    private sealed class PageTabPaper : Grid
    {
        private readonly PaperPath _paper = new() { Stroke = new SolidColorBrush(0x30000000), StrokeThickness = 1 };
        private const int MaxRows = 6;
        private const int RowHeight = 17;
        private readonly StackPanel _label = new()
        {
            Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false
        };
        private readonly int _labelWidth;
        public int ExpandedWidth => _labelWidth + 6;

        private static TextBlock Caption(string text) => new()
        {
            Text = text, Foreground = new SolidColorBrush(0xFF302923), FontSize = 15,
            FontWeight = FontWeight.Medium, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };

        public PageTabPaper(LocalPageTab tab)
        {
            _paper.Fill = new SolidColorBrush(Color.TryParse(tab.Color, out var color) ? color : Colors.LightYellow);
            Children.Add(_paper);
            Children.Add(_label);
            foreach (var column in LayoutTitle(tab.Title).Columns.AsEnumerable().Reverse())
                _label.Children.Add(column);
            _label.Measure(Size.Infinity);
            Height = Math.Max(76, Math.Ceiling(_label.DesiredSize.Height) + 8);
            _labelWidth = Math.Max(20, (int)Math.Ceiling(_label.DesiredSize.Width) + 3);
        }

        private const int ColumnLength = MaxRows * RowHeight;
        private const int MaxColumns = 3;

        // One Han glyph occupies a cell; a non-Han word occupies its measured advance.
        // Neither the title suggestion nor the renderer splits a word to fill a column.
        private static bool Upright(string element) => char.ConvertToUtf32(element, 0) is
            >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af
            or >= 0x3000 and <= 0x303f or >= 0xff01 and <= 0xff60;

        private static IEnumerable<(string Text, bool Upright, int End)> Units(string text)
        {
            var elements = StringInfo.GetTextElementEnumerator(text);
            var start = -1;
            while (elements.MoveNext())
            {
                var glyph = elements.GetTextElement();
                var index = elements.ElementIndex;
                var upright = Upright(glyph);
                if (!upright && !string.IsNullOrWhiteSpace(glyph))
                {
                    if (start < 0) start = index;
                    continue;
                }
                if (start >= 0) yield return (text[start..index], false, index);
                start = -1;
                if (upright) yield return (glyph, true, index + glyph.Length);
            }
            if (start >= 0) yield return (text[start..], false, text.Length);
        }

        private static Canvas RotatedRun(string text)
        {
            var run = Caption(text);
            run.Measure(Size.Infinity);
            var width = Math.Ceiling(run.DesiredSize.Width) + 2;
            var height = Math.Ceiling(run.DesiredSize.Height) + 2;
            run.Width = width;
            run.Height = height;
            run.RenderTransformOrigin = RelativePoint.Center;
            run.RenderTransform = new RotateTransform(90);
            Canvas.SetLeft(run, (height - width) / 2);
            Canvas.SetTop(run, (width - height) / 2);
            return new Canvas { Width = height, Height = width, Children = { run },
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center };
        }

        public static (List<StackPanel> Columns, string Title) LayoutTitle(string text)
        {
            text = text.Trim();
            var columns = new List<StackPanel>();
            StackPanel? column = null;
            var end = 0;
            var uprightCount = 0;
            var used = 0d;
            var words = "";
            foreach (var unit in Units(text))
            {
                if (unit.Upright && ++uprightCount > LocalPageTab.MaxTitleElements) break;
                var joined = words.Length == 0 ? unit.Text : words + " " + unit.Text;
                Canvas? run = unit.Upright ? null : RotatedRun(joined);
                var previous = words.Length > 0 && run is not null ? column!.Children[^1].Height : 0;
                var advance = run?.Height ?? RowHeight;
                if (column is null || used + advance - previous > ColumnLength)
                {
                    if (columns.Count == MaxColumns) break;
                    column = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
                    columns.Add(column);
                    used = 0;
                    previous = 0;
                    joined = unit.Text;
                    if (!unit.Upright) run = RotatedRun(joined);
                }
                if (run is null)
                {
                    var glyph = Caption(unit.Text);
                    glyph.Width = glyph.Height = glyph.LineHeight = RowHeight;
                    column.Children.Add(glyph);
                    words = "";
                    used += RowHeight;
                }
                else
                {
                    if (previous > 0) column.Children.RemoveAt(column.Children.Count - 1);
                    // A single long word stays intact and scales only when it cannot fit alone.
                    if (run.Height > ColumnLength)
                    {
                        column.Children.Add(new Viewbox { Width = run.Width, Height = ColumnLength,
                            Stretch = Stretch.Uniform, Child = run });
                        used = ColumnLength;
                        words = "";
                    }
                    else
                    {
                        column.Children.Add(run);
                        used += run.Height - previous;
                        words = joined;
                    }
                }
                end = unit.End;
            }
            return (columns, text[..end]);
        }

        public void SetShape(bool current, bool collapsed, int gutter)
        {
            _label.IsVisible = !collapsed;
            var head = collapsed ? 9 : Math.Min(12, 6 + (gutter - 26) * 6 / 20);
            var body = collapsed ? 14 : Math.Max(_labelWidth, Math.Min(34, gutter - head));
            head = Math.Min(head, Math.Max(6, gutter - body));
            Width = Math.Max(48, body + head + 2);
            var left = Width - body;
            _label.Margin = new Thickness(left, 4, 0, 4);
            var tip = current ? left - head : left;
            _paper.Data = Geometry.Parse(FormattableString.Invariant(
                $"M {left},1 H {Width} V {Height - 1} H {left} L {tip},{Height / 2} Z"));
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
