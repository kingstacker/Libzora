using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

/// <summary>
/// Minimalist preview and export window for Libzora reading report posters
/// (Brief, Shelf, Annual) with live SkiaSharp rendering, privacy toggles,
/// PNG save/copy, and secondary CSV export.
/// </summary>
internal sealed class ReadingReportWindow : Window
{
    private readonly ReadingDashboard _dashboard;
    private readonly string? _dataRoot;
    private readonly ReadingReportCompanion? _companion;
    private readonly Func<Task<string?>> _exportCsvAsync;
    private readonly DateOnly _today;

    private ReadingReportTemplate _template;
    private ReadingReportPeriod _period;
    private bool _showBooks = true;
    private bool _showListening = true;
    private bool _showWords = true;
    private bool _showAnnotations = true;

    private readonly Image _previewImage;
    private readonly TextBlock _statusText;
    private readonly Button[] _templateButtons;
    private readonly Button[] _periodButtons;
    private readonly CheckBox _showBooksCheck;
    private readonly CheckBox _showListeningCheck;
    private readonly CheckBox _showWordsCheck;
    private readonly CheckBox _showAnnotationsCheck;
    private readonly Button _saveButton;
    private readonly Button _copyButton;
    private readonly Button _csvButton;

    private byte[]? _currentPng;
    private Bitmap? _currentBitmap;
    private int _renderGeneration;
    private bool _busy;

