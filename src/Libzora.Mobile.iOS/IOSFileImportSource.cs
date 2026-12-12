using Foundation;
using Libzora.Mobile;
using UIKit;
using UniformTypeIdentifiers;

namespace Libzora.iOSHead;

/// <summary>
/// Presents the system document picker and copies the picked files into the app
/// cache so the library, which works with local paths, can import them.
/// </summary>
public sealed class IOSFileImportSource : IFileImportSource
{
    private readonly SemaphoreSlim _pickerGate = new(1, 1);

    public async Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default)
    {
        var batch = await PickBatchAsync(booksOnly: false, cancellationToken);
        // Non-book callers (e.g. profile/backup restore) must not silently
        // substitute the next item if the requested item was unreadable.
        if (batch.Failures.Count == 0) return batch.Files;
        ReleaseFiles(batch.Files);
        throw new InvalidOperationException(string.Join("\n", batch.Failures));
    }

    internal async Task<IOSImportBatch> PickBatchAsync(bool booksOnly, CancellationToken cancellationToken)
    {
        await _pickerGate.WaitAsync(cancellationToken);
        try { return await PickFilesCoreAsync(booksOnly, cancellationToken); }
        finally { _pickerGate.Release(); }
    }

    private static async Task<IOSImportBatch> PickFilesCoreAsync(bool booksOnly, CancellationToken cancellationToken)
    {
        var picked = new TaskCompletionSource<IReadOnlyList<NSUrl>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        UIDocumentPickerViewController? picker = null;

        NSRunLoop.Main.BeginInvokeOnMainThread(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var presenter = TopViewController()
                    ?? throw new InvalidOperationException("无法找到可显示文件选择器的窗口，请重新打开应用后重试。");
                picker = new UIDocumentPickerViewController([UTTypes.Item], asCopy: true)
                {
                    AllowsMultipleSelection = true
                };
                // asCopy hands over sandbox-local copies, so the URLs stay readable
                // after the picker is dismissed.
                picker.DidPickDocumentAtUrls += (_, args) =>
                    picked.TrySetResult(args.Urls ?? []);
                picker.WasCancelled += (_, _) => picked.TrySetResult([]);
                cancellationToken.ThrowIfCancellationRequested();
                presenter.PresentViewController(picker, animated: true, completionHandler: null);
            }
            catch (Exception exception)
            {
                picked.TrySetException(exception);
            }
        });

        IReadOnlyList<NSUrl> urls;
        try
        {
            urls = await picked.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            // Finish dismissal before another request can acquire the picker gate.
            var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            NSRunLoop.Main.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    if (picker?.PresentingViewController is not null)
                        picker.DismissViewController(animated: false, () => { picker.Dispose(); dismissed.TrySetResult(); });
                    else { picker?.Dispose(); dismissed.TrySetResult(); }
                }
                catch (Exception exception) { dismissed.TrySetException(exception); }
            });
            await dismissed.Task;
        }
        return await Task.Run(async () =>
        {
            var batch = new IOSImportBatch();
            try
            {
                foreach (var url in urls)
                    await batch.StagePickedAsync(url.Path, booksOnly, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return batch;
            }
            catch
            {
                IOSImportBatch.DeleteFiles(batch.Files);
                throw;
            }
        }, cancellationToken);
    }

    public void ReleaseFiles(IReadOnlyList<string> files) => IOSImportBatch.DeleteFiles(files);

    internal static Task<IOSImportBatch> CopyExternalUrlToCacheAsync(NSUrl url) =>
        IOSImportBatch.StageExternalAsync(url.LastPathComponent,
            url.StartAccessingSecurityScopedResource, url.StopAccessingSecurityScopedResource, target =>
            {
                // Use the coordinated URL, which can differ from the incoming
                // URL. Never let a managed exception escape a native callback.
                using var coordinator = new NSFileCoordinator();
                Exception? failure = null;
                var copied = false;
                coordinator.CoordinateRead(url, 0, out var error, resolved =>
                {
                    try
                    {
                        File.Copy(resolved.Path ?? throw new FileNotFoundException(), target);
                        copied = true;
                    }
                    catch (Exception ex) { failure = ex; }
                });
                if (failure is not null) throw failure;
                if (error is not null || !copied) throw new IOException();
                if (url.Path is { } source) CleanupInboxCopyIfNeeded(source);
            }, IOSMobileHost.WaitForOnboardingAsync());

    private static void CleanupInboxCopyIfNeeded(string sourcePath)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents)) return;
        var inbox = Path.GetFullPath(Path.Combine(documents, "Inbox")) + Path.DirectorySeparatorChar;
        var fullSource = Path.GetFullPath(sourcePath);
        if (!fullSource.StartsWith(inbox, StringComparison.Ordinal)) return;
        try { File.Delete(fullSource); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static UIViewController? TopViewController()
    {
        var application = UIApplication.SharedApplication;
        var windows = application.ConnectedScenes
            .OfType<UIWindowScene>()
            .Where(scene => scene.ActivationState == UISceneActivationState.ForegroundActive)
            .SelectMany(scene => scene.Windows)
            .ToArray();
        var window = windows.FirstOrDefault(candidate => candidate.IsKeyWindow)
            ?? windows.FirstOrDefault(candidate => !candidate.Hidden)
#pragma warning disable CA1422 // Older apps may use the pre-scene window lifecycle.
            ?? application.KeyWindow;
#pragma warning restore CA1422
        var controller = window?.RootViewController;
        while (controller?.PresentedViewController is { } presented)
            controller = presented;
        return controller;
    }
}
