using Libzora.Core;
using Libzora.iOSHead;
using Libzora.Infrastructure;
using Libzora.Mobile.Localization;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class IOSImportBatchTests
{
    [Fact]
    public async Task UserPickedFileRetainsScopeButDoesNotReadBeforeOnboardingAcceptance()
    {
        var choice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquired = false;
        var released = false;
        var read = false;
        var import = IOSImportBatch.StageExternalAsync("test.epub", () => acquired = true, () => released = true,
            path => { read = true; File.WriteAllText(path, "mock"); }, choice.Task);
        Assert.True(acquired);
        Assert.False(read);
        Assert.False(released);
        choice.SetResult();
        var result = await import.WaitAsync(TimeSpan.FromSeconds(5));
        try { Assert.Single(result.Files); Assert.True(read); Assert.True(released); }
        finally { IOSImportBatch.DeleteFiles(result.Files); }
    }

    [Fact]
    public async Task OpenInClaimsAccessImmediatelyAndDoesNotWaitForTheProviderOnTheCallingThread()
    {
        var startThread = Environment.CurrentManagedThreadId;
        var acquiredOn = 0;
        var released = 0;
        using var unblock = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = IOSImportBatch.StageExternalAsync("volume.PDF", () =>
        {
            acquiredOn = Environment.CurrentManagedThreadId;
            return true;
        }, () => Interlocked.Increment(ref released), target =>
        {
            entered.TrySetResult();
            if (!unblock.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            File.WriteAllText(target, "sample");
        });
        try
        {
            Assert.Equal(startThread, acquiredOn);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(task.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref released));
        }
        finally { unblock.Set(); }

        var batch = await task;
        try
        {
            Assert.Equal(1, released);
            Assert.Empty(batch.Failures);
            Assert.Equal("sample", File.ReadAllText(Assert.Single(batch.Files)));
        }
        finally { IOSImportBatch.DeleteFiles(batch.Files); }
    }

    [Fact]
    public async Task ProviderFailureCleansPartialCopyAndPreservesAccessBalance()
    {
        string? partial = null;
        var released = 0;
        var batch = await IOSImportBatch.StageExternalAsync("broken.epub",
            () => true, () => released++, target =>
            {
                partial = target;
                File.WriteAllText(target, "partial");
                throw new IOException("internal provider details");
            });
        Assert.Equal(1, released);
        Assert.NotNull(partial);
        Assert.False(File.Exists(partial));
        Assert.False(Directory.Exists(Path.GetDirectoryName(partial)));
        Assert.Empty(batch.Files);
        Assert.Contains("broken.epub", Assert.Single(batch.Failures));
        Assert.DoesNotContain("internal provider details", batch.FailureReport());
    }

    [Fact]
    public async Task InboxAndDeniedResourcesDoNotStopAnUnacquiredScope()
    {
        var stops = 0;
        var inbox = await IOSImportBatch.StageExternalAsync("dictionary.mdx",
            () => false, () => stops++, target => File.WriteAllText(target, "fixture"));
        try { Assert.Single(inbox.Files); }
        finally { IOSImportBatch.DeleteFiles(inbox.Files); }
        var denied = await IOSImportBatch.StageExternalAsync("denied.txt",
            () => throw new UnauthorizedAccessException(), () => stops++, _ => throw new IOException());
        Assert.Contains("denied.txt", Assert.Single(denied.Failures));
        var unsupported = await IOSImportBatch.StageExternalAsync("notes.rtf",
            () => { stops++; return true; }, () => stops++, _ => stops++);
        Assert.Contains("notes.rtf", Assert.Single(unsupported.Failures));
        Assert.Equal(0, stops);
    }

    [Fact]
    public async Task MixedPickerKeepsValidBooksAndReportsNamesWithoutPathsOrRawProviderMessages()
    {
        var root = Directory.CreateTempSubdirectory();
        var first = Path.Combine(root.FullName, "book.EPUB");
        var second = Path.Combine(root.CreateSubdirectory("other").FullName, "book.EPUB");
        var batch = new IOSImportBatch();
        try
        {
            File.WriteAllText(first, "one");
            File.WriteAllText(second, "two");
            foreach (var source in new[] { first, Path.Combine(root.FullName, "offline.pdf"),
                         Path.Combine(root.FullName, "notes.rtf"), null, second })
                await batch.StagePickedAsync(source, true, CancellationToken.None);
            Assert.Equal(3, batch.Failures.Count);
            Assert.Equal(new[] { "one", "two" }, batch.Files.Select(File.ReadAllText));
            Assert.All(batch.Files, path => Assert.Equal("book.EPUB", Path.GetFileName(path)));
            var result = new ImportBatchResult();
            result.Items.Add(new(batch.Files[0], true, null, null, Added: true));
            result.Items.Add(new(Path.Combine(root.FullName, "damaged.txt"), false, "private path", null));
            batch.RecordFailures(result);
            var report = batch.FailureReport();
            Assert.Equal(4, batch.Failures.Count);
            Assert.Contains("offline.pdf", report);
            Assert.Contains("notes.rtf", report);
            Assert.Contains("damaged.txt", report);
            Assert.DoesNotContain("book.EPUB", report);
            Assert.DoesNotContain(root.FullName, report);
            Assert.DoesNotContain("private path", report);
            IOSImportBatch.DeleteFiles([first, second, .. batch.Files]);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.All(batch.Files, file => Assert.False(File.Exists(file)));
        }
        finally
        {
            IOSImportBatch.DeleteFiles(batch.Files);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task MixedPickerImportsReadableBookIntoLibraryAndReleasesOnlyStagedCopies()
    {
        var root = Directory.CreateTempSubdirectory();
        var batch = new IOSImportBatch();
        try
        {
            var source = Path.Combine(root.FullName, "story.txt");
            File.WriteAllText(source, "Chapter 1\nA synthetic story for an isolated import test.");
            await batch.StagePickedAsync(Path.Combine(root.FullName, "unavailable.epub"), true, default);
            await batch.StagePickedAsync(source, true, default);
            await batch.StagePickedAsync(Path.Combine(root.FullName, "other.rtf"), true, default);
            var library = new SqliteBookLibraryService(new AppPaths(Path.Combine(root.FullName, "library")), new BookMetadataService());
            await library.InitializeAsync();
            var result = await library.ImportAsync(batch.Files);
            batch.RecordFailures(result);
            IOSImportBatch.DeleteFiles(batch.Files);
            Assert.Equal(2, batch.Failures.Count);
            Assert.Equal(1, result.AddedCount);
            var book = await library.GetBookAsync(Assert.Single(result.Items).BookId!.Value);
            Assert.NotNull(book);
            Assert.True(File.Exists(library.GetAbsoluteFilePath(Assert.Single(book.Files))));
            Assert.True(File.Exists(source));
        }
        finally
        {
            IOSImportBatch.DeleteFiles(batch.Files);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task PickerCancellationIsNotReportedAsACopyFailure()
    {
        var batch = new IOSImportBatch();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            batch.StagePickedAsync("file.txt", true, new CancellationToken(true)));
        Assert.Empty(batch.Files);
        Assert.Empty(batch.Failures);
    }

    [Fact]
    public void FailureReasonsAndRetryGuidanceUseActiveCatalogs()
    {
        foreach (var key in new[] { "未命名文件", "{0}：无法复制，请检查文件是否已下载、访问权限和剩余空间。",
                     "{0}：不支持此文件格式。", "{0}：导入失败，请检查文件是否完整。", "请仅重新选择失败的文件再试。" })
        {
            var english = MobileUiTextCatalog.Translate(key, "en-US");
            var traditional = MobileUiTextCatalog.Translate(key, "zh-Hant");
            Assert.NotNull(english);
            Assert.NotNull(traditional);
            Assert.NotEqual(english, traditional);
        }
    }
}
