using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Builds and shows the per-book breakdown of pending Kindle sync differences.
/// </summary>
public partial class MainWindow
{
    private Action? _applyKindleProgressChoices;

    private async Task<KindleReadingPlan?> ConfirmKindleFullSyncAsync(KindleBookSyncPlan bookPlan,
        KindleAnnotationSyncPreview? annotationPreview, bool annotationSyncSupported, KindleReadingPlan reading,
        CancellationToken token)
    {
        // Choices belong only to this preview. Reopening details keeps them, a fresh scan never does.
        var choices = reading.Conflicts > 0 ? new Dictionary<Guid, KindleProgressChoice>() : null;
        var reviewed = choices is null ? reading : reading.Resolve(choices);
        var summary = DescribeKindleFullSyncSummary(bookPlan, annotationPreview, annotationSyncSupported);
        bool HasWork() => bookPlan.HasBookChanges || annotationPreview?.HasChanges == true || reviewed.HasChanges;
        string PrimaryText() => HasWork() ? T("开始双向同步") : T("完成");
        string Message()
        {
            var changes = (summary + Environment.NewLine + DescribeKindleReading(reviewed)).Trim();
            if (!HasWork()) return changes;
            return T("检测到以下差异（双向合并，不会自动删除任一端书籍、书签或批注）：")
                + Environment.NewLine + Environment.NewLine + changes + Environment.NewLine + Environment.NewLine
                + T("阅读时长仅从 Kindle 导入。请保持 Kindle 解锁，不要操作设备。");
        }
        void ShowDetails() => ShowKindleSyncDetails(annotationPreview, bookPlan, annotationSyncSupported, reading, choices);

        var confirmation = ConfirmAsync(T("Kindle USB 双向同步"), Message(), PrimaryText(), token,
            allowDiagnosticAutoConfirm: false, cancelText: T("取消"), onViewDetails: ShowDetails);
        if (choices is null || confirmation.IsCompleted) return await confirmation ? reviewed : null;

        try
        {
            _applyKindleProgressChoices = () =>
            {
                reviewed = reading.Resolve(choices);
                ConfirmationMessageText.Text = Message();
                ConfirmationOkButton.Content = PrimaryText();
            };
            ShowDetails();
            return await confirmation ? reviewed : null;
        }
        finally
        {
            _applyKindleProgressChoices = null;
            KindleSyncDiffDetailsBooksHost.Children.Clear();
        }
    }

    private static string DescribeKindleFullSyncSummary(
        KindleBookSyncPlan bookPlan,
        KindleAnnotationSyncPreview? annotationPreview,
        bool annotationSyncSupported)
    {
        var counts = new List<string>();
        var books = bookPlan.BooksToDevice.Count + bookPlan.BooksToComputer.Count;
        var bookmarks = annotationPreview is { HasChanges: true } ? annotationPreview.BookmarkDifferenceCount : 0;
        var annotations = annotationPreview is { HasChanges: true } ? annotationPreview.DifferenceCount - bookmarks : 0;
        if (books > 0) counts.Add(T("{0} 本书", books));
        if (bookmarks > 0) counts.Add(T("{0} 个书签", bookmarks));
        if (annotations > 0) counts.Add(T("{0} 条批注", annotations));

        var summary = string.Join(" · ", counts);
        if (!annotationSyncSupported || bookPlan.SkippedLocalBookCount + bookPlan.SkippedDeviceBookCount > 0
            || annotationPreview?.UnsupportedCount > 0 || annotationPreview?.SkippedBookCount > 0)
            summary += Environment.NewLine + T("部分内容不会同步，请查看详细差异。");
        return summary;
    }

    private void ShowKindleSyncDiffDetailsOverlay(
        KindleAnnotationSyncPreview? annotationPreview,
        KindleBookSyncPlan? bookPlan = null,
        bool annotationSyncSupported = true) =>
        ShowKindleSyncDetails(annotationPreview, bookPlan, annotationSyncSupported, null);

