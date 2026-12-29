using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CloudHistoryRowRequestsDeleteConfirmationWithoutPreview(bool canPreview) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var previews = 0;
        var confirmations = 0;
        Task Preview() { previews++; return Task.CompletedTask; }
        Task AskDelete() { confirmations++; return Task.CompletedTask; }
        var row = MainWindow.CreateCloudHistoryRow("Test version", canPreview ? Preview : null, AskDelete);
        var delete = Assert.Single(row.Children.OfType<Button>(), button => Equals(button.Content, "删除快照"));
        Assert.True(delete.IsEnabled);
        delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, confirmations);
        Assert.Equal(0, previews);
    });

    [Fact]
    public Task CloudHistoryRefreshReloadsBooksAndInvalidatesReadingMaterialsWhileDialogIsOpen() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var input = Path.Combine(scope.Paths.Root, "History.txt");
        await File.WriteAllTextAsync(input, "Synced book");
        await scope.Field<IBookLibraryService>("_library").ImportAsync([input]);
        scope.Set("_readingMaterialsDirty", false);
        scope.Set("_backupBusy", true);
        var result = new S3SyncResult(1, 1, 0, 0, 0, true);
        try
        {
            await scope.Call<Task>("RefreshAfterS3SyncAsync", result, CancellationToken.None, null);
            Assert.Single(scope.Window.ViewModel.Books);
            Assert.True(scope.Field<bool>("_readingMaterialsDirty"));
            Assert.Same(result, scope.Field<S3SyncResult>("_lastS3SyncResult"));
        }
        finally { scope.Set("_backupBusy", false); }
    });
}
