using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private async void ReaderSelectionPageTabButton_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (string.IsNullOrWhiteSpace(_readerPendingSelection))
        {
            ShowReaderTransientStatus(T("请先在正文中选择一段文字。"));
            return;
        }
        if (!SupportsReaderPageTabs || CurrentReaderHost is not NativeReaderHost { HasExpandedFootnote: false } host
            || GetReaderChapterPath(host) is not { } chapter)
        {
            ShowReaderTransientStatus(T("无法定位"));
            return;
        }
        var quote = _readerPendingSelection.Trim();
        var firstLine = quote.Split(['\r', '\n'], 2)[0].Trim();
        var label = PageTabPaper.LayoutTitle(firstLine.Replace('\t', ' ')).Title;
        var tab = new LocalPageTab(Guid.NewGuid(), label,
            "#FBE6A8", chapter, _readerPendingSelectionStartOffset, _readerPendingSelectionEndOffset,
            quote, _readerPendingSelectionPrefix, _readerPendingSelectionSuffix);
        if (PageTabVisibility.Resolve(host, tab) is null)
        {
            ShowReaderTransientStatus(T("无法定位"));
            return;
        }
        // Consume this selection before opening the modal. Native ClearSelection does not
        // send a bridge event, and a delayed save must never clear the next selection.
        HideReaderSelectionPopup();
        _readerPendingSelection = null;
        _readerPendingSelectionStartOffset = _readerPendingSelectionEndOffset = 0;
        _readerPendingSelectionPrefix = _readerPendingSelectionSuffix = string.Empty;
        await ClearCurrentReaderSelectionAsync(host);
        await EditReaderPageTabAsync(tab, adding: true);
    }

    private async Task EditReaderPageTabAsync(LocalPageTab tab, bool adding)
    {
        if (_readerBookFile is not { } file || !SupportsReaderPageTabs) return;
        var token = ReaderToken;
        var color = tab.Color;
        var title = new TextBox { Text = tab.Title, PlaceholderText = T("页边贴标题") };
        AutomationProperties.SetName(title, T("页边贴标题"));
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
        var remove = new Button { Content = T("删除"), IsVisible = !adding, Foreground = Brushes.IndianRed };
        var cancel = new Button { Content = T("取消"), IsCancel = true };
        var save = new Button { Content = T("保存"), IsDefault = true };
        var hint = new TextBlock { Text = T("中文每列最多 6 字，英文按单词换列，最多 3 列。"), FontSize = 12, Foreground = AppAppearanceResources.GetBrush("MutedInkBrush") };
        actions.Children.Add(remove);
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        var window = new Window
        {
            Title = adding ? T("添加页边贴") : T("编辑页边贴"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 400, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            Background = AppAppearanceResources.GetBrush("PaperBrush"),
            Foreground = AppAppearanceResources.GetBrush("InkBrush"),
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = tab.Quote, TextWrapping = TextWrapping.Wrap, MaxLines = 3,
                        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = AppAppearanceResources.GetBrush("MutedInkBrush") },
                    title, hint, palette, actions
                }
            }
        };
        void Refresh()
        {
            var label = title.Text?.Trim() ?? "";
            save.IsEnabled = LocalPageTab.HasValidLabelContent(label, color)
                && PageTabPaper.LayoutTitle(label).Title == label;
            hint.Opacity = save.IsEnabled ? 0.75 : 1;
            foreach (var swatch in palette.Children.OfType<Button>())
                swatch.Content = string.Equals(swatch.Tag as string, color, StringComparison.OrdinalIgnoreCase) ? "✓" : "";
        }
        foreach (var (hex, name) in new[]
        {
            ("#F8CDBD", T("蜜桃红")), ("#FBE6A8", T("奶油黄")), ("#CCE8C6", T("薄荷绿")), ("#C9DFF3", T("雾蓝色")),
            ("#DFD0F1", T("丁香紫")), ("#F6D5AA", T("杏橙色")), ("#F4CEDC", T("樱花粉")), ("#DDDCD5", T("暖灰色"))
        })
        {
            var swatch = new Button
            {
                Tag = hex, Background = new SolidColorBrush(Color.Parse(hex)), Foreground = Brushes.Black,
                MinWidth = 0, Width = 37, Height = 37, Padding = default, CornerRadius = new CornerRadius(5),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(swatch, name);
            ToolTip.SetTip(swatch, name);
            swatch.Click += (_, _) => { color = hex; Refresh(); };
            palette.Children.Add(swatch);
        }
        title.TextChanged += (_, _) => Refresh();
        Refresh();
        window.Opened += (_, _) => { title.Focus(); title.SelectAll(); };
        remove.Click += (_, _) => window.Close(false);
        cancel.Click += (_, _) => window.Close();
        save.Click += (_, _) => window.Close(true);
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() => { if (window.IsVisible) window.Close(); }));
        var result = await window.ShowDialog<bool?>(this);
        if (result is null || token.IsCancellationRequested || _readerBookFile?.Id != file.Id) return;
        if (!result.Value && (adding || !await ConfirmCoreAsync(T("移除页边贴？"), tab.Title,
                T("确认删除"), token, allowDiagnosticAutoConfirm: false, destructive: true))) return;
        if (token.IsCancellationRequested || _readerBookFile?.Id != file.Id) return;
        var updated = tab with { Title = title.Text!.Trim(), Color = color };
        await UpdateReaderPageTabsAsync(file.Id, token, tabs =>
        {
            if (adding) { tabs.Add(updated); return; }
            var index = tabs.FindIndex(t => t.Id == tab.Id);
            if (index < 0) throw new InvalidOperationException();
            if (result.Value) tabs[index] = tabs[index] with
            {
                Title = updated.Title == tab.Title ? tabs[index].Title : updated.Title,
                Color = updated.Color == tab.Color ? tabs[index].Color : updated.Color
            };
            else tabs.RemoveAt(index);
        }, adding ? tab.Id : null);
    }
}