    public ReadingReportWindow(
        ReadingDashboard dashboard,
        ReadingPeriod initialPeriod,
        string? dataRoot,
        ReadingReportCompanion? companion,
        Func<Task<string?>> exportCsvAsync)
    {
        _dashboard = dashboard;
        _dataRoot = dataRoot;
        _companion = companion;
        _exportCsvAsync = exportCsvAsync;
        _today = DateOnly.FromDateTime(DateTime.UtcNow);
        _period = ReadingReportBuilder.FromDashboardPeriod(initialPeriod);
        _template = _period switch
        {
            ReadingReportPeriod.Month => ReadingReportTemplate.Shelf,
            ReadingReportPeriod.Year => ReadingReportTemplate.Annual,
            _ => ReadingReportTemplate.Brief
        };

        Title = UiText.Get("分享阅读报告");
        Width = 880;
        Height = 720;
        MinWidth = 760;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        if (MacTrafficLights.IsSupported)
        {
            WindowDecorations = WindowDecorations.Full;
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = MacTrafficLights.TitleBarHeight;
        }

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
        Closed += (_, _) =>
        {
            ++_renderGeneration;
            _currentPng = null;
            DisposeCurrentBitmap();
        };

        // Preview surface (left)
        _previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var previewBorder = new Border
        {
            Padding = new Thickness(24),
            Background = AppAppearanceResources.GetBrush("SoftHoverBrush"),
            BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
            BorderThickness = new Thickness(1),
            Child = _previewImage
        };

        // Controls sidebar (right)
        _templateButtons =
        [
            CreateSegmentButton(UiText.Get("阅读简报"), ReadingReportTemplate.Brief),
            CreateSegmentButton(UiText.Get("阅读书墙"), ReadingReportTemplate.Shelf),
            CreateSegmentButton(UiText.Get("年度档案"), ReadingReportTemplate.Annual)
        ];

        _periodButtons =
        [
            CreatePeriodButton(UiText.Get("本周"), ReadingReportPeriod.Week),
            CreatePeriodButton(UiText.Get("本月"), ReadingReportPeriod.Month),
            CreatePeriodButton(UiText.Get("今年"), ReadingReportPeriod.Year),
            CreatePeriodButton(UiText.Get("全部"), ReadingReportPeriod.All)
        ];

        _showBooksCheck = CreateOptionCheckBox(UiText.Get("显示书封与书名"), _showBooks, v => _showBooks = v);
        _showListeningCheck = CreateOptionCheckBox(UiText.Get("显示听书数据"), _showListening, v => _showListening = v);
        _showWordsCheck = CreateOptionCheckBox(UiText.Get("显示阅读字数"), _showWords, v => _showWords = v);
        _showAnnotationsCheck = CreateOptionCheckBox(UiText.Get("显示批注数量"), _showAnnotations, v => _showAnnotations = v);

        _saveButton = new Button
        {
            Content = UiText.Get("保存图片"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(14, 9)
        };
        _saveButton.Classes.Add("settingsActionSave");
        _saveButton.Click += OnSaveImageClick;

        _copyButton = new Button
        {
            Content = UiText.Get("复制图片"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(14, 9)
        };
        _copyButton.Classes.Add("quiet");
        _copyButton.Click += OnCopyImageClick;

        _csvButton = new Button
        {
            Content = UiText.Get("导出 CSV"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(14, 8)
        };
        _csvButton.Classes.Add("quiet");
        _csvButton.Click += OnExportCsvClick;

        _statusText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var sidebar = new StackPanel
        {
            Spacing = 18,
            Children =
            {
                BuildSection(UiText.Get("报告样式"), BuildButtonRow(_templateButtons)),
                BuildSection(UiText.Get("统计周期"), BuildButtonRow(_periodButtons)),
                BuildSection(UiText.Get("展示内容"), new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        _showBooksCheck,
                        _showListeningCheck,
                        _showWordsCheck,
                        _showAnnotationsCheck
                    }
                }),
                new StackPanel
                {
                    Spacing = 8,
                    Margin = new Thickness(0, 6, 0, 0),
                    Children =
                    {
                        _saveButton,
                        _copyButton,
                        new Border
                        {
                            Height = 1,
                            Margin = new Thickness(0, 4),
                            Background = AppAppearanceResources.GetBrush("HairlineBrush")
                        },
                        _csvButton,
                        _statusText
                    }
                }
            }
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, MacTrafficLights.IsSupported ? 18 : 0, 0, 14)
        };
        var titleBlock = new TextBlock
        {
            Text = UiText.Get("分享阅读报告"),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var subBlock = new TextBlock
        {
            Text = UiText.Get("1440 × 1920 高清海报"),
            FontSize = 12,
            Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(subBlock, 1);
        header.Children.Add(titleBlock);
        header.Children.Add(subBlock);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,288"),
            ColumnSpacing = 22
        };
        body.Children.Add(previewBorder);
        var sidebarScroll = new ScrollViewer
        {
            Content = sidebar,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetColumn(sidebarScroll, 1);
        body.Children.Add(sidebarScroll);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Margin = new Thickness(24, 18, 24, 22)
        };
        root.Classes.Add("libraryShell");
        root.Children.Add(header);
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        Content = root;

        UpdateSelectionVisuals();
        ScheduleRender();
    }

    private Button CreateSegmentButton(string label, ReadingReportTemplate template) =>
        CreateChoice(label, template, () =>
        {
            if (_template == template) return;
            _template = template;
            if (template == ReadingReportTemplate.Annual && _period is ReadingReportPeriod.Week or ReadingReportPeriod.Month)
                _period = ReadingReportPeriod.Year;
            UpdateSelectionVisuals();
            ScheduleRender();
        });

    private Button CreatePeriodButton(string label, ReadingReportPeriod period) =>
        CreateChoice(label, period, () =>
        {
            if (_period == period) return;
            _period = period;
            UpdateSelectionVisuals();
            ScheduleRender();
        });

    private static Button CreateChoice(string label, object tag, Action select)
    {
        var button = new Button
        {
            Content = label,
            Tag = tag,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(3, 7),
            FontSize = 13
        };
        button.Click += (_, _) => select();
        return button;
    }

    private CheckBox CreateOptionCheckBox(string label, bool initial, Action<bool> setter)
    {
        var box = new CheckBox
        {
            Content = label,
            IsChecked = initial,
            FontSize = 14,
            MinHeight = 30
        };
        box.IsCheckedChanged += (_, _) =>
        {
            setter(box.IsChecked == true);
            ScheduleRender();
        };
        return box;
    }

    private static Control BuildSection(string title, Control content) => new StackPanel
    {
        Spacing = 8,
        Children =
        {
            new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = AppAppearanceResources.GetBrush("InkBrush")
            },
            content
        }
    };

