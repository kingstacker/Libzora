using Libzora.Core;

namespace Libzora.iOSHead;

/// <summary>Temporary import ownership, shared by Open In and the document picker.</summary>
internal sealed class IOSImportBatch
{
    private static readonly SemaphoreSlim ExternalCopies = new(1, 1);
    private static readonly HashSet<string> Books = new(StringComparer.OrdinalIgnoreCase)
        { ".epub", ".pdf", ".mobi", ".azw3", ".txt" };
    private string? _directory;
    internal List<string> Files { get; } = [];
    internal List<string> Failures { get; } = [];

    // Acquire access inside the URL callback, but never probe or copy the provider's
    // file there. Keep the URL (not a reconstructed path) alive until the read ends.
    internal static async Task<IOSImportBatch> StageExternalAsync(
        string? name, Func<bool> start, Action stop, Action<string> copy, Task? beforeRead = null)
    {
        var batch = new IOSImportBatch();
        if (!Books.Contains(Path.GetExtension(name) ?? "") &&
            !string.Equals(Path.GetExtension(name), ".mdx", StringComparison.OrdinalIgnoreCase))
        {
            batch.Unsupported(name);
            return batch;
        }

        try
        {
            var scoped = start();
            try
            {
                // Keep the security scope alive but do not coordinate a provider
                // read before the legal onboarding has been accepted.
                if (beforeRead is not null) await beforeRead.ConfigureAwait(false);
                await ExternalCopies.WaitAsync().ConfigureAwait(false);
                try
                {
                    await Task.Run(() => batch.StageAsync(name, target =>
                    {
                        copy(target);
                        return Task.CompletedTask;
                    })).ConfigureAwait(false);
                }
                finally { ExternalCopies.Release(); }
            }
            finally { if (scoped) stop(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (batch.Files.Count == 0 && batch.Failures.Count == 0) batch.Unreadable(name);
        }
        return batch;
    }

    // asCopy picker items are sandbox-local. Keep companion dictionary files in
    // the same directory and give colliding basenames their own subdirectory.
    internal async Task StagePickedAsync(string? source, bool booksOnly, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(source)) { Unreadable(null); return; }
        if (booksOnly && !Books.Contains(Path.GetExtension(source))) { Unsupported(source); return; }
        await StageAsync(source, async target =>
        {
            await using var input = File.OpenRead(source);
            await using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, token);
        });
    }

    private async Task StageAsync(string? source, Func<string, Task> copy)
    {
        var name = Path.GetFileName(source);
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") { Unreadable(source); return; }
        string? target = null;
        try
        {
            _directory ??= NewDirectory();
            target = Path.Combine(_directory, name);
            if (File.Exists(target)) target = Path.Combine(NewDirectory(), name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await copy(target);
            Files.Add(target);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (target is not null) DeleteFiles([target]);
            if (ex is OperationCanceledException) throw;
            Unreadable(name);
        }
    }

    private static string NewDirectory() => Path.Combine(Path.GetTempPath(), "imports", Guid.NewGuid().ToString("N"));

    private static string DisplayName(string? path) =>
        Path.GetFileName(path)?.Replace('\n', ' ').Replace('\r', ' ') is { Length: > 0 } name
            ? name : UiText.Get("未命名文件");

    private void Unreadable(string? source) =>
        Failures.Add(UiText.Get("{0}：无法复制，请检查文件是否已下载、访问权限和剩余空间。", DisplayName(source)));

    private void Unsupported(string? source) =>
        Failures.Add(UiText.Get("{0}：不支持此文件格式。", DisplayName(source)));

    internal void ImportFailed(string source) =>
        Failures.Add(UiText.Get("{0}：导入失败，请检查文件是否完整。", DisplayName(source)));

    internal void RecordFailures(ImportBatchResult result)
    {
        foreach (var item in result.Items.Where(item => !item.Succeeded))
            ImportFailed(item.SourcePath);
    }

    internal string FailureReport() =>
        string.Join("\n", Failures) + "\n\n" + UiText.Get("请仅重新选择失败的文件再试。");

    internal static void DeleteFiles(IEnumerable<string> files)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "imports")) + Path.DirectorySeparatorChar;
        foreach (var file in files)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(file));
            if (parent is null || !parent.StartsWith(root, StringComparison.Ordinal)) continue;
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try { Directory.Delete(parent); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
