using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public Task ReadingDataResetSettings_RequireConfirmationAndKeepBookmarksAndNotes(string language) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        ((Libzora.App)Application.Current!).ApplyLanguage(language);
        var (_, file) = await SeedSettingsReadingResetAsync(scope);
        var reader = scope.Field<ReaderDataService>("_readerData");
        await scope.Call<Task>("RefreshReadingDashboardAsync");
        Assert.Single(scope.Window.DashboardRecentItems);
        scope.Window.Width = 1024;
        scope.Window.Height = 768;
        scope.Call("SettingsButton_Click", null, new RoutedEventArgs());
        scope.Call("ShowSettingsSection", "Data");
        await Render();
        var resetButton = scope.Get<Button>("ResetReadingDataButton");
        Assert.Equal(language == "en-US" ? "Reset reading data" : "重置阅读数据", resetButton.Content);
        AssertWithinWindow(resetButton, scope.Window);
        Capture(scope.Window, $"{language}-reading-data-reset-settings");

        var cancel = scope.Call<Task>("ResetReadingDataFromSettingsAsync");
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        await Render();
        Assert.False(cancel.IsCompleted);
        Assert.False(resetButton.IsEnabled);
        Assert.True(scope.Get<Button>("ConfirmationCancelButton").IsFocused);
        AssertWithinWindow(scope.Get<Button>("ConfirmationOkButton"), scope.Window);
        AssertWithinWindow(scope.Get<Button>("ConfirmationCancelButton"), scope.Window);
        Assert.Contains(language == "en-US" ? "bookmarks" : "书签", scope.Get<TextBlock>("ConfirmationMessageText").Text!);
        Capture(scope.Window, $"{language}-reading-data-reset-confirmation");
        await scope.Call<Task>("ResetReadingDataFromSettingsAsync");
        Assert.False(cancel.IsCompleted);
        Assert.Equal(120, (await reader.GetReadingStatsAsync(file))!.CumulativeSeconds);
        scope.Get<Button>("ConfirmationCancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await cancel.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(resetButton.IsEnabled);
        Assert.Equal(60, (await reader.GetProgressAsync(file))!.ProgressPercent);
        Assert.Equal(120, (await reader.GetReadingStatsAsync(file))!.CumulativeSeconds);

        var changeVersion = scope.Field<LocalSyncChanges>("_localSyncChanges").CaptureVersion();
        var confirm = scope.Call<Task>("ResetReadingDataFromSettingsAsync");
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        scope.Get<Button>("ConfirmationOkButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await confirm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await reader.GetProgressAsync(file));
        Assert.Null(await reader.GetReadingStatsAsync(file));
        Assert.Single(await reader.GetBookmarksAsync(file));
        var note = Assert.Single(await reader.GetAnnotationsAsync(file));
        Assert.Equal("Retained highlight", note.SelectedText);
        Assert.Equal("Retained note", note.Note);
        Assert.NotNull(await reader.GetLayoutSettingsAsync(file));
        Assert.Equal(1, await CountSettingsResetRowsAsync(scope, "Books"));
        Assert.Equal(1, await CountSettingsResetRowsAsync(scope, "BookFiles"));
        Assert.Equal(0, await CountSettingsResetRowsAsync(scope, "ReaderReadingSessions"));
        Assert.Empty(scope.Window.DashboardRecentItems);
        Assert.Empty(scope.Window.DashboardBookTimes);
        Assert.True(scope.Get<TextBlock>("DashboardRecentEmptyText").IsVisible);
        Assert.Equal("1 / 1", scope.Get<TextBlock>("DashboardBookmarksText").Text);
        Assert.True(scope.Field<LocalSyncChanges>("_localSyncChanges").CaptureVersion() > changeVersion);
        Assert.Equal(UiText.Get("阅读统计和进度已重置。书籍、书签、划线与批注已保留。"),
            scope.Get<TextBlock>("SettingsReadingDataStatusText").Text);
        Assert.False(scope.Get<Control>("ConfirmationOverlay").IsVisible);
        Assert.True(resetButton.IsEnabled);
    });

    [Fact]
    public Task ReadingDataResetSettings_DiagnosticModeCannotSkipConfirmation() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (_, file) = await SeedSettingsReadingResetAsync(scope);
        var previous = Environment.GetEnvironmentVariable("LIBZORA_SEND_DIAG");
        try
        {
            Environment.SetEnvironmentVariable("LIBZORA_SEND_DIAG", "1");
            var reset = scope.Call<Task>("ResetReadingDataFromSettingsAsync");
            await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
            Assert.False(reset.IsCompleted);
            scope.Call("ConfirmationCancelButton_Click", null, new RoutedEventArgs());
            await reset.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(120, (await scope.Field<ReaderDataService>("_readerData").GetReadingStatsAsync(file))!.CumulativeSeconds);
        }
        finally { Environment.SetEnvironmentVariable("LIBZORA_SEND_DIAG", previous); }
    });

    [Theory]
    [InlineData("_readerIsPdf", true)]
    [InlineData("_bookOpenInProgress", 1)]
    [InlineData("_readerCloseInProgress", 1)]
    [InlineData("_s3SyncBusy", true)]
    [InlineData("_backupBusy", true)]
    [InlineData("_stage3Ready", false)]
    public Task ReadingDataResetSettings_BlocksWhileDataIsInUse(string field, object value) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (_, file) = await SeedSettingsReadingResetAsync(scope);
        var previous = scope.Field<object>(field);
        try
        {
            scope.Set(field, value);
            await scope.Call<Task>("ResetReadingDataFromSettingsAsync");
            Assert.False(scope.Get<Control>("ConfirmationOverlay").IsVisible);
            Assert.False(string.IsNullOrWhiteSpace(scope.Get<TextBlock>("SettingsReadingDataStatusText").Text));
            Assert.Equal(120, (await scope.Field<ReaderDataService>("_readerData").GetReadingStatsAsync(file))!.CumulativeSeconds);
            Assert.True(scope.Get<Button>("ResetReadingDataButton").IsEnabled);
        }
        finally { scope.Set(field, previous); }
    });

    [Fact]
    public Task ReadingDataResetSettings_RechecksReaderStateAfterConfirmation() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var (_, file) = await SeedSettingsReadingResetAsync(scope);
        var reset = scope.Call<Task>("ResetReadingDataFromSettingsAsync");
        await Until(() => scope.Get<Control>("ConfirmationOverlay").IsVisible);
        try
        {
            scope.Set("_readerIsPdf", true);
            scope.Call("ConfirmationOkButton_Click", null, new RoutedEventArgs());
            await reset.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(120, (await scope.Field<ReaderDataService>("_readerData").GetReadingStatsAsync(file))!.CumulativeSeconds);
            Assert.Equal(UiText.Get("请先关闭阅读器并返回书库，再重置阅读数据。"), scope.Get<TextBlock>("SettingsReadingDataStatusText").Text);
        }
        finally { scope.Set("_readerIsPdf", false); }
    });

    [Fact]
    public Task ReadingDataResetSettings_BookOpeningBlockedDuringLocalReset() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Set("_readingDataResetBusy", true);
        try
        {
            var card = new BookCardViewModel(new Book { Id = Guid.NewGuid(), Title = "Blocked during reset" }, scope.Paths.Data);
            await scope.Call<Task>("OpenBookAsync", card, null, true);
            Assert.Equal(0, scope.Field<int>("_bookOpenInProgress"));
            Assert.False(scope.Get<Control>("ReaderRoot").IsVisible);
            Assert.False(scope.Get<Control>("MessageOverlay").IsVisible);
            Assert.Equal(UiText.Get("阅读数据正在重置，请稍后再打开书籍。"), scope.Get<TextBlock>("TaskStatusText").Text);
        }
        finally
        {
            scope.Set("_readingDataResetBusy", false);
        }
    });

    [Fact]
    public Task ReadingDataResetSettings_LocalBookOpensImmediatelyDuringSync() => Run(async () =>
    {
        var factory = new PortablePdfFactory();
        await using var scope = await TestWindow.Create(readerHostFactory: factory);
        var path = PdfFixture.Write(scope.Paths.ReaderCache);
        var library = scope.Field<IBookLibraryService>("_library");
        await library.ImportAsync([path]);
        await scope.Call<Task>("RefreshLibraryDataAsync", CancellationToken.None);
        var card = Assert.Single(scope.Window.ViewModel.Books);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Set("_s3SyncBusy", true);
        scope.Set("_s3SyncCompletion", completion);
        try
        {
            var opening = scope.Call<Task>("OpenBookAsync", card, null, true);
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(scope.Get<Control>("ReaderRoot").IsVisible);
            Assert.True(scope.Field<bool>("_s3SyncBusy"));
            Assert.False(completion.Task.IsCompleted);
            Assert.Equal(0, scope.Field<int>("_bookOpenInProgress"));
        }
        finally
        {
            scope.Set("_s3SyncBusy", false);
            scope.Set("_s3SyncCompletion", null);
            completion.TrySetResult(true);
        }
    });

    [Fact]
    public Task ReadingDataResetSettings_RemoteResetWhileBookOpenResetsReaderAndSkipsStaleSave() => Run(async () =>
    {
        var factory = new PortablePdfFactory();
        await using var scope = await TestWindow.Create(readerHostFactory: factory);
        var path = PdfFixture.Write(scope.Paths.ReaderCache);
        var library = scope.Field<IBookLibraryService>("_library");
        await library.ImportAsync([path]);
        await scope.Call<Task>("RefreshLibraryDataAsync", CancellationToken.None);
        var card = Assert.Single(scope.Window.ViewModel.Books);
        var file = Assert.Single(card.Book.Files);
        var reader = scope.Field<ReaderDataService>("_readerData");
        await reader.SaveProgressAsync(new ReaderProgressRow(
            card.Book.Id, file.Id, "pdf:page:2", null, 1, 0, 100, 0, DateTimeOffset.UtcNow));
        await reader.AddReadingTimeAsync(card.Book.Id, file.Id, 120, 100, 1, 2);

        scope.Set("_s3SyncBusy", true);
        try
        {
            await scope.Call<Task>("OpenBookAsync", card, null, true);
            Assert.True(scope.Get<Control>("ReaderRoot").IsVisible);
            Assert.Equal(2, scope.Field<int>("_readerPdfPage"));

            // Simulate a remote reading-data reset applied by the in-flight sync.
            await reader.ResetReadingDataAsync();
            await scope.Call<Task>("RefreshOpenReaderAfterS3SyncAsync");
            await Render();

            Assert.Equal(1, scope.Field<int>("_readerPdfPage"));
            Assert.False(scope.Field<ReaderWordSession>("_readerWords").HasPace);
            await reader.RecordReadingWordsAsync(card.Book.Id, file.Id, 300, 60_000, readingEpoch: null, guardReset: true);
            Assert.Equal(0, (await reader.GetReadingPaceAsync()).TotalWords);
            Assert.True(scope.Field<bool>("_readerSuppressProgressSaveAfterRemoteReset"));

            // Closing without reading further must not write a stale progress row into the new generation.
            await scope.Call<Task>("CloseReaderCoreAsync", false, true);
            Assert.False(scope.Get<Control>("ReaderRoot").IsVisible);
            Assert.Null(await reader.GetProgressAsync(file.Id));
        }
        finally
        {
            scope.Set("_s3SyncBusy", false);
        }
    });

    [Fact]
    public Task ReadingDataResetSettings_RemoteDeletionWhileBookOpenClosesReaderWithoutSaving() => Run(async () =>
    {
        var factory = new PortablePdfFactory();
        await using var scope = await TestWindow.Create(readerHostFactory: factory);
        var path = PdfFixture.Write(scope.Paths.ReaderCache);
        var library = scope.Field<IBookLibraryService>("_library");
        await library.ImportAsync([path]);
        await scope.Call<Task>("RefreshLibraryDataAsync", CancellationToken.None);
        var card = Assert.Single(scope.Window.ViewModel.Books);
        var file = Assert.Single(card.Book.Files);
        var reader = scope.Field<ReaderDataService>("_readerData");

        scope.Set("_s3SyncBusy", true);
        try
        {
            await scope.Call<Task>("OpenBookAsync", card, null, true);
            Assert.True(scope.Get<Control>("ReaderRoot").IsVisible);

            // Simulate remote sync removing the book from the library and clearing its progress.
            await library.DeleteAsync(card.Book.Id);
            await reader.ResetReadingDataAsync();
            await scope.Call<Task>("RefreshOpenReaderAfterS3SyncAsync");
            await Render();

            Assert.False(scope.Get<Control>("ReaderRoot").IsVisible);
            Assert.True(scope.Get<Control>("LibraryRoot").IsVisible);
            Assert.Equal(UiText.Get("《{0}》已在其他设备上移除，已返回书库。", card.Title),
                scope.Get<TextBlock>("TaskStatusText").Text);
            Assert.Null(await reader.GetProgressAsync(file.Id));
        }
        finally
        {
            scope.Set("_s3SyncBusy", false);
        }
    });

    [Fact]
    public Task ReadingDataResetSettings_CloudOnlyBookDuringSyncShowsWaitingTransitionAndCancelsWithEscape() => Run(async () =>
    {
        var sync = new PortableSyncService();
        var pendingDownload = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.PendingDownload = pendingDownload.Task;
        var profile = new S3SyncSettings
        {
            Provider = SyncProvider.WebDav,
            ProviderChosenByUser = true,
            WebDavEndpoint = "https://fixture.invalid",
            EncryptionKey = Guid.NewGuid().ToString("N"),
            Enabled = true
        };
        sync.StoredSettings = new("test-device", profile);

        await using var scope = await TestWindow.Create(syncService: sync);
        scope.Window.Width = 1024;
        scope.Window.Height = 768;
        await Render();

        var (_, fileId) = await SeedSettingsReadingResetAsync(scope);
        await scope.Call<Task>("RefreshLibraryDataAsync", CancellationToken.None);
        var card = Assert.Single(scope.Window.ViewModel.Books);
        Assert.Contains(card.Book.Files, candidate => candidate.Id == fileId);

        scope.Set("_appSettings", scope.Field<AppSettings>("_appSettings") with { NetworkEnabled = true });
        scope.Set("_s3SyncStoredSettings", sync.StoredSettings);
        using var syncCts = new CancellationTokenSource();
        scope.Set("_s3SyncBusy", true);
        scope.Set("_s3SyncCancellation", syncCts);
        try
        {
            var opening = scope.Call<Task>("OpenBookAsync", card, null, true);
            await Until(() => scope.Field<int>("_bookOpenInProgress") > 0
                && scope.Get<Control>("ReaderOpenTransitionLayer").IsVisible);

            Assert.Equal(UiText.Get("正在等待云端同步完成…"),
                scope.Get<TextBlock>("ReaderOpenTransitionLoadingText").Text);
            Assert.True(scope.Get<ProgressBar>("ReaderOpenTransitionProgressBar").IsIndeterminate);

            scope.Call("MainWindow_GlobalKeyDown", scope.Window, new KeyEventArgs { Key = Key.Escape });
            await opening.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(scope.Get<Control>("ReaderOpenTransitionLayer").IsVisible);
            Assert.False(scope.Get<Control>("ReaderRoot").IsVisible);
            Assert.Equal(0, scope.Field<int>("_bookOpenInProgress"));
            Assert.Equal(UiText.Get("已取消打开书籍。"), scope.Get<TextBlock>("TaskStatusText").Text);
            Assert.False(syncCts.IsCancellationRequested);
        }
        finally
        {
            scope.Set("_s3SyncBusy", false);
            scope.Set("_s3SyncCancellation", null);
            pendingDownload.TrySetCanceled();
        }
    });

    [Theory]
    [InlineData("_bookOpenInProgress")]
    [InlineData("_readerCloseInProgress")]
    public Task ReadingDataResetSettings_SyncCannotStartDuringReaderPersistence(string field) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        scope.Set("_appSettings", scope.Field<AppSettings>("_appSettings") with { NetworkEnabled = true });
        scope.Set(field, 1);
        try
        {
            Assert.False(await scope.Call<Task<bool>>("RunS3SyncAsync", true, CancellationToken.None));
            Assert.False(scope.Field<bool>("_s3SyncBusy"));
        }
        finally { scope.Set(field, 0); }
    });

    private static async Task<(Guid BookId, Guid FileId)> SeedSettingsReadingResetAsync(TestWindow scope)
    {
        var book = Guid.NewGuid();
        var file = Guid.NewGuid();
        await using (var connection = new SqliteConnection($"Data Source={scope.Paths.Database}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Books (Id, Title, Authors, CreatedAt, UpdatedAt)
                    VALUES ($book, 'Reading reset test', 'Author', $time, $time);
                INSERT INTO BookFiles (Id, BookId, Format, RelativePath, Size, Sha256)
                    VALUES ($file, $book, 'pdf', 'library/reading-reset.pdf', 1, $hash);
                """;
            command.Parameters.AddWithValue("$book", book.ToString());
            command.Parameters.AddWithValue("$file", file.ToString());
            command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$hash", new string('c', 64));
            await command.ExecuteNonQueryAsync();
        }
        var reader = scope.Field<ReaderDataService>("_readerData");
        await reader.AddReadingTimeAsync(book, file, 120, 60, 6, 10);
        await reader.SaveProgressAsync(new ReaderProgressRow(book, file, "page:6", null, 6, 0, 60, 0, DateTimeOffset.UtcNow));
        await reader.SaveBookmarkAsync(new ReaderBookmark { BookId = book, BookFileId = file, ChapterPath = "page:6", Title = "Retained bookmark" });
        await reader.SaveAnnotationAsync(new ReaderAnnotation
        {
            BookId = book, BookFileId = file, ChapterPath = "page:6", SelectedText = "Retained highlight",
            StartOffset = 0, EndOffset = 18, Note = "Retained note"
        });
        await reader.SaveLayoutSettingsAsync(book, file, new ReaderLayoutSettings { FontScale = 1.2 });
        return (book, file);
    }

    private static async Task<long> CountSettingsResetRowsAsync(TestWindow scope, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={scope.Paths.Database}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
