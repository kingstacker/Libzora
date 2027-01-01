using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task BookCardUsesWholeUploadPlanAndKeepsDownloadProgressSeparate() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        await SeedLayoutLibrary(scope);
        var card = scope.Window.ViewModel.Books[0];
        var id = card.Book.Id;
        scope.Window.ApplyBookSyncProgress(new(S3SyncFileStage.Checked, 0, 2, "first.epub", 100, id, 100, 100)
            { BookUploadRatio = 0.25 });
        scope.Window.ApplyBookSyncProgress(new(S3SyncFileStage.Encrypting, 1, 2, "second.pdf", 0, id, 0, 300));
        Assert.Equal(0.25, card.EffectiveSyncTransferProgress);
        Assert.False(card.EffectiveSyncTransferIsDownload);
        Assert.False(scope.Window.ViewModel.Books[1].HasSyncTransferProgress);
        scope.Window.ApplyBookSyncProgress(new(S3SyncFileStage.Checked, 1, 2, BookId: id) { BookUploadRatio = 1 });
        Assert.Equal(1d, card.EffectiveSyncTransferProgress);
        scope.Window.ApplyBookSyncProgress(new(S3SyncFileStage.Downloading, 0, 1, BookId: id, CompletedBytes: 40, TotalBytes: 100));
        Assert.Equal(0.4, card.EffectiveSyncTransferProgress);
        Assert.True(card.EffectiveSyncTransferIsDownload);
    });

    [Fact]
    public Task TrashDoesNotPromiseSpaceOnS3OrWebDav() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        await SeedLayoutLibrary(scope);
        var library = scope.Field<IBookLibraryService>("_library");
        await library.DeleteAsync(scope.Window.ViewModel.Books[0].Book.Id);
        await library.PurgeTrashItemAsync(Assert.Single(await library.GetTrashItemsAsync()).Id);
        var stored = scope.Field<S3SyncStoredSettings>("_s3SyncStoredSettings");
        foreach (var provider in new[] { SyncProvider.S3, SyncProvider.WebDav })
        {
            scope.Set("_s3SyncStoredSettings", stored with
            {
                Settings = stored.Settings with { Enabled = true, ProviderChosenByUser = true, Provider = provider }
            });
            await scope.Call<Task>("RefreshTrashItemsAsync");
            Assert.Equal(UiText.Get("当前云存储不支持安全回收，已保留远端文件；清空回收站不会释放这部分云端空间。"),
                scope.Get<TextBlock>("LibraryTrashStatusText").Text);
        }
    });
}
