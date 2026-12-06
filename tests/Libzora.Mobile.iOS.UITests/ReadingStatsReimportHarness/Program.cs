using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Microsoft.Data.Sqlite;

if (args.Length != 3) throw new ArgumentException("Usage: harness <isolated-root> <covered-public-domain-epub> <new-evidence-directory>");
var paths = new AppPaths(Path.GetFullPath(args[0]));
if (!File.Exists(Path.Combine(paths.Root, ".reader-stats-reimport-fixture")))
    throw new InvalidOperationException("Only a marked, isolated statistics fixture may be modified.");
var output = Path.GetFullPath(args[2]);
if (Directory.Exists(output)) throw new InvalidOperationException("Evidence directory must be new.");
Directory.CreateDirectory(output);
var library = new SqliteBookLibraryService(paths, new BookMetadataService());
var reader = new ReaderDataService(paths);
await library.InitializeAsync();
await reader.InitializeAsync();
await Backup("fixture-original.db");
await reader.ResetReadingDataAsync();
var samples = await library.SearchAsync();
for (var index = 0; index < samples.Count; index++)
    await reader.AddReadingTimeAsync(samples[index].Id, samples[index].Files[0].Id, 600 - index * 60, 20, 1, 4, 120);
var result = await library.ImportAsync([args[1]]);
var original = await library.GetBookAsync(result.Items.Single().BookId!.Value)
    ?? throw new InvalidDataException("The original import failed.");
const string title = "卡蜜拉 · 重导入回归";
original.Title = title;
await library.UpdateMetadataAsync(original);
await reader.AddReadingTimeAsync(original.Id, original.Files[0].Id, 1200, 25, 1, 4, 300);
await Backup("before-delete.db");
await library.DeleteAsync(original.Id);
await Backup("after-delete.db");
result = await library.ImportAsync([args[1]]);
var imported = await library.GetBookAsync(result.Items.Single().BookId!.Value)
    ?? throw new InvalidDataException("The reimport failed.");
imported.Title = title;
await library.UpdateMetadataAsync(imported);
await reader.AddReadingTimeAsync(imported.Id, imported.Files[0].Id, 1080, 50, 2, 4, 480);
await library.DeleteAsync(samples[0].Id); // A genuinely absent book must stay marked as removed.
var dashboard = await reader.GetReadingDashboardAsync();
var merged = dashboard.Books.Single(book => book.BookId == imported.Id);
if (merged.CumulativeSeconds != 2280 || merged.ListeningSeconds != 780 || !merged.IsInLibrary
    || dashboard.Books.Any(book => book.BookId == original.Id))
    throw new InvalidDataException("Historical reading/listening time did not resolve to the reimported book.");
await Backup("reimport-two-original-components.db");
await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
{
    originalBookId = original.Id, originalFileId = original.Files[0].Id,
    reimportedBookId = imported.Id, reimportedFileId = imported.Files[0].Id,
    sameFingerprint = original.Files[0].Sha256 == imported.Files[0].Sha256,
    merged.CumulativeSeconds, merged.ListeningSeconds, merged.IsInLibrary,
    removedBooks = dashboard.Books.Count(book => !book.IsInLibrary)
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine("REIMPORT_PASS: one current row, 2280 active seconds, 780 listening seconds; original components and backups retained.");

async Task Backup(string name)
{
    await using var source = new SqliteConnection($"Data Source={paths.Database}");
    await source.OpenAsync();
    await using var target = new SqliteConnection($"Data Source={Path.Combine(output, name)}");
    await target.OpenAsync();
    source.BackupDatabase(target);
}
