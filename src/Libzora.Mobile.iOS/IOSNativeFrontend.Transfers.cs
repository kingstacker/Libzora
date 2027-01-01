#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // The picker, confirmation and activity sheet must never be covered by the
    // progress card. Scope the lifetime to the work between those presentations.
    private sealed class TransferProgress(string title, string? fileName = null, bool importing = false)
        : IProgress<AppBackupProgress>, IDisposable
    {
        private long _started;
        private long _lastUpdate;
        private string? _lastStage;
        private bool _closed;

        public void Start(string stage)
        {
            _started = Environment.TickCount64;
            Show(new AppBackupProgress(0, stage, IsIndeterminate: true), fileName);
        }

        public void Report(AppBackupProgress value) => Report(value, fileName);

        public void Report(AppBackupProgress value, string? detail)
        {
            if (Dispatcher.UIThread.CheckAccess()) Show(value, detail);
            else Dispatcher.UIThread.Post(() => Show(value, detail));
        }

        private void Show(AppBackupProgress value, string? detail)
        {
            if (_closed) return;
            var now = Environment.TickCount64;
            if (_lastStage == value.Message && value.Fraction < 1 && now - _lastUpdate < 65) return;
            _lastStage = value.Message;
            _lastUpdate = now;
            Publish(Data(("type", "dataBusy"), ("busy", true), ("operationTitle", title),
                ("operationDetail", detail), ("direction", importing ? "import" : "export"),
                ("message", UiText.Localize(value.Message)),
                ("progress", value.IsIndeterminate ? null : (object?)Math.Clamp(value.Fraction, 0, 1)),
                ("completedBytes", value.CompletedBytes), ("totalBytes", value.TotalBytes),
                ("indeterminate", value.IsIndeterminate)));
        }

        public async Task FinishExportAsync(CancellationToken token)
        {
            // Even a one-item export should be visible before UIKit takes over.
            var remaining = 450 - (Environment.TickCount64 - _started);
            if (remaining > 0) await Task.Delay((int)remaining, token);
            token.ThrowIfCancellationRequested();
            Dispose();
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            Publish(Data(("type", "dataBusy"), ("busy", false)));
        }
    }

    private async Task ExportMaterialsAsync(JsonElement args, CancellationToken token)
    {
        var ids = args.GetProperty("ids").EnumerateArray().Select(id => id.GetString())
            .Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return;
        var markdown = Flag(args, "markdown", true);
        var share = _shell.Services.FileShare ?? throw new InvalidOperationException(UiText.Get("此设备不支持分享文件。"));
        using var progress = new TransferProgress(UiText.Get(markdown ? "导出 Markdown" : "导出纯文本"));
        progress.Start(UiText.Get("正在读取阅读资料…"));
        var (count, content) = await Task.Run(async () =>
        {
            var lastUpdate = 0L;
            bool ShouldReport(bool force)
            {
                var now = Environment.TickCount64;
                if (!force && now - lastUpdate < 80) return false;
                lastUpdate = now;
                return true;
            }
            var entries = await GetMaterialsAsync(token, (index, total, title) =>
            {
                if (ShouldReport(index == 0))
                    progress.Report(new(0.5 * index / total, UiText.Get("正在读取阅读资料…")), title);
            });
            var records = entries.Where(entry => ids.Contains(entry.Id)).Select(entry =>
                new ReadingMaterialRecord(ReadingMaterialSource.Local, entry.BookTitle, entry.Kind switch
                {
                    "note" => UiText.Get("笔记"),
                    "bookmark" => UiText.Get("书签"),
                    "reflection" => UiText.Get("读后思考"),
                    _ => UiText.Get("划线")
                }, entry.ExportLocation, entry.Quote, entry.Note, entry.UpdatedAt)).ToArray();
            if (records.Length == 0) return (0, Array.Empty<byte>());
            void Written(int done, ReadingMaterialRecord item)
            {
                if (ShouldReport(done == 1 || done == records.Length))
                    progress.Report(new(0.5 + 0.49 * done / records.Length,
                        UiText.Get("已写入 {0} / {1} 条阅读资料", done, records.Length)), item.BookTitle);
            }
            await using var output = new MemoryStream();
            if (markdown) await ReadingMaterialsExport.WriteMarkdownAsync(output, records, token, Written);
            else await ReadingMaterialsExport.WritePlainTextAsync(output, records, token, Written);
            return (records.Length, output.ToArray());
        }, token);
        if (count == 0)
        {
            progress.Dispose();
            Publish(Data(("type", "toast"), ("message", UiText.Get("没有可导出的阅读资料。"))));
            return;
        }
        var name = UiText.Get("Libzora-阅读资料-{0:yyyyMMdd-HHmmss}.{1}", DateTime.Now, markdown ? "md" : "txt");
        progress.Report(new(1, UiText.Get("已写入 {0} / {1} 条阅读资料", count, count)), name);
        await progress.FinishExportAsync(token);
        if (await share.ShareAsync(name, content))
            PublishSuccessToast(UiText.Get("导出完成，共 {0} 条阅读资料。", count));
    }

    private async Task ExportDashboardCsvAsync(CancellationToken token)
    {
        var share = _shell.Services.FileShare ?? throw new InvalidOperationException(UiText.Get("此设备不支持分享文件。"));
        var dashboard = await _shell.Modules.Reader.Data.GetReadingDashboardAsync(100, token, 366);
        var csv = ReadingReportCsvBuilder.Build(dashboard);
        var bytes = new System.Text.UTF8Encoding(true).GetBytes(csv);
        var name = UiText.Get("Libzora-阅读数据-{0}.csv", DateTime.Now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
        if (await share.ShareAsync(name, bytes))
        {
            var count = dashboard.Books.Count > 0 ? dashboard.Books.Count : dashboard.RecentBooks.Count;
            PublishSuccessToast(UiText.Get("已导出 {0} 条阅读数据。", count));
        }
    }
}
#endif
