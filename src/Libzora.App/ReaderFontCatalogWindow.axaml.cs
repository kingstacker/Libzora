using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using Libzora.Core;
using static Libzora.Core.UiText;

namespace Libzora;

public partial class ReaderFontCatalogWindow : Window
{
    public required string CurrentFamily { get; set; }
    public required bool BookOnly { get; init; }
    public required CancellationToken NetworkPermit { get; init; }
    public required Func<ReaderFontCatalogEntry, IProgress<double>, CancellationToken, Task> Install { get; init; }
    public required Func<ReaderFontCatalogEntry, Task> Remove { get; init; }
    public required Func<string, Task> Apply { get; init; }

    private readonly CancellationTokenSource _lifetime = new();
    private readonly ReaderFontCatalogRow[] _rows = ReaderFontCatalog.Entries.Select(entry => new ReaderFontCatalogRow(entry)).ToArray();
    private CancellationTokenSource? _download;
    private ReaderFontCatalogRow? _busy;

    public ReaderFontCatalogWindow()
    {
        InitializeComponent();
        FontRows.ItemsSource = _rows;
        Opened += (_, _) =>
        {
            ShowPreview(_rows.FirstOrDefault(row => row.Family == CurrentFamily) ?? _rows[0]);
            ScopeText.Text = BookOnly ? Get("选用的字体仅用于本书。") : Get("选用的字体将设为全局默认正文字体。");
            UpdateRows();
        };
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            foreach (var row in _rows) row.Dispose();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    private void PreviewRow_Entered(object? sender, PointerEventArgs e)
    {
        if (sender is Border { DataContext: ReaderFontCatalogRow row }) ShowPreview(row);
    }

    private void PreviewRow_Focused(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Border { DataContext: ReaderFontCatalogRow row }) ShowPreview(row);
    }

    private void ShowPreview(ReaderFontCatalogRow row)
    {
        PreviewTitle.Text = $"{Get("预览")} · {row.Name}";
        PreviewSample.OpacityMask = row.Preview;
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    private void UpdateRows()
    {
        if (_lifetime.IsCancellationRequested) return;
        foreach (var row in _rows)
            row.Update(CurrentFamily, !NetworkPermit.IsCancellationRequested, _busy is null, _busy == row && _download is not null);
    }

    private async void Action_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ReaderFontCatalogRow row } || !row.CanAct) return;
        if (row.Downloading)
        {
            _download?.Cancel();
            return;
        }
        if (row.Installed)
        {
            await RunLocalAsync(row, delete: false);
            return;
        }

        using var download = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, NetworkPermit);
        _download = download;
        _busy = row;
        row.Error = null;
        row.Progress = 0;
        UpdateRows();
        var progress = new Progress<double>(fraction =>
        {
            if (_download == download && !download.IsCancellationRequested && double.IsFinite(fraction))
                row.Progress = Math.Clamp(fraction, row.Progress, 1);
        });
        try
        {
            await Install(row.Entry, progress, download.Token);
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested) { }
        catch (Exception ex)
        {
            row.Error = LocalError(ex, Get("字体下载失败，请重试。"));
        }
        finally
        {
            _busy = null;
            _download = null;
            UpdateRows();
        }
    }

    private async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ReaderFontCatalogRow { Installed: true, Idle: true } row }) return;
        var confirm = new AccountActionConfirmationWindow(Get("删除本地字体"),
            Get("从此设备删除“{0}”？使用该字体的书籍将改用备用字体。", row.Name));
        if (await confirm.ShowDialog<bool>(this)) await RunLocalAsync(row, delete: true);
    }

    private async Task RunLocalAsync(ReaderFontCatalogRow row, bool delete)
    {
        _busy = row;
        row.Error = null;
        UpdateRows();
        try
        {
            if (delete)
            {
                await Remove(row.Entry);
                if (string.Equals(CurrentFamily, row.Family, StringComparison.OrdinalIgnoreCase))
                    CurrentFamily = ReaderFontDefaults.DefaultFamily;
            }
            else
            {
                await Apply(row.Family);
                if (IsVisible) Close();
            }
        }
        catch (Exception ex)
        {
            row.Error = LocalError(ex, Get("无法更新字体，请重试。"));
        }
        finally
        {
            _busy = null;
            UpdateRows();
        }
    }

    // Only messages in the bundled catalog are safe to display. Transport and
    // filesystem exceptions can include URLs, headers or absolute paths.
    private static string LocalError(Exception error, string fallback) =>
        Application.Current?.TryGetResource(ResourceKey(error.Message), Application.Current.ActualThemeVariant, out var value) == true
        && value is string text ? text : fallback;
}

public sealed class ReaderFontCatalogRow(ReaderFontCatalogEntry entry) : ObservableObject, IDisposable
{
    public ReaderFontCatalogEntry Entry => entry;
    public string Family => ReaderFontDefaults.CatalogFamilyPrefix + entry.Id;
    public string Name => Get(entry.DisplayName);
    public string Detail => $"{Get(entry.Description)}  ·  {(entry.Bytes / 1_000_000d).ToString("0.0", CurrentCulture)} MB  ·  {entry.License}";
    public ImageBrush Preview { get; } = LoadPreview(entry.Id);
    public bool Installed { get; private set; }
    public bool Idle { get; private set; }
    public bool Downloading { get; private set; }
    public bool CanAct { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public string ActionLabel => $"{Action} · {Name}";
    public string DeleteLabel => $"{Get("删除")} · {Name}";
    public string? Error { get; set; }
    public bool HasStatus => !string.IsNullOrEmpty(Status);
    public string? Status => Downloading ? Get("正在下载 {0:0}%", Progress * 100) : Error;
    private double _progress;
    public double Progress
    {
        get => _progress;
        set { if (SetProperty(ref _progress, value)) OnPropertyChanged(nameof(Status)); }
    }

    internal void Update(string family, bool online, bool idle, bool downloading)
    {
        Idle = idle;
        Downloading = downloading;
        Installed = ReaderFontRegistry.IsInstalled(Family);
        var selected = string.Equals(family, Family, StringComparison.OrdinalIgnoreCase);
        CanAct = downloading || idle && (Installed ? !selected : online);
        Action = downloading ? Get("取消") : Installed ? selected ? Get("正在使用") : Get("立即使用")
            : Error is null ? Get("下载") : Get("重试");
        OnPropertyChanged(string.Empty);
    }

    private static ImageBrush LoadPreview(string id)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Libzora.App/Assets/Fonts/catalog/previews/{id}.png"));
        return new ImageBrush(new Bitmap(stream)) { Stretch = Stretch.Uniform, AlignmentX = AlignmentX.Center };
    }

    public void Dispose() => (Preview.Source as Bitmap)?.Dispose();
}