    private static string DescribeKindleReading(KindleReadingPlan reading, bool completed = false)
    {
        var lines = new List<string>();
        if (reading.Imported + reading.Exported > 0)
            lines.Add(T("阅读进度：导入电脑 {0} 本，写入 Kindle {1} 本。", reading.Imported, reading.Exported));
        if (reading.Milliseconds > 0)
            lines.Add(T("Kindle → 电脑 · 阅读时长 +{0}", FormatKindleDuration(reading.Milliseconds)));
        if (reading.Baselines > 0)
            lines.Add(completed ? T("已为 {0} 本书记录同步基准，阅读位置未变。", reading.Baselines)
                : T("{0} 本书仅记录同步基准，保留两端的阅读位置。", reading.Baselines));
        if (reading.Books.Any(b => b.LocalOnly && b.IsPdf))
            lines.Add(T("无法确认 PDF 目标页的定位信息，已保留电脑进度。请在 Kindle 上为目标页添加书签后重试。"));
        if (reading.Books.Any(b => b.LocalOnly && !b.IsPdf))
            lines.Add(T("无法确认 MOBI 的书籍标识或正文位置，已保留电脑进度。"));
        var skipped = reading.Books.Count(b => b.PositionSkipped && b.Choice == KindleProgressChoice.Skip);
        if (skipped > 0) lines.Add(T("按你的选择，跳过 {0} 本书的阅读进度。", skipped));
        if (reading.Skipped > skipped)
            lines.Add(T("{0} 本书的阅读进度无法确认或已变化，请重新检查差异。", reading.Skipped - skipped));
        if (reading.IndexWriteFailed)
            lines.Add(T("同步基准已保存在电脑上，但未能写入 Kindle。请重新连接后再同步。"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatKindleDuration(long milliseconds)
    {
        var seconds = milliseconds / 1000;
        return milliseconds < 1000 ? "<00:00:01" : $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    }

    private void ShowKindleSyncDetails(KindleAnnotationSyncPreview? annotationPreview,
        KindleBookSyncPlan? bookPlan, bool annotationSyncSupported, KindleReadingPlan? reading,
        Dictionary<Guid, KindleProgressChoice>? choices = null)
    {
        if (KindleSyncDiffDetailsOverlay is null || KindleSyncDiffDetailsBooksHost is null) return;

        KindleSyncDiffDetailsTitleText.Text = choices is null ? T("详细同步差异") : T("选择阅读进度（{0} 本书有冲突）", reading!.Conflicts);
        KindleSyncDiffDetailsBooksHost.Children.Clear();
        KindleSyncDiffDetailsScroll.Offset = default;
        KindleSyncDiffDetailsCloseButton.IsVisible = choices is null;
        KindleSyncCancelAllButton.IsVisible = KindleSyncReviewButton.IsVisible = choices is not null;

        var bookEntries = BuildKindleDiffBookEntries(annotationPreview, bookPlan, reading);
        var subtitleParts = new List<string> { T("共 {0} 本书涉及差异", bookEntries.Count) };
        if (choices is not null)
        {
            KindleSyncCancelAllButton.Content = T("取消全部");
            KindleSyncReviewButton.Content = T("查看同步摘要");
            subtitleParts.Clear();
            subtitleParts.Add(T("所选进度会覆盖另一端的位置。默认跳过冲突，仍会导入可用的阅读时长。"));
            AddKindleProgressChoices(bookEntries, choices);
        }
        if (annotationPreview?.UnsupportedCount is > 0)
            subtitleParts.Add(T("其中 {0} 项暂不处理（位置无法确认、两端时间冲突，或电脑上已清空的笔记），将保持原样。", annotationPreview.UnsupportedCount));
        KindleSyncDiffDetailsSubtitleText.Text = string.Join(" · ", subtitleParts);

        var skippedFormats = (bookPlan?.SkippedLocalBookCount ?? 0) + (bookPlan?.SkippedDeviceBookCount ?? 0);
        if (skippedFormats > 0)
            KindleSyncDiffDetailsBooksHost.Children.Add(new TextBlock
            {
                Text = T("有 {0} 本书的格式暂不支持同步，两端内容保持原样。", skippedFormats),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush")
            });
        if (!annotationSyncSupported)
            KindleSyncDiffDetailsBooksHost.Children.Add(new TextBlock
            {
                Text = T("未检测到设备批注数据库，跳过书签、划线与批注。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush")
            });

        if (annotationPreview?.SkippedBookCount is > 0)
        {
            KindleSyncDiffDetailsBooksHost.Children.Add(new TextBlock
            {
                Text = DescribeSkippedKindleAnnotationBooks(annotationPreview.SkippedBookCount, annotationPreview.SkippedBooks),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush")
            });
        }

        if (bookEntries.Count == 0)
        {
            KindleSyncDiffDetailsBooksHost.Children.Add(new TextBlock
            {
                Text = T("暂无逐条明细可显示。"),
                FontSize = 13,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
                Margin = new Thickness(0, 8)
            });
        }
        else
        {
            foreach (var entry in bookEntries.Where(entry => entry.Conflict is null))
                KindleSyncDiffDetailsBooksHost.Children.Add(BuildKindleDiffBookCard(entry));
        }

        if (_confirmationCompletion is not null && ConfirmationOverlay is not null)
            ConfirmationOverlay.IsVisible = false;
        KindleSyncDiffDetailsOverlay.Opacity = 1;
        KindleSyncDiffDetailsOverlay.IsVisible = true;
        (choices is null ? KindleSyncDiffDetailsCloseButton : KindleSyncCancelAllButton).Focus();
    }

    private void AddKindleProgressChoices(List<KindleDiffBookEntry> entries, Dictionary<Guid, KindleProgressChoice> choices)
    {
        var rows = new List<Dictionary<KindleProgressChoice, RadioButton>>();
        var batch = new WrapPanel();
        KindleSyncDiffDetailsBooksHost.Children.Add(batch);
        foreach (var entry in entries)
        {
            if (entry.Conflict is not { } change) continue;
            var panel = new StackPanel { Spacing = 6 };
            var position = new TextBlock
            {
                Text = string.Join(Environment.NewLine,
                    T("Kindle 进度：{0}", FormatKindlePosition(change.KindleProgress)),
                    T("电脑进度：{0}", FormatKindlePosition(change.Local)),
                    change.BaselinePercent is { } percent ? T("上次同步：{0:0.##}%", percent) : T("暂无同步基准")),
                TextWrapping = TextWrapping.Wrap, FontSize = 13
            };
            panel.Children.Add(position);
            if (change.ImportOnly)
                panel.Children.Add(new TextBlock
                {
                    Text = change.IsPdf
                        ? T("写回 PDF 进度需要 Kindle 目标页的原生书签。暂不同步可保留电脑进度。")
                        : T("无法确认 MOBI 的书籍标识或正文位置，已保留电脑进度。"),
                    TextWrapping = TextWrapping.Wrap, FontSize = 12,
                    Foreground = AppAppearanceResources.GetBrush("MutedInkBrush")
                });
            var options = new WrapPanel();
            var buttons = new Dictionary<KindleProgressChoice, RadioButton>();
            void AddOption(KindleProgressChoice choice, string text, bool available)
            {
                var radio = new RadioButton
                {
                    Content = text, IsEnabled = available, GroupName = change.BookId.ToString("N"),
                    IsChecked = choices.GetValueOrDefault(change.BookId) == choice,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                radio.IsCheckedChanged += (_, _) =>
                {
                    if (radio.IsChecked == true && available) choices[change.BookId] = choice;
                };
                buttons.Add(choice, radio);
                options.Children.Add(radio);
            }
            AddOption(KindleProgressChoice.UseKindle, T("使用 Kindle 进度"), change.KindleProgress is not null);
            AddOption(KindleProgressChoice.UseComputer, T("使用电脑进度"), change.CanUseComputer && change.Local is not null);
            AddOption(KindleProgressChoice.Skip, T("暂不同步"), true);
            rows.Add(buttons);
            panel.Children.Add(options);
            KindleSyncDiffDetailsBooksHost.Children.Add(BuildKindleDiffBookCard(entry, panel));
        }

        batch.IsVisible = rows.Count > 1;
        if (!batch.IsVisible) return;
        void AddBatch(KindleProgressChoice choice, string label)
        {
            var button = new Button
            {
                Classes = { "quiet" }, Content = label, IsEnabled = rows.Any(row => row[choice].IsEnabled),
                Padding = new Thickness(9, 6), Margin = new Thickness(0, 0, 6, 0)
            };
            button.Click += (_, _) =>
            {
                foreach (var row in rows)
                    (row[choice].IsEnabled ? row[choice] : row[KindleProgressChoice.Skip]).IsChecked = true;
            };
            batch.Children.Add(button);
        }
        AddBatch(KindleProgressChoice.UseKindle, T("全部使用 Kindle 进度"));
        AddBatch(KindleProgressChoice.UseComputer, T("全部使用电脑进度"));
        AddBatch(KindleProgressChoice.Skip, T("全部暂不同步"));
    }

    private static string FormatKindlePosition(ReaderProgressRow? row) => row is null
        ? T("无法定位")
        : row.ChapterPath.StartsWith("pdf:page:", StringComparison.OrdinalIgnoreCase)
            ? T("第 {0} 页", row.ChapterIndex + 1)
            : T("{0:0.##}% · 第 {1} 章", row.ProgressPercent, row.ChapterIndex + 1);

    private void KindleSyncDiffDetailsCloseButton_Click(object? sender, RoutedEventArgs e)
    {
        if (KindleSyncDiffDetailsOverlay is not null)
            KindleSyncDiffDetailsOverlay.IsVisible = false;
        if (_confirmationCompletion is not null && ConfirmationOverlay is not null)
        {
            _applyKindleProgressChoices?.Invoke();
            ConfirmationOverlay.Opacity = 1;
            ConfirmationOverlay.IsVisible = true;
            ConfirmationCancelButton.Focus();
        }
    }

    private sealed class KindleDiffBookEntry(string title)
    {
        public string Title { get; } = title;
        public List<string> Badges { get; } = [];
        public string? AnnotationStats { get; set; }
        public KindleReadingChange? Conflict { get; set; }
        public List<KindleAnnotationSyncDiffDetail> Items { get; } = [];
    }

    private static List<KindleDiffBookEntry> BuildKindleDiffBookEntries(
        KindleAnnotationSyncPreview? annotationPreview,
        KindleBookSyncPlan? bookPlan, KindleReadingPlan? reading)
    {
        var entries = new List<KindleDiffBookEntry>();
        var byKey = new Dictionary<string, KindleDiffBookEntry>(StringComparer.OrdinalIgnoreCase);

        KindleDiffBookEntry GetOrAdd(string key, string title)
        {
            if (byKey.TryGetValue(key, out var existing)) return existing;
            var created = new KindleDiffBookEntry(string.IsNullOrWhiteSpace(title) ? T("未命名书籍") : title);
            byKey[key] = created;
            entries.Add(created);
            return created;
        }

        if (bookPlan is not null)
        {
            foreach (var book in bookPlan.BooksToDevice)
            {
                var entry = GetOrAdd("local:" + book.Id.ToString("N"), book.Title);
                entry.Badges.Add(T("电脑 → Kindle · 发送书籍"));
            }
            foreach (var deviceBook in bookPlan.BooksToComputer)
            {
                var entry = GetOrAdd("device:" + deviceBook.RelativePath, deviceBook.Title);
                entry.Badges.Add(T("Kindle → 电脑 · 导入书籍"));
            }
        }

        foreach (var change in reading?.Books ?? [])
        {
            var entry = GetOrAdd("local:" + change.BookId.ToString("N"), change.Title);
            if (change.IsConflict) entry.Conflict = change;
            if (change.NeedsBaseline) entry.Badges.Add(T("仅记录同步基准"));
            if (change.Import is { } imported)
                entry.Badges.Add(change.IsPdf ? T("Kindle → 电脑 · 第 {0} 页", imported.ChapterIndex + 1)
                    : T("Kindle → 电脑 · 阅读进度 {0:0.#}%", imported.ProgressPercent));
            if (change.LocalOnly) entry.Badges.Add(T("保留电脑进度"));
            if (change.ExportPosition.HasValue && change.Local is { } local)
                entry.Badges.Add(change.IsPdf ? T("电脑 → Kindle · 第 {0} 页", local.ChapterIndex + 1)
                    : T("电脑 → Kindle · 阅读进度 {0:0.#}%", local.ProgressPercent));
            if (change.AdditionalMilliseconds > 0)
                entry.Badges.Add(T("Kindle → 电脑 · 阅读时长 +{0}", FormatKindleDuration(change.AdditionalMilliseconds)));
            if (change.PositionSkipped) entry.Badges.Add(T("跳过阅读进度"));
        }

        if (annotationPreview is not null)
        {
            foreach (var book in annotationPreview.Books
                         .Where(item => item.ChangesToComputer + item.ChangesToDevice > 0 || (item.DiffDetails?.Count ?? 0) > 0))
            {
                var key = book.LocalBookId != Guid.Empty
                    ? "local:" + book.LocalBookId.ToString("N")
                    : "device:" + book.DeviceRelativePath;
                var entry = GetOrAdd(key, book.LocalTitle);
                if (book.DeviceRelativePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    entry.Badges.Add(T("PDF 书签和批注仅从 Kindle 导入，文字笔记按页保存，不导入手写笔迹。"));
                entry.AnnotationStats = DescribeKindleSyncBookCounts(book);
                if (book.DiffDetails is { Count: > 0 })
                    entry.Items.AddRange(book.DiffDetails);
            }
        }

        return entries;
    }

    private static string DescribeKindleSyncBookCounts(KindleAnnotationSyncBookSummary book) => T(
        "批注：电脑 {0} 条，Kindle {1} 条 · 书签：电脑 {2} 个，Kindle {3} 个 · 待同步 {4} 项",
        book.LocalCount, book.DeviceCount, book.LocalBookmarkCount, book.DeviceBookmarkCount,
        book.ChangesToComputer + book.ChangesToDevice);

    private static Border BuildKindleDiffBookCard(KindleDiffBookEntry entry, Control? progressChoices = null)
    {
        var cardContent = new StackPanel { Spacing = 8 };
        cardContent.Children.Add(new TextBlock
        {
            Text = $"《{entry.Title}》",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var metaParts = new List<string>(entry.Badges);
        if (!string.IsNullOrWhiteSpace(entry.AnnotationStats))
            metaParts.Add(entry.AnnotationStats);
        if (metaParts.Count > 0)
        {
            cardContent.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", metaParts),
                FontSize = 12,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (progressChoices is not null) cardContent.Children.Add(progressChoices);
        foreach (var item in entry.Items)
            cardContent.Children.Add(BuildKindleDiffItemRow(item));

        return new Border
        {
            Padding = new Thickness(12, 10),
            Background = AppAppearanceResources.GetBrush("PaperBrush"),
            BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
            BorderThickness = new Thickness(1),
            Child = cardContent
        };
    }

    private static Border BuildKindleDiffItemRow(KindleAnnotationSyncDiffDetail item)
    {
        var stack = new StackPanel { Spacing = 3 };
        var direction = item.Direction == KindleSyncDiffDirection.ToComputer
            ? T("Kindle → 电脑")
            : T("电脑 → Kindle");
        var kind = item.ItemKind switch
        {
            KindleSyncDiffItemKind.Bookmark => T("书签"),
            KindleSyncDiffItemKind.Note => item.IsNoteUpdate ? T("更新笔记") : T("笔记"),
            _ => T("划线")
        };
        stack.Children.Add(new TextBlock
        {
            Text = $"{direction} · {kind}",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = AppAppearanceResources.GetBrush("InkBrush")
        });

        var excerpt = CollapseDiffSnippet(item.Excerpt);
        if (!string.IsNullOrWhiteSpace(excerpt))
        {
            stack.Children.Add(new TextBlock
            {
                Text = excerpt,
                FontSize = 12,
                Foreground = AppAppearanceResources.GetBrush("InkBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        var note = CollapseDiffSnippet(item.Note);
        if (!string.IsNullOrWhiteSpace(note))
        {
            stack.Children.Add(new TextBlock
            {
                Text = T("笔记：{0}", note),
                FontSize = 12,
                Foreground = AppAppearanceResources.GetBrush("MutedInkBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }

        return new Border
        {
            Padding = new Thickness(8, 6),
            Background = AppAppearanceResources.GetBrush("SoftHoverBrush"),
            BorderBrush = AppAppearanceResources.GetBrush("HairlineBrush"),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = stack
        };
    }

    private static string CollapseDiffSnippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var compact = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= 180 ? compact : compact[..177] + "…";
    }
}
