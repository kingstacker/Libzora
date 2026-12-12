#if LIBZORA_SWIFT_UI
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private readonly SemaphoreSlim _importGate = new(1, 1);

    private async Task ImportBooksAsync(CancellationToken token)
    {
        var source = _shell.Services.ImportSource;
        var batch = new IOSImportBatch();
        if (source is IOSFileImportSource picker)
            batch = await picker.PickBatchAsync(booksOnly: true, token);
        else
            batch.Files.AddRange(await source.PickFilesAsync(token));
        try { await ImportFileBatchAsync(batch, fromExternalOpen: false, token); }
        finally { source.ReleaseFiles(batch.Files); }
    }

    private async Task ImportExternalFilesAsync(IReadOnlyList<Task<IOSImportBatch>> incoming)
    {
        var batch = new IOSImportBatch();
        try
        {
            foreach (var task in incoming)
            {
                var item = await task;
                batch.Files.AddRange(item.Files);
                batch.Failures.AddRange(item.Failures);
            }
            await ImportFileBatchAsync(batch, fromExternalOpen: true, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _shell.ShowToast(UiText.Localize(exception.Message));
        }
        finally { IOSImportBatch.DeleteFiles(batch.Files); }
    }

    private async Task ImportFileBatchAsync(IOSImportBatch batch, bool fromExternalOpen, CancellationToken token)
    {
        await _importGate.WaitAsync(token);
        try
        {
            var added = 0;
            if (batch.Files.Count > 0)
            {
                using var operation = BeginOperation();
                if (fromExternalOpen)
                {
                    foreach (var file in batch.Files.Where(IsDictionary))
                    {
                        await DictionaryGate.WaitAsync(token);
                        try
                        {
                            var imported = await ImportDictionaryFilesAsync(_shell.Modules.Library.Dictionary, [file], token);
                            if (imported.Count > 0) PublishSuccessToast(UiText.Get("已导入词典：{0}", imported[0]));
                        }
                        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                        {
                            batch.ImportFailed(file);
                        }
                        finally { DictionaryGate.Release(); }
                    }
                }
                var books = batch.Files.Where(path => !IsDictionary(path)).ToList();
                if (books.Count > 0) added = await ImportBooksCoreAsync(batch, books, fromExternalOpen, token);
            }
            if (batch.Failures.Count > 0)
            {
                // One queued native alert, not transient toasts that overwrite
                // each other. A retry needs a fresh grant from the picker.
                var ok = UiText.Get("好");
                var title = UiText.Get("已导入 {0} 本，{1} 个文件失败", added, batch.Failures.Count);
                var message = batch.FailureReport();
                Publish(Data(("type", "confirm"), ("prompt", Data(("id", ++_promptId),
                    ("title", title), ("message", message), ("confirm", ok),
                    ("choices", new[] { Data(("id", "confirm"), ("title", ok), ("cancel", false)) })))));
            }
        }
        finally { _importGate.Release(); }

        static bool IsDictionary(string path) => Path.GetExtension(path).Equals(".mdx", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<int> ImportBooksCoreAsync(IOSImportBatch batch, List<string> chosenFiles, bool fromExternalOpen, CancellationToken token)
    {
        var rules = new Dictionary<string, TxtImportRules>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in chosenFiles.Where(path => Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var selected = _shell.Preferences.Current.PreviewTxtImport
                ? await ChooseTxtRulesAsync(path, token) : TxtImportRules.Default;
            if (selected is null) chosenFiles.RemoveAll(file => string.Equals(file, path, StringComparison.OrdinalIgnoreCase));
            else rules[path] = selected;
        }
        if (chosenFiles.Count == 0) { _shell.ShowToast(UiText.Get("已取消导入。")); return 0; }
        await _shell.Modules.Library.Books.InitializeAsync(token);
        var result = await Task.Run(() => _shell.Modules.Library.Books.ImportAsync(chosenFiles,
            cancellationToken: token, txtImportRules: rules,
            conflictResolver: conflict => ChooseImportConflictAsync(conflict, token)), token);
        UpdateReaderCacheWarmupState();
        _readerCacheWarmup.Enqueue(result.Items.Where(item => item.Succeeded && item.BookId is not null)
            .Select(item => item.BookId!.Value));
        batch.RecordFailures(result);
        if (batch.Failures.Count == 0)
        {
            if (result.AddedCount == 0) _shell.ShowToast(UiText.Get("所选书籍已在书库中"));
            else PublishSuccessToast(UiText.Get("已导入 {0} 本", result.AddedCount));
        }
        if (fromExternalOpen && !IOSNativeBookLibraryPolicy.ImportFailedCompletely(result))
        {
            Publish(Data(("type", "libraryChanged")));
            if (batch.Files.Count == 1 && batch.Failures.Count == 0 &&
                result.Items.FirstOrDefault(item => item.Succeeded && item.BookId is not null)?.BookId is { } bookId)
                Publish(Data(("type", "openBook"), ("bookId", bookId.ToString())));
        }
        return result.AddedCount;
    }

    private async Task<TxtImportRules?> ChooseTxtRulesAsync(string path, CancellationToken token)
    {
        var id = ++_promptId;
        var decision = new TaskCompletionSource<TxtImportRules?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _txtImports.Add(id, (path, decision));
        Publish(Data(("type", "txtImport"), ("txtImport", Data(("id", id), ("name", Path.GetFileName(path))))));
        try { return await decision.Task.WaitAsync(TimeSpan.FromMinutes(30), token); }
        finally
        {
            _txtImports.Remove(id);
            Publish(Data(("type", "txtImportDismissed"), ("id", id)));
        }
    }
}
#endif
