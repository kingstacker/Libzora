using System.IO.Compression;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Libzora.Tests;

public sealed class ReadingStatsReimportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReimportResolvesHistoricalReadingAndListeningWithoutChangingStoredComponents(bool purge)
    {
        await using var fixture = await Fixture.Create();
        var original = await fixture.Import();
        await fixture.Reader.AddReadingTimeAsync(original.Id, original.Files[0].Id, 1200, 25, 1, 4, 300);
        await fixture.Library.DeleteAsync(original.Id);
        Assert.False(Assert.Single((await fixture.Reader.GetReadingDashboardAsync()).MostReadBooks).IsInLibrary);
        if (purge) await fixture.Library.PurgeTrashItemAsync(Assert.Single(await fixture.Library.GetTrashItemsAsync()).Id);
        var retained = await fixture.Snapshot();
        var imported = await fixture.Import();
        Assert.NotEqual(original.Id, imported.Id);
        Assert.NotEqual(original.Files[0].Id, imported.Files[0].Id);
        Assert.Equal(original.Files[0].Sha256, imported.Files[0].Sha256);
        var inherited = (await fixture.Reader.GetReadingStatsAsync(imported.Files[0].Id))!;
        Assert.Equal(imported.Id, inherited.BookId);
        Assert.Equal(imported.Files[0].Id, inherited.BookFileId);
        Assert.Equal(1200, inherited.CumulativeSeconds);
        Assert.Equal(300, inherited.ListeningSeconds);
        Assert.Equal(retained, await fixture.Snapshot()); // The rebind is read-only.

        await fixture.Reader.AddReadingTimeAsync(imported.Id, imported.Files[0].Id, 1080, 50, 2, 4, 480);
        var dashboard = await fixture.Reader.GetReadingDashboardAsync();
        var row = Assert.Single(dashboard.MostReadBooks);
        Assert.True(row.IsInLibrary);
        Assert.Equal(imported.Id, row.BookId);
        Assert.Equal(imported.Authors, row.Author);
        Assert.Equal(imported.Files[0].Id, row.BookFileId);
        Assert.Equal(2280, row.CumulativeSeconds);
        Assert.Equal(780, row.ListeningSeconds);
        Assert.Equal(50, row.ProgressPercent);
        Assert.Equal(2280, dashboard.DailyReading.Sum(day => day.ActiveSeconds));
        Assert.Equal(780, dashboard.DailyReading.Sum(day => day.ListeningSeconds));
        Assert.Equal(2280, (await fixture.Reader.GetReadingStatsAsync(imported.Files[0].Id))!.CumulativeSeconds);

        // An absolute round trip must not count inherited time again.
        var total = (await fixture.Reader.GetReadingStatsAsync(imported.Files[0].Id))!;
        await fixture.Reader.SaveReadingStatsAsync(total);
        await fixture.Reader.SaveReadingStatsAsync(total);
        Assert.Equal(2280, (await fixture.Reader.GetReadingDashboardAsync()).TotalSeconds);
        await fixture.Reader.InitializeAsync();
        Assert.Equal(2280, (await fixture.Reader.GetReadingDashboardAsync()).TotalSeconds);
        await fixture.Library.DeleteAsync(imported.Id);
        var removed = Assert.Single((await fixture.Reader.GetReadingDashboardAsync()).MostReadBooks);
        Assert.False(removed.IsInLibrary);
        Assert.Equal(2280, removed.CumulativeSeconds);
        var third = await fixture.Import();
        Assert.Equal(2280, (await fixture.Reader.GetReadingStatsAsync(third.Files[0].Id))!.CumulativeSeconds);
        Assert.True(Assert.Single((await fixture.Reader.GetReadingDashboardAsync()).Books).IsInLibrary);
    }

    [Fact]
    public async Task SameTitleAndAuthorButDifferentContentDoesNotMerge()
    {
        await using var fixture = await Fixture.Create();
        var original = await fixture.Import();
        await fixture.Reader.AddReadingTimeAsync(original.Id, original.Files[0].Id, 1200, 25, 1, 4);
        await fixture.Library.DeleteAsync(original.Id);
        fixture.WriteBook("A different edition.");
        var other = await fixture.Import();
        await fixture.Reader.AddReadingTimeAsync(other.Id, other.Files[0].Id, 1080, 50, 2, 4);
        var dashboard = await fixture.Reader.GetReadingDashboardAsync();
        Assert.Equal(2, dashboard.Books.Count);
        Assert.False(dashboard.Books.Single(row => row.BookId == original.Id).IsInLibrary);
        Assert.True(dashboard.Books.Single(row => row.BookId == other.Id).IsInLibrary);
        Assert.Equal(2280, dashboard.TotalSeconds);
    }

    [Fact]
    public async Task OldTrashBackfillsFingerprintAndMissingFingerprintNeverGuessesByTitle()
    {
        await using var fixture = await Fixture.Create();
        var original = await fixture.Import();
        await fixture.Reader.AddReadingTimeAsync(original.Id, original.Files[0].Id, 1200, 25, 1, 4, 300);
        await fixture.Library.DeleteAsync(original.Id);
        await fixture.Execute("UPDATE ReaderReadingHistory SET Sha256='';");
        await fixture.Reader.InitializeAsync(); // Legacy trash JSON supplies the old file hash.
        var imported = await fixture.Import();
        Assert.Equal(1200, Assert.Single((await fixture.Reader.GetReadingDashboardAsync()).Books).CumulativeSeconds);
        await fixture.Execute("UPDATE ReaderReadingHistory SET Sha256=''; DELETE FROM LibraryTrash;");
        await fixture.Reader.AddReadingTimeAsync(imported.Id, imported.Files[0].Id, 60, 30, 1, 4);
        await fixture.Reader.InitializeAsync();
        var dashboard = await fixture.Reader.GetReadingDashboardAsync();
        Assert.Equal(2, dashboard.Books.Count);
        Assert.Equal(1260, dashboard.TotalSeconds); // Unknown identity keeps, never drops, history.
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-sha256")]
    public async Task EmptyOrInvalidFingerprintsDoNotMergeUnrelatedFiles(string fingerprint)
    {
        await using var fixture = await Fixture.Create();
        var original = await fixture.Import();
        await fixture.Reader.AddReadingTimeAsync(original.Id, original.Files[0].Id, 1200, 25, 1, 4);
        await fixture.Library.DeleteAsync(original.Id);
        var imported = await fixture.Import();
        await fixture.Reader.AddReadingTimeAsync(imported.Id, imported.Files[0].Id, 60, 30, 1, 4);
        await fixture.Execute($"UPDATE ReaderReadingHistory SET Sha256='{fingerprint}'; UPDATE BookFiles SET Sha256='{fingerprint}';");
        Assert.Equal(2, (await fixture.Reader.GetReadingDashboardAsync()).Books.Count);
        Assert.Equal(60, (await fixture.Reader.GetReadingStatsAsync(imported.Files[0].Id))!.CumulativeSeconds);
    }

    private sealed class Fixture(string root, AppPaths paths, SqliteBookLibraryService library, ReaderDataService reader) : IAsyncDisposable
    {
        public SqliteBookLibraryService Library => library;
        public ReaderDataService Reader => reader;
        private string Source => Path.Combine(root, "book.epub");
        public static async Task<Fixture> Create()
        {
            var root = TestHelpers.CreateTempDirectory();
            var paths = new AppPaths(Path.Combine(root, "app"));
            var library = new SqliteBookLibraryService(paths, new BookMetadataService());
            await library.InitializeAsync();
            var reader = new ReaderDataService(paths);
            await reader.InitializeAsync();
            var fixture = new Fixture(root, paths, library, reader);
            fixture.WriteBook("Original edition.");
            return fixture;
        }
        public void WriteBook(string content)
        {
            using var archive = new ZipArchive(File.Create(Source), ZipArchiveMode.Create);
            TestHelpers.AddZipEntry(archive, "mimetype", "application/epub+zip");
            TestHelpers.AddZipEntry(archive, "META-INF/container.xml", """
                <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="book.opf"/></rootfiles></container>
                """);
            TestHelpers.AddZipEntry(archive, "book.opf", """
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>Reimport test</dc:title><dc:creator>Author</dc:creator></metadata><manifest><item id="body" href="body.xhtml" media-type="application/xhtml+xml"/></manifest><spine><itemref idref="body"/></spine></package>
                """);
            TestHelpers.AddZipEntry(archive, "body.xhtml", $"<html xmlns=\"http://www.w3.org/1999/xhtml\"><body><p>{content}</p></body></html>");
        }
        public async Task<Book> Import()
        {
            var result = await library.ImportAsync([Source]);
            Assert.True(Assert.Single(result.Items).Succeeded);
            return Assert.Single(await library.SearchAsync());
        }
        public async Task<string> Snapshot()
        {
            await using var connection = new SqliteConnection($"Data Source={paths.Database}");
            await connection.OpenAsync();
            var rows = new List<string>();
            foreach (var table in new[] { "ReaderReadingStats", "ReaderReadingSessions", "S3SyncReadingTimeCounters", "S3SyncReadingDayCounters" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM {table} ORDER BY 1,2;";
                await using var data = await command.ExecuteReaderAsync();
                while (await data.ReadAsync()) rows.Add(table + JsonSerializer.Serialize(Enumerable.Range(0, data.FieldCount).Select(data.GetValue)));
            }
            return string.Join('\n', rows);
        }
        public async Task Execute(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={paths.Database}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            TestHelpers.TryDelete(root);
            return ValueTask.CompletedTask;
        }
    }
}
