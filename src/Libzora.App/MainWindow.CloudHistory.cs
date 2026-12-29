using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class MainWindow
{
    private async void CloudHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (_s3SyncService is not S3SyncService service || _backupBusy || _s3SyncBusy || _readingDataResetBusy) return;
        CloseSyncDetailsOverlay();
        if (IsReaderOpenForSync || _bookOpenInProgress > 0 || _readerCloseInProgress != 0)
        {
            await ShowMessageAsync(T("历史快照"), T("请先返回书库"));
            return;
        }
        var token = GetAccountNetworkPermit();
        var target = _s3SyncStoredSettings;
        if (target.Settings.Provider != SyncProvider.OfficialCloud || !target.Settings.Enabled) return;
        var panel = new StackPanel { Spacing = 12 };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = AppAppearanceResources.GetBrush("MutedInkBrush") };
        var content = new DockPanel { Margin = new Thickness(24) };
        var title = new TextBlock { Text = T("历史快照"), FontSize = 22, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0,0,0,16) };
        DockPanel.SetDock(title, Dock.Top); content.Children.Add(title);
        DockPanel.SetDock(message, Dock.Bottom); message.Margin = new Thickness(0,12,0,0); content.Children.Add(message);
        var scroll = new ScrollViewer { Content = panel }; content.Children.Add(scroll);
        var window = new Window { Title = T("历史快照"), Width = 540, Height = 600, MinWidth = 390, MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = AppAppearanceResources.GetBrush("PaperBrush"),
            Foreground = AppAppearanceResources.GetBrush("InkBrush"), Content = content };
        bool busy = false;
        window.Closing += (_, args) => { if (busy) args.Cancel = true; };
        void Clear() { panel.Children.Clear(); scroll.Offset = default; }
        void Label(string text) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        async Task Run(Func<Task> action)
        {
            if (busy) return;
            busy = true; panel.IsEnabled = false; message.Text = T("正在处理…");
            try { token.ThrowIfCancellationRequested(); await action(); message.Text = ""; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                message.Text = UiText.Localize(error.Message);
                if (panel.Children.Count == 0) Add(T("刷新"), List);
            }
            finally { busy = false; panel.IsEnabled = true; }
        }
        void Add(string text, Func<Task> action, bool destructive = false) =>
            panel.Children.Add(CloudHistoryButtonFor(text, () => Run(action), destructive));
        Task Confirm(string warning, string caption, Func<Task> action)
        {
            Clear(); Label(warning); Add(T("取消"), List); Add(caption, action, true);
            return Task.CompletedTask;
        }
        async Task List()
        {
            var page = await service.CloudVersionsAsync(target, token);
            Clear();
            Label(T("历史快照独占空间：{0:N1} MB", page.ExclusiveBytes / 1_000_000d));
            if (page.NeedsLocalRestore)
                Add(T("应用云端版本"), () => Confirm(T("云端已恢复。应用后将替换本机书库，未同步内容将保存在本机加密备份中。"),
                    T("应用云端版本"), () => Restore(page, Guid.Empty, CloudRestoreMode.AdoptLatest)));
            else Add(T("同步并保存快照"), async () =>
            {
                if (!await FlushAppSettingsAsync()) return;
                await service.PinCloudVersionAsync(target, token,
                    result => RefreshAfterS3SyncAsync(result, _lifetimeCancellation.Token));
                await List();
            });
            if (page.Items.Length == 0) Label(T("暂无历史快照"));
            foreach (var entry in page.Items)
            {
                var kind = entry.Kind switch { "manual" => T("手动快照"), "protection" => T("恢复前快照"), _ => T("自动快照") };
                var caption = $"{entry.CreatedAt.LocalDateTime:g}    {kind}";
                Task AskDelete() => Confirm(caption + "\n" + T("删除后无法从此快照恢复。当前书库不受影响。"), T("删除快照"), async () =>
                {
                    await service.DeleteCloudVersionAsync(target, entry.Id, page.Cursor, token);
                    await List();
                });
                async Task Preview()
                {
                    var preview = await service.PreviewCloudVersionAsync(target, entry.Id, token);
                    if (preview.Cursor != page.Cursor || preview.Epoch != page.Epoch) throw new InvalidOperationException(T("请先同步书库，再刷新历史快照。"));
                    Clear(); Add(T("返回"), List); Label(caption);
                    Label(T("共 {0} 本书 · {1} 条标注 · {2} 个书签", preview.Books.Length, preview.Annotations, preview.Bookmarks));
                    Label(T("完整恢复：新增 {0} 本，移除 {1} 本，修改 {2} 本", preview.Added, preview.Removed, preview.Changed));
                    Add(T("合并缺失内容"), () => AskRestore(page, entry.Id, CloudRestoreMode.Merge));
                    Add(T("完整恢复"), () => AskRestore(page, entry.Id, CloudRestoreMode.Replace), true);
                    if (preview.Books.Length > 0)
                    {
                        var books = new ComboBox { ItemsSource = preview.Books.Select(book => book.Title).ToArray(), SelectedIndex = 0,
                            HorizontalAlignment = HorizontalAlignment.Stretch };
                        panel.Children.Add(books);
                        Add(T("合并所选书籍"), () => AskRestore(page, entry.Id, CloudRestoreMode.Selected, preview.Books[books.SelectedIndex]));
                    }
                    Add(T("删除快照"), AskDelete, true);
                }

                panel.Children.Add(CreateCloudHistoryRow(caption,
                    page.NeedsLocalRestore ? null : () => Run(Preview), () => Run(AskDelete)));
            }
            Add(T("刷新"), List);
        }
        Task AskRestore(CloudVersions page, Guid id, CloudRestoreMode mode, CloudVersionBook? book = null) =>
            Confirm((book is null ? "" : book.Title + "\n") + (mode == CloudRestoreMode.Replace
                ? T("将替换本机和云端书库。系统会保留恢复前快照，其他设备需应用云端版本。恢复后将重启应用。")
                : T("仅补回缺失内容，保留当前修改。系统会保留恢复前快照，其他设备需应用云端版本。恢复后将重启应用。")),
                T("确认恢复"), () => Restore(page, id, mode, book?.Id));
        async Task Restore(CloudVersions page, Guid id, CloudRestoreMode mode, Guid? selected = null)
        {
            _backupImportInProgress = true;
            var scratch = Directory.CreateTempSubdirectory("libzora-restore-");
            try
            {
                var archive = Path.Combine(scratch.FullName, "library.libzora");
                await service.PrepareCloudRestoreAsync(target, id, page.Cursor, page.Epoch, mode, selected, archive, token);
                await service.ImportPreparedCloudRestoreAsync(_backupService, archive, token);
                busy = false; window.Close(); RestartAfterDataRootMigration();
            }
            catch (AppBackupRollbackException) { busy = false; window.Close(); RestartAfterDataRootMigration(); }
            finally { _backupImportInProgress = false; scratch.Delete(true); }
        }
        _backupBusy = true;
        try
        {
            window.Opened += async (_, _) => await Run(List);
            await window.ShowDialog(this);
        }
        finally { _backupBusy = false; }
    }

    // Freeing space must not require a converged library or a preview download.
    internal static DockPanel CreateCloudHistoryRow(string caption, Func<Task>? preview, Func<Task> askDelete)
    {
        var row = new DockPanel();
        var delete = CloudHistoryButtonFor(T("删除快照"), askDelete, destructive: true);
        AutomationProperties.SetName(delete, T("删除快照") + " " + caption);
        delete.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(delete, Dock.Right);
        row.Children.Add(delete);
        row.Children.Add(preview is null
            ? new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }
            : CloudHistoryButtonFor(caption, preview));
        return row;
    }

    private static Button CloudHistoryButtonFor(string text, Func<Task> action, bool destructive = false)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 40 };
        AutomationProperties.SetName(button, text);
        if (destructive) button.Foreground = AppAppearanceResources.GetBrush("DangerBrush");
        button.Click += async (_, _) => await action();
        return button;
    }
}
