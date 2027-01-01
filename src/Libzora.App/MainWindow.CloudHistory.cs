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

        var panel = new StackPanel { Spacing = 14 };
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
            Margin = new Thickness(0, 12, 0, 0),
            IsVisible = false
        };
        var content = new DockPanel { Margin = new Thickness(24) };

        bool busy = false;
        bool restartRequired = false;
        bool restartTriggered = false;
        Button? refreshButton = null;
        void SetMessage(string text)
        {
            message.Text = text;
            message.IsVisible = !string.IsNullOrWhiteSpace(text);
        }
        var scroll = new ScrollViewer { Content = panel };
        void Clear() { panel.Children.Clear(); scroll.Offset = default; }
        async Task Run(Func<Task> action)
        {
            if (busy || restartRequired) return;
            busy = true;
            panel.IsEnabled = false;
            if (refreshButton is not null) refreshButton.IsEnabled = false;
            SetMessage(T("正在处理…"));
            try
            {
                token.ThrowIfCancellationRequested();
                await action();
                SetMessage("");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                SetMessage(UiText.Localize(error.Message));
            }
            finally
            {
                busy = false;
                panel.IsEnabled = true;
                if (refreshButton is not null) refreshButton.IsEnabled = !restartRequired;
            }
        }

        var window = new Window
        {
            Title = T("历史快照"),
            Width = 520,
            Height = 560,
            MinWidth = 390,
            MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = AppAppearanceResources.GetBrush("PaperBrush"),
            Foreground = AppAppearanceResources.GetBrush("InkBrush"),
            Content = content
        };
        void TriggerRestartOnce()
        {
            if (restartTriggered) return;
            restartTriggered = true;
            RestartAfterDataRootMigration();
        }
        window.Closing += (_, args) =>
        {
            if (busy) { args.Cancel = true; return; }
            if (restartRequired) TriggerRestartOnce();
        };
        void ShowRestartRequired()
        {
            restartRequired = true;
            _s3SyncTimer.Stop();
            _s3LocalChangeSyncTimer.Stop();
            CancelQuietly(_appSettingsAutoSaveCancellation);
            if (refreshButton is not null) refreshButton.IsVisible = false;
            Clear();
            SetMessage("");
            panel.Children.Add(new TextBlock
            {
                Text = T("恢复已完成"),
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = T("本机书库已更新，请点击下方按钮重启应用以重新加载。"),
                FontSize = 13,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(CloudHistoryActionButton(T("立即重启"), () =>
            {
                window.Close();
                TriggerRestartOnce();
                return Task.CompletedTask;
            }));
        }

        async Task List()
        {
            var page = await service.CloudVersionsAsync(target, token);
            Clear();
            if (page.NeedsLocalRestore)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("云端已恢复。应用后将替换本机书库，未同步内容将保存在本机加密备份中。"),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    Foreground = AppAppearanceResources.GetBrush("MutedInkBrush")
                });
                panel.Children.Add(CloudHistoryActionButton(
                    T("应用云端版本"),
                    () => Confirm(
                        T("应用云端版本"),
                        T("云端已恢复。应用后将替换本机书库，未同步内容将保存在本机加密备份中。"),
                        T("应用云端版本"),
                        () => Run(() => Restore(page, Guid.Empty, CloudRestoreMode.AdoptLatest)))));
                return;
            }

            panel.Children.Add(CloudHistoryActionButton(
                T("同步并保存快照"),
                () => Run(async () =>
                {
                    if (!await FlushAppSettingsAsync()) return;
                    await service.PinCloudVersionAsync(target, token,
                        result => RefreshAfterS3SyncAsync(result, _lifetimeCancellation.Token));
                    await List();
                })));

            if (page.Items.Length == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = T("暂无历史快照"),
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    Foreground = AppAppearanceResources.GetBrush("MutedInkBrush")
                });
                return;
            }

            var listStack = new StackPanel { Spacing = 0 };
            for (var index = 0; index < page.Items.Length; index++)
            {
                var entry = page.Items[index];
                var dateLabel = $"{entry.CreatedAt.LocalDateTime:g}";
                var kindLabel = entry.Kind switch
                {
                    "manual" => T("手动快照"),
                    "protection" => T("恢复前快照"),
                    _ => T("自动快照")
                };
                var row = CreateCloudHistoryRow(
                    dateLabel,
                    kindLabel,
                    () => Confirm(
                        T("回退到 {0} 的快照？", dateLabel),
                        T("本机和云端书库将回退到此时的状态，系统会保留回退前的快照，回退完成后请点击重启应用。其他设备在下次同步时会收到提示，需在历史快照中应用云端版本。"),
                        T("回退"),
                        () => Run(() => Restore(page, entry.Id, CloudRestoreMode.Replace))));
                listStack.Children.Add(new Border
                {
                    Padding = new Thickness(14, 12),
                    BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
                    BorderThickness = index < page.Items.Length - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                    Child = row
                });
            }
            panel.Children.Add(new Border
            {
                Background = AppAppearanceResources.GetBrush("PaperBrush"),
                BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
                BorderThickness = new Thickness(1),
                Child = listStack
            });
        }

        Task Confirm(string heading, string warning, string confirmText, Func<Task> action)
        {
            Clear();
            panel.Children.Add(new TextBlock
            {
                Text = heading,
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = warning,
                FontSize = 13,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Margin = new Thickness(0, 6, 0, 0)
            };
            actions.Children.Add(CloudHistoryActionButton(T("取消"), () => Run(List)));
            actions.Children.Add(CloudHistoryActionButton(confirmText, action, destructive: true));
            panel.Children.Add(actions);
            return Task.CompletedTask;
        }

        async Task Restore(CloudVersions page, Guid id, CloudRestoreMode mode)
        {
            _backupImportInProgress = true;
            var scratch = Directory.CreateTempSubdirectory("libzora-restore-");
            try
            {
                var archive = Path.Combine(scratch.FullName, "library.libzora");
                await service.PrepareCloudRestoreAsync(target, id, page.Cursor, page.Epoch, mode, null, archive, token);
                await service.ImportPreparedCloudRestoreAsync(_backupService, archive, token);
                ShowRestartRequired();
            }
            catch (AppBackupRollbackException)
            {
                ShowRestartRequired();
            }
            finally
            {
                _backupImportInProgress = false;
                scratch.Delete(true);
            }
        }

        refreshButton = CreateCloudHistoryRefreshButton(() => Run(List));
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        DockPanel.SetDock(refreshButton, Dock.Right);
        header.Children.Add(refreshButton);
        header.Children.Add(new TextBlock
        {
            Text = T("历史快照"),
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(header, Dock.Top);
        content.Children.Add(header);
        DockPanel.SetDock(message, Dock.Bottom);
        content.Children.Add(message);
        content.Children.Add(scroll);

        _backupBusy = true;
        try
        {
            window.Opened += async (_, _) => await Run(List);
            await window.ShowDialog(this);
        }
        finally
        {
            _backupBusy = false;
        }
    }

    internal static DockPanel CreateCloudHistoryRow(string dateLabel, string kindLabel, Func<Task> onRestore)
    {
        var row = new DockPanel();
        var restore = new Button
        {
            Content = T("回退"),
            MinHeight = 32,
            Padding = new Thickness(14, 5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush")
        };
        restore.Classes.Add("quiet");
        AutomationProperties.SetName(restore, T("回退到 {0} 的快照", dateLabel));
        restore.Click += async (_, _) => await onRestore();
        DockPanel.SetDock(restore, Dock.Right);
        row.Children.Add(restore);

        var info = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center
        };
        info.Children.Add(new TextBlock
        {
            Text = dateLabel,
            FontSize = 14,
            Foreground = AppAppearanceResources.GetBrush("InkBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        info.Children.Add(new TextBlock
        {
            Text = kindLabel,
            FontSize = 12,
            Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        row.Children.Add(info);
        return row;
    }

    internal static Button CreateCloudHistoryRefreshButton(Func<Task> onRefresh)
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            Stroke = AppAppearanceResources.GetBrush("InkBrush"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Data = Geometry.Parse("M 21,12 A 9,9 0 1 1 18.36,5.64 L 21,8 M 21,3 V 8 H 16")
        };
        var button = new Button
        {
            Content = icon,
            Width = 34,
            Height = 34,
            MinWidth = 34,
            MinHeight = 34,
            Padding = new Thickness(0),
            BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("quiet");
        ToolTip.SetTip(button, T("刷新"));
        AutomationProperties.SetName(button, T("刷新"));
        button.Click += async (_, _) => await onRefresh();
        return button;
    }

    private static Button CloudHistoryActionButton(string text, Func<Task> action, bool destructive = false)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Left,
            MinHeight = 35,
            Padding = new Thickness(16, 7)
        };
        button.Classes.Add(destructive ? "destructive" : "quiet");
        AutomationProperties.SetName(button, text);
        button.Click += async (_, _) => await action();
        return button;
    }
}
