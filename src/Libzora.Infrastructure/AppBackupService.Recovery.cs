using System.Text.Json;

namespace Libzora.Infrastructure;

public sealed partial class AppBackupService
{
    internal const string ImportJournalFileName = "import-journal.json";
    private const string AppSettingsPath = "app-settings.json";
    private static readonly string[] ManagedImportPaths =
        ["library", "covers", ReadingMaterialCoversDirectory, "trash", AiSettingsPath, KindleEmailSettingsPath, S3SyncSettingsPath, AppSettingsPath];

    private static IEnumerable<string> ReplacementPaths(ImportJournal journal) => ManagedImportPaths.Where(name => name switch
    {
        ReadingMaterialCoversDirectory => journal.ReplaceReadingMaterialCovers,
        AiSettingsPath or KindleEmailSettingsPath => !journal.PreserveConnections,
        S3SyncSettingsPath => !journal.PreserveConnections && !journal.PreserveSyncSettings,
        AppSettingsPath => journal.ReplaceAppSettings,
        _ => true
    });

    internal enum ImportPhase { Preparing, Replacing, Committed, Restored }

    internal sealed class ImportJournal
    {
        public int Version { get; set; } = 1;
        public ImportPhase Phase { get; set; }
        public string StagingDirectory { get; set; } = "";
        public List<string> OriginalPaths { get; set; } = [];
        // Missing in journals created before reading-material covers were managed.
        public bool ReplaceReadingMaterialCovers { get; set; }
        // Absent in older journals, which never touched app-settings.json.
        public bool ReplaceAppSettings { get; set; }
        public bool PreserveConnections { get; set; }
        public bool PreserveSyncSettings { get; set; }
        public string? PreviousBaselineResetMarker { get; set; }
    }

    // Call under AppDataProcessLock, before opening or migrating the live DB.
    internal static async Task RecoverPendingImportsAsync(AppPaths paths, CancellationToken token)
    {
        if (!Directory.Exists(paths.Data)) return;
        foreach (var root in Directory.GetDirectories(paths.Data, ".libzora-rollback-*"))
        {
            ValidateWorkingDirectory(paths, root, ".libzora-rollback-");
            var journalPath = Path.Combine(root, ImportJournalFileName);
            if (!File.Exists(journalPath)) continue; // Preserve pre-journal recovery copies.
            var journal = JsonSerializer.Deserialize<ImportJournal>(await File.ReadAllTextAsync(journalPath, token), JsonOptions)
                ?? throw new InvalidDataException($"Invalid backup import recovery journal: {root}");
            if (journal.Version != 1 || !Enum.IsDefined(journal.Phase)
                || string.IsNullOrWhiteSpace(journal.StagingDirectory)
                || journal.OriginalPaths is null || journal.OriginalPaths.Except(ManagedImportPaths).Any())
                throw new InvalidDataException($"Invalid backup import recovery journal: {root}");
            var staging = Path.Combine(paths.Data, journal.StagingDirectory);
            ValidateWorkingDirectory(paths, staging, ".libzora-import-");
            if (journal.Phase == ImportPhase.Replacing)
                await RestoreImportAsync(paths, root, journal, token);
            if (journal.Phase != ImportPhase.Committed)
                RestoreBaselineResetMarker(paths, journal);
            TryDeleteDirectory(staging);
            TryDeleteDirectory(root);
        }
    }

    private static async Task WriteImportJournalAsync(string root, ImportJournal journal, CancellationToken token)
    {
        var path = Path.Combine(root, ImportJournalFileName);
        var temporary = path + ".tmp";
        await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(output, journal, JsonOptions, token);
            await output.FlushAsync(token);
            output.Flush(flushToDisk: true);
        }
        SettingsFile.Publish(temporary, path);
    }

    private static async Task RestoreImportAsync(AppPaths paths, string root, ImportJournal journal, CancellationToken token)
    {
        ValidateWorkingDirectory(paths, root, ".libzora-rollback-");
        var database = Path.Combine(root, "libzora.db");
        if (!File.Exists(database)) throw new IOException($"Backup recovery database is missing: {root}");
        foreach (var name in ReplacementPaths(journal))
        {
            token.ThrowIfCancellationRequested();
            var backup = Path.Combine(root, name);
            var target = Path.Combine(paths.Data, name);
            if (PathExists(backup))
            {
                RejectReparsePoints(target);
                DeletePath(target);
                // Keep recovery originals until the entire rollback commits,
                // so another interruption can safely repeat the copy.
                await CopyRecoveryPathAsync(backup, target, token);
                if (name == AppSettingsPath) File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(backup));
            }
            else if (!journal.OriginalPaths.Contains(name))
            {
                RejectReparsePoints(target);
                DeletePath(target);
            }
        }
        await CopyDatabaseAsync(database, paths.Database, token);
        RestoreBaselineResetMarker(paths, journal);
        journal.Phase = ImportPhase.Restored;
        await WriteImportJournalAsync(root, journal, token);
    }

    private static async Task CopyRecoveryPathAsync(string source, string target, CancellationToken token)
    {
        RejectReparsePoints(source);
        if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, token);
            await output.FlushAsync(token);
            output.Flush(flushToDisk: true);
            return;
        }
        Directory.CreateDirectory(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
            await CopyRecoveryPathAsync(path, Path.Combine(target, Path.GetFileName(path)), token);
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void RestoreBaselineResetMarker(AppPaths paths, ImportJournal journal)
    {
        var marker = Path.Combine(paths.Data, PendingSyncBaselineResetFileName);
        if (journal.PreviousBaselineResetMarker is { } previous) File.WriteAllText(marker, previous);
        else File.Delete(marker);
    }

    private static void ValidateWorkingDirectory(AppPaths paths, string directory, string prefix)
    {
        var full = Path.GetFullPath(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(paths.Data), comparison)
            || !name.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(name[prefix.Length..], "N", out _))
            throw new InvalidDataException("Backup recovery path is outside the managed working directory.");
        RejectReparsePoints(full);
    }

    private static void RejectReparsePoints(string path)
    {
        if (!PathExists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing to follow a reparse point during backup recovery: {path}");
        if (Directory.Exists(path))
            foreach (var child in Directory.EnumerateFileSystemEntries(path)) RejectReparsePoints(child);
    }
}
