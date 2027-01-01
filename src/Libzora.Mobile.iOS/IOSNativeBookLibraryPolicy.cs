using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.iOSHead;

/// <summary>Library policies shared by the native bridge and portable regression tests.</summary>
internal static class IOSNativeBookLibraryPolicy
{
    private static readonly Regex DescriptionMarkup = new(
        @"</?(?:html|body|p|div|br|hr|h[1-6]|blockquote|ul|ol|li|span|a|em|strong|i|b|u|img|script|style)(?=[\s/>])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // EPUB descriptions can contain an HTML fragment even after the OPF XML is decoded.
    // Extract text locally, without loading images, stylesheets or other linked resources.
    internal static string? DescriptionText(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var source = description.Trim();
        if (!source.Contains('<') && !source.Contains('&')) return source;
        if (!DescriptionMarkup.IsMatch(source))
        {
            source = WebUtility.HtmlDecode(source).Replace('\u00a0', ' ').Trim();
            if (source.Length == 0) return null;
            if (!DescriptionMarkup.IsMatch(source)) return source;
        }

        var document = new HtmlDocument { OptionMaxNestedChildNodes = 128 };
        try { document.LoadHtml(source); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // One malformed or excessively nested description must not break the shelf.
            return source;
        }

        var text = new StringBuilder();
        Append(document.DocumentNode);
        var result = WebUtility.HtmlDecode(text.ToString()).Replace('\u00a0', ' ').Trim();
        return result.Length == 0 ? null : result;

        void Append(HtmlNode node)
        {
            if (node is HtmlTextNode content) { text.Append(content.Text); return; }
            if (node.Name is "head" or "script" or "style" or "noscript") return;
            var block = node.Name is "p" or "div" or "li" or "blockquote" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
            if (block || node.Name is "br" or "hr") BreakLine();
            foreach (var child in node.ChildNodes) Append(child);
            if (block) BreakLine();
        }

        void BreakLine()
        {
            while (text.Length > 0 && char.IsWhiteSpace(text[^1])) text.Length--;
            if (text.Length > 0) text.Append('\n');
        }
    }

    // A save of unrelated fields must not flatten the original EPUB markup.
    internal static void ApplyDescription(Book book, string? editedText)
    {
        if (editedText != DescriptionText(book.Description)) book.Description = editedText;
    }

    internal static double? FiniteSeriesIndex(double? value) =>
        value is { } index && double.IsFinite(index) ? index : null;

    internal static void ApplySeries(Book book, string? series, string? indexText, bool hasIndex)
    {
        var nextSeries = string.IsNullOrWhiteSpace(series) ? null : series.Trim();
        double? index = null;
        if (nextSeries is not null)
        {
            if (hasIndex && !string.IsNullOrWhiteSpace(indexText))
            {
                if (!double.TryParse(indexText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    || !double.IsFinite(parsed))
                    throw new InvalidOperationException(UiText.Get("请输入有效的系列序号，或留空清除序号。"));
                index = parsed;
            }
            else if (!hasIndex && string.Equals(book.Series?.Trim(), nextSeries, StringComparison.OrdinalIgnoreCase))
            {
                // Older forms do not supply an index. Preserve it only while
                // editing the same series, never carry it into a new one.
                index = FiniteSeriesIndex(book.SeriesIndex);
            }
        }
        book.Series = nextSeries;
        book.SeriesIndex = index;
    }

    internal static bool CanAddFormat(ImportBookConflict conflict) =>
        !conflict.ExistingBook.Files.Any(file => string.Equals(
            file.Format.Trim().TrimStart('.'), conflict.Format.Trim().TrimStart('.'), StringComparison.OrdinalIgnoreCase));

    internal static bool IsReadable(BookFile file) =>
        file.Format.Trim().TrimStart('.').ToLowerInvariant() is "epub" or "pdf" or "azw3" or "mobi" or "txt";

    internal static BookFile? MostRecentlyReadFile(Book book, IEnumerable<ReaderProgressRow> positions) =>
        positions.Where(position => position.BookId == book.Id)
            .OrderByDescending(position => position.UpdatedAt)
            .Select(position => book.Files.FirstOrDefault(file => file.Id == position.BookFileId
                && file.BookId == book.Id && IsReadable(file))).FirstOrDefault(file => file is not null);

    internal static string ExportFileName(string title, BookFile file) =>
        BookFileNamePolicy.CreateRenamedFileName(Path.GetFileName(file.RelativePath), title);

    internal static async Task<bool> SendKindleAfterConfirmationAsync(
        KindleEmailSettings settings, string path, string title,
        Func<string, string, string, Task<bool>> confirm,
        Func<KindleEmailSettings, string, string, CancellationToken, Task> send,
        CancellationToken token)
    {
        // Use a stable snapshot: changing settings cannot redirect a confirmed transfer.
        var delivery = settings.Clone();
        var summary = $"{UiText.Get("收件人")}: {delivery.KindleEmailAddress}\n"
            + $"{UiText.Get("SMTP 服务器")}: {delivery.SmtpHost}\n"
            + $"{UiText.Get("书名")}: {title}\n📎 {Path.GetFileName(path)}";
        token.ThrowIfCancellationRequested();
        if (!await confirm(UiText.Get("发送到 Kindle"), summary, UiText.Get("发送"))) return false;
        token.ThrowIfCancellationRequested();
        await send(delivery, path, title, token);
        return true;
    }

    internal static bool ImportFailedCompletely(ImportBatchResult result) =>
        result.FailureCount > 0 && result.SuccessCount == 0;

    internal static async Task<IReadOnlyDictionary<Guid, BookSyncStatus>?> OptionalSyncStatusesAsync(
        Func<CancellationToken, Task<IReadOnlyDictionary<Guid, BookSyncStatus>>> load,
        CancellationToken cancellationToken,
        TimeSpan? timeBudget = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeBudget ?? TimeSpan.FromMilliseconds(250));
        try
        {
            return await load(budget.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // Badges are optional. A busy network-sync gate, stale baseline or
            // unavailable state file must never delay or fail the local shelf.
            return null;
        }
    }
}

/// One instance per sync run. Only body transfers have a book ID. Concurrent
/// formats share one badge; sending the last byte is not a server receipt.
internal sealed class IOSBookUploadProgress
{
    private readonly Dictionary<Guid, Dictionary<string, (long Sent, long Size, bool Confirmed)>> _books = [];

    internal (double Ratio, bool Confirmed)? Update(S3SyncFileProgress value)
    {
        if (value.BookId is not { } id || value.Stage is not (S3SyncFileStage.Uploading or S3SyncFileStage.Checked)) return null;
        if (value.BookUploadRatio is { } ratio)
            return value.Stage == S3SyncFileStage.Checked && ratio == 1d ? (1d, true) : (Math.Min(0.99, ratio), false);
        // Older progress sources expose only active files.
        if (value.TotalBytes <= 0 || string.IsNullOrEmpty(value.FileName)) return null;
        lock (_books)
        {
            if (!_books.TryGetValue(id, out var files)) _books[id] = files = new(StringComparer.Ordinal);
            var confirmed = value.Stage == S3SyncFileStage.Checked;
            files[value.FileName] = (Math.Clamp(value.CompletedBytes, 0, value.TotalBytes), value.TotalBytes, confirmed);
            if (confirmed && files.Values.All(file => file.Confirmed))
            {
                _books.Remove(id);
                return (1, true);
            }
            var total = files.Values.Sum(file => (double)file.Size);
            return (Math.Min(0.99, files.Values.Sum(file => (double)file.Sent) / total), false);
        }
    }
}
