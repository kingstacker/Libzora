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
        async Task Run(Func<Task> action, string? status = null)
        {
            if (busy || restartRequired) return;
            busy = true;
            panel.IsEnabled = false;
            if (refreshButton is not null) refreshButton.IsEnabled = false;
            SetMessage(status ?? T("正在处理…"));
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

        var title = new TextBlock
        {
            Text = T("历史快照"), FontSize = 22, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        Task Preview(CloudVersions page, CloudVersion entry, string date, string kind) => Run(async () =>
        {
            Clear();
            title.Text = T("回退预览");
            CloudHistorySummary? summary;
            try
            {
                summary = await service.PreviewCloudRestoreAsync(target, entry.Id, page.Cursor, page.Epoch, token);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                // Never expose raw storage/decoding errors or enable restore without a preview.
                summary = null;
            }
            panel.Children.Add(CreateHistoryPreview(date, kind, summary, () => ShowList(page),
                () => Preview(page, entry, date, kind), () => Run(async () =>
                {
                    // Even a failed attempt may have changed the remote head. Never reuse this preview.
                    Clear();
                    title.Text = T("历史快照");
                    await Restore(page, entry.Id, CloudRestoreMode.Replace);
                })));
        }, T("正在分析快照…"));

        async Task List()
        {
            Clear();
            title.Text = T("历史快照");
            ShowList(await service.CloudVersionsAsync(target, token));
        }

        void ShowList(CloudVersions page)
        {
            Clear();
            title.Text = T("历史快照");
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
                var row = CreateCloudHistoryRow(dateLabel, kindLabel, () => Preview(page, entry, dateLabel, kindLabel));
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
        header.Children.Add(title);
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

    private static TextBlock HistoryCaption(string text) => new()
    {
        Text = text, FontSize = 12, Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
        TextWrapping = TextWrapping.Wrap
    };

    internal static StackPanel CreateHistoryPreview(string date, string kind, CloudHistorySummary? summary,
        Action cancel, Func<Task> retry, Func<Task> restore)
    {
        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{date}  ·  {kind}", FontSize = 15, FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10
        };
        actions.Children.Add(CloudHistoryActionButton(T("取消"), () => { cancel(); return Task.CompletedTask; }));
        if (summary is null)
        {
            panel.Children.Add(HistoryCaption(T("无法预览此快照。请重试，或同步书库后刷新历史快照。")));
            actions.Children.Add(CloudHistoryActionButton(T("重试"), retry));
        }
        else
        {
            panel.Children.Add(CreateHistoryComparison(summary));
            panel.Children.Add(new TextBlock
            {
                Text = T("本机和云端书库将一起回退，包括阅读进度和已同步的偏好设置。回退前会自动保存一份快照。"),
                FontSize = 13, TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(HistoryCaption(T("完成后请重启应用。其他设备下次同步时会提示你在历史快照中应用云端版本。")));
            actions.Children.Add(CloudHistoryActionButton(T("确认回退"), restore, destructive: true));
        }
        panel.Children.Add(actions);
        return panel;
    }

    private static StackPanel CreateHistoryComparison(CloudHistorySummary summary)
    {
        var panel = new StackPanel();
        var ink = AppAppearanceResources.GetBrush("InkBrush");
        var muted = AppAppearanceResources.GetBrush("MutedInkBrush");
        void Line(string label, string before, string after, string changes, bool header = false, bool unchanged = false)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("1.2*,1*,1.25*,2.55*") };
            var values = new[] { label, before, after, changes };
            for (var i = 0; i < values.Length; i++)
            {
                var cell = new TextBlock
                {
                    Text = values[i], TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right,
                    Foreground = header || i == 3 && unchanged ? muted : ink,
                    FontSize = header || i == 3 ? 12 : 14,
                    FontWeight = !header && i == 2 ? FontWeight.SemiBold : FontWeight.Normal,
                    TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(i == 0 ? 0 : 6, 0, 0, 0)
                };
                Grid.SetColumn(cell, i);
                row.Children.Add(cell);
            }
            panel.Children.Add(new Border
            {
                Padding = new Thickness(0, 8), BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1), Child = row
            });
        }
        void Counts(string label, CloudHistoryCounts counts)
        {
            var changes = new List<string>();
            if (counts.Restored > 0) changes.Add(T("恢复 {0}", counts.Restored));
            if (counts.Removed > 0) changes.Add(T("移出 {0}", counts.Removed));
            if (counts.Changed > 0) changes.Add(T("覆盖 {0}", counts.Changed));
            Line(label, counts.Current.ToString(), counts.After.ToString(),
                changes.Count == 0 ? T("无变化") : string.Join(" · ", changes), unchanged: changes.Count == 0);
        }
        Line(T("项目"), T("当前"), T("回退后"), T("变动明细"), header: true);
        Counts(T("书籍"), summary.Books);
        Counts(T("批注"), summary.Annotations);
        Counts(T("书签"), summary.Bookmarks);
        Counts(T("页边贴"), summary.PageTabs);
        var privacy = HistoryCaption(T("仅在本机解密和分析，统计结果不会上传。"));
        privacy.Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(privacy);
        return panel;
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