    private static Grid BuildButtonRow(Button[] buttons)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        for (var i = 0; i < buttons.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetColumn(buttons[i], i);
            grid.Children.Add(buttons[i]);
        }
        return grid;
    }

    private void UpdateSelectionVisuals()
    {
        foreach (var btn in _templateButtons)
        {
            var selected = btn.Tag is ReadingReportTemplate t && t == _template;
            btn.Classes.Set("settingsActionSave", selected);
            btn.Classes.Set("quiet", !selected);
        }
        foreach (var btn in _periodButtons)
        {
            var selected = btn.Tag is ReadingReportPeriod p && p == _period;
            btn.Classes.Set("settingsActionSave", selected);
            btn.Classes.Set("quiet", !selected);
        }
    }

    private void ScheduleRender()
    {
        var generation = ++_renderGeneration;
        // A previous image may still contain covers or statistics the user just hid.
        _currentPng = null;
        DisposeCurrentBitmap();
        _statusText.IsVisible = false;
        UpdateActionAvailability();
        var options = new ReadingReportOptions(
            _template,
            _period,
            _showBooks,
            _showListening,
            _showWords,
            _showAnnotations);
        var snapshot = ReadingReportBuilder.Build(_dashboard, options, _today, _companion);
        var dataRoot = _dataRoot;

        _ = Task.Run(() => ReadingReportPosterRenderer.RenderPng(snapshot, dataRoot))
            .ContinueWith(task =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _renderGeneration) return;
                    if (task.IsFaulted)
                    {
                        ShowStatus(UiText.Get("生成报告图片失败。"), isSuccess: false);
                        return;
                    }

                    var png = task.Result;
                    using var stream = new MemoryStream(png, writable: false);
                    _currentBitmap = new Bitmap(stream);
                    _previewImage.Source = _currentBitmap;
                    _currentPng = png;
                    UpdateActionAvailability();
                });
            }, TaskScheduler.Default);
    }

    private async void OnSaveImageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _currentPng is not { Length: > 0 } png) return;
        _busy = true;
        UpdateActionAvailability();
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiText.Get("保存阅读报告图片"),
                SuggestedFileName = SuggestedPngFileName(),
                FileTypeChoices = [new FilePickerFileType("PNG") { Patterns = ["*.png"] }]
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            await File.WriteAllBytesAsync(path, png);
            ShowStatus(UiText.Get("已保存图片到 {0}", path), isSuccess: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowStatus(UiText.Get("保存图片失败：{0}", UiText.Localize(ex.Message)), isSuccess: false);
        }
        finally
        {
            _busy = false;
            UpdateActionAvailability();
        }
    }

    private async void OnCopyImageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _currentPng is not { Length: > 0 } png) return;
        _busy = true;
        UpdateActionAvailability();
        try
        {
            if (Clipboard is not { } clipboard)
            {
                ShowStatus(UiText.Get("剪贴板不可用。"), isSuccess: false);
                return;
            }
            using var stream = new MemoryStream(png, writable: false);
            using var copyBitmap = new Bitmap(stream);
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(DataFormat.Bitmap, copyBitmap));
            await clipboard.SetDataAsync(transfer);
            ShowStatus(UiText.Get("已复制图片到剪贴板，可直接粘贴分享。"), isSuccess: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowStatus(UiText.Get("复制图片失败：{0}", UiText.Localize(ex.Message)), isSuccess: false);
        }
        finally
        {
            _busy = false;
            UpdateActionAvailability();
        }
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        UpdateActionAvailability();
        try
        {
            var path = await _exportCsvAsync();
            if (!string.IsNullOrWhiteSpace(path))
                ShowStatus(UiText.Get("已导出 CSV 到 {0}", path), isSuccess: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowStatus(UiText.Get("导出 CSV 失败：{0}", UiText.Localize(ex.Message)), isSuccess: false);
        }
        finally
        {
            _busy = false;
            UpdateActionAvailability();
        }
    }

    private string SuggestedPngFileName()
    {
        var kind = _template switch
        {
            ReadingReportTemplate.Shelf => UiText.Get("书墙"),
            ReadingReportTemplate.Annual => UiText.Get("年报"),
            _ => UiText.Get("简报")
        };
        return $"Libzora-{kind}-{DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.png";
    }

    private void UpdateActionAvailability()
    {
        _saveButton.IsEnabled = _copyButton.IsEnabled = !_busy && _currentPng is { Length: > 0 };
        _csvButton.IsEnabled = !_busy;
    }

    private void ShowStatus(string message, bool isSuccess)
    {
        _statusText.Text = message;
        _statusText.Foreground = AppAppearanceResources.GetBrush(isSuccess ? "SuccessBrush" : "DangerBrush");
        _statusText.IsVisible = true;
    }

    private void DisposeCurrentBitmap()
    {
        _previewImage.Source = null;
        _currentBitmap?.Dispose();
        _currentBitmap = null;
    }
}
