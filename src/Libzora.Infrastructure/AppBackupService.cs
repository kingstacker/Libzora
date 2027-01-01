using System.IO.Compression;
using System.Text.Json;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

/// <summary>The failed import could not be rolled back; startup recovery must run before more writes.</summary>
public sealed class AppBackupRollbackException(string message, Exception innerException) : IOException(message, innerException);

/// <summary>Do not include book titles, file paths or hashes in error reports.</summary>
public sealed class IncompleteBookBackupException(int fileCount, bool restoring) : IOException(
    UiText.Get(restoring ? RestoreMessage : ExportMessage, fileCount))
{
    public const string RestoreMessage = "备份中的书籍文件或清单不完整，当前书库未更改。请换用完整备份。";
    public const string ExportMessage = "有 {0} 个书籍文件缺失或校验失败。请开启“同步时下载书籍文件”并同步，或重新导入原书后再备份。";
    public int FileCount { get; } = fileCount;
}

/// <summary>Backup progress for a progress bar; fraction is 0..1, with optional byte counts.</summary>
public sealed record AppBackupProgress(
    double Fraction,
    string Message,
    long? CompletedBytes = null,
    long? TotalBytes = null,
    bool IsIndeterminate = false);

/// <summary>
/// Creates and restores a portable Libzora backup package, encrypted with the local sync key.
///
/// The package deliberately contains only non-secret settings. API keys, sync
/// credentials, the client-side encryption key and SMTP passwords stay
/// protected by the platform on the current machine and are never written to an
/// export file.
/// </summary>
public sealed partial class AppBackupService
{
    public const string FileExtension = ".libzora";

    private const string ManifestEntryName = "manifest.json";
    private const string DatabaseEntryName = "database/libzora.db";
    private const string DatabaseWalEntryName = "database/libzora.db-wal";
    private const string DatabaseShmEntryName = "database/libzora.db-shm";
    private const string SettingsEntryName = "settings/settings.json";
    private const string ReadingMaterialCoversDirectory = "reading-material-covers";
    private const int CurrentFormatVersion = 1;
    private const string BackupFormat = "LibzoraBackup";
    private const string AiSettingsPath = "ai-settings.json";
    private const string KindleEmailSettingsPath = "kindle-email-settings.json";
    private const string S3SyncSettingsPath = "s3-sync-settings.json";
    internal const string PendingSyncBaselineResetFileName = ".libzora-sync-baseline-reset";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppPaths _paths;
    private readonly AiSettingsStore _aiSettingsStore;
    private readonly KindleEmailSettingsStore _kindleEmailSettingsStore;
    private readonly S3SyncSettingsStore _s3SyncSettingsStore;

    private readonly bool _accountScopedSync;

    public AppBackupService(AppPaths paths, ISecretProtector protector, AccountRegion? syncRegion = null)
    {
        _paths = paths;
        _aiSettingsStore = new AiSettingsStore(paths, protector);
        _kindleEmailSettingsStore = new KindleEmailSettingsStore(paths, protector);
        _accountScopedSync = syncRegion.HasValue;
        _s3SyncSettingsStore = syncRegion is { } region
            ? S3SyncSettingsStore.LocalBackup(paths, protector, region) : new S3SyncSettingsStore(paths, protector);
    }

    public async Task<AppBackupExportResult> ExportAsync(
        string destinationPath,
        CancellationToken cancellationToken = default,
        IProgress<AppBackupProgress>? progress = null)
    {
        var encryptionKey = await RequireEncryptionKeyAsync(cancellationToken);
        return await ExportEncryptedAsync(destinationPath, encryptionKey, cancellationToken, progress);
    }

    // Isolated cloud exports reuse the in-memory user key without writing it to the scratch profile.
    internal async Task<AppBackupExportResult> ExportEncryptedAsync(string destinationPath, string encryptionKey,
        CancellationToken cancellationToken, IProgress<AppBackupProgress>? progress = null, bool libraryOnly = false)
    {
        if (string.IsNullOrWhiteSpace(encryptionKey)) throw new SyncEncryptionKeyRequiredException();
        void Report(double fraction, string message, long? completedBytes = null, long? totalBytes = null, bool indeterminate = false) =>
            progress?.Report(new AppBackupProgress(fraction, message, completedBytes, totalBytes, indeterminate));
        Report(0, "正在读取书库…", indeterminate: true);
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
        await RecoverPendingImportsAsync(_paths, cancellationToken);
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("请选择备份文件的保存位置。", nameof(destinationPath));

        _paths.EnsureDirectories();
        destinationPath = Path.GetFullPath(destinationPath);
        EnsureBackupOutsideDataDirectory(destinationPath);

        var stagingRoot = CreateWorkingDirectory(".libzora-export-");
        var databaseSnapshotPath = Path.Combine(stagingRoot, "libzora.db");
        var pendingPath = destinationPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await CreateDatabaseSnapshotAsync(databaseSnapshotPath, cancellationToken);
            // An export may be the first operation after upgrading. Work on the copy
            // only, leaving the live library and legacy sidecars untouched.
            if (Directory.Exists(Path.Combine(_paths.Root, "page-tabs")))
            {
                await using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = databaseSnapshotPath, Pooling = false }.ToString());
                await copy.OpenAsync(cancellationToken);
                await ReaderDataService.InitializePageTabsAsync(_paths, copy, cancellationToken, archiveSource: false);
            }
            await NormalizeSnapshotPathsAsync(databaseSnapshotPath, cancellationToken);
            Report(0.06, "正在整理书籍文件…", indeterminate: true);
            var summary = await ReadLibrarySummaryAsync(databaseSnapshotPath, cancellationToken);
            var settings = libraryOnly ? null : await BuildExportSettingsAsync(cancellationToken);
            var manifest = new BackupManifest
            {
                Format = BackupFormat,
                Version = CurrentFormatVersion,
                CreatedAt = DateTimeOffset.UtcNow,
                BookCount = summary.BookCount,
                FileCount = summary.FileCount
            };

            var destinationDirectory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(destinationDirectory))
                Directory.CreateDirectory(destinationDirectory);

            // Listing first gives the progress bar a denominator; a file added
            // mid-export is simply left for the next backup.
            var sources = new (string Directory, string Prefix)[]
            {
                (_paths.Library, "library"),
                (_paths.Covers, "covers"),
                (Path.Combine(_paths.Data, ReadingMaterialCoversDirectory), ReadingMaterialCoversDirectory),
                (_paths.Trash, "trash")
            };
            var files = sources
                .SelectMany(source => EnumerateExportFiles(source.Directory)
                    .Select(path => (Path: path, Entry: $"{source.Prefix}/{RelativeEntryPath(source.Directory, path)}")))
                .ToList();
            var required = await CheckBookFilesAsync(databaseSnapshotPath, summary.FileCount,
                files, restoring: false, cancellationToken);
            var totalBytes = files.Sum(file => new FileInfo(file.Path).Length)
                + new FileInfo(databaseSnapshotPath).Length;
            var processedBytes = 0L;
            var lastReportedBytes = -1L;
            void ReportCopied(long delta, bool force = false)
            {
                if (delta > 0) processedBytes += delta;
                if (!force && lastReportedBytes >= 0 && processedBytes - lastReportedBytes < 256 * 1024)
                    return;
                lastReportedBytes = processedBytes;
                var clamped = totalBytes > 0 ? Math.Min(processedBytes, totalBytes) : processedBytes;
                Report(
                    0.1 + 0.85 * Math.Min(1, totalBytes <= 0 ? 1 : (double)clamped / totalBytes),
                    "正在打包书籍文件…",
                    clamped,
                    totalBytes > 0 ? totalBytes : null);
            }
            ReportCopied(0, force: true);

            await using (var output = new FileStream(
                pendingPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true))
            await using (var encrypted = BackupEncryption.CreateWriter(output, encryptionKey))
            using (var archive = new ZipArchive(encrypted, ZipArchiveMode.Create, leaveOpen: true))
            {
                await AddJsonEntryAsync(archive, ManifestEntryName, manifest, cancellationToken);
                await AddFileEntryAsync(archive, databaseSnapshotPath, DatabaseEntryName, cancellationToken,
                    onBytesCopied: bytes => ReportCopied(bytes));
                // Mark even an empty directory so imports can distinguish it from older backups.
                archive.CreateEntry(ReadingMaterialCoversDirectory + "/");
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    required.TryGetValue(file.Entry, out var expected);
                    await AddFileEntryAsync(archive, file.Path, file.Entry, cancellationToken, expected,
                        onBytesCopied: bytes => ReportCopied(bytes));
                }
                if (settings is not null) await AddJsonEntryAsync(archive, SettingsEntryName, settings, cancellationToken);
            }
            ReportCopied(0, force: true);
            Report(0.97, "正在写入加密备份文件…", totalBytes > 0 ? totalBytes : null, totalBytes > 0 ? totalBytes : null);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pendingPath, destinationPath, overwrite: true);
            var finalSize = new FileInfo(destinationPath).Length;
            Report(1, "备份已完成。", finalSize, finalSize);
            return new AppBackupExportResult(
                manifest.BookCount,
                manifest.FileCount,
                finalSize);
        }
        finally
        {
            TryDeleteFile(pendingPath);
            TryDeleteDirectory(stagingRoot);
        }
    }

    public Task<AppBackupImportResult> ImportAsync(string sourcePath, CancellationToken cancellationToken = default,
        IProgress<AppBackupProgress>? progress = null) => ImportValidatedAsync(sourcePath, null, cancellationToken, progress);

    internal sealed record RestoredPreferences(AppSettings? App, DateTimeOffset? UpdatedAt, string? BaselineMarker);
    internal sealed record CloudRestoreImport(string DataDirectory,
        Func<CancellationToken, Task<RestoredPreferences>> ValidateAsync,
        Func<CancellationToken, Task<IDisposable?>> AcquireOwnerAsync);

    internal async Task<AppBackupImportResult> ImportValidatedAsync(string sourcePath,
        CloudRestoreImport? restore, CancellationToken cancellationToken,
        IProgress<AppBackupProgress>? progress = null)
    {
        if (restore is not null && !string.Equals(Path.GetFullPath(restore.DataDirectory), Path.GetFullPath(_paths.Data),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException(UiText.Get("请先同步书库，再刷新历史快照。"));
        var encryptionKey = await RequireEncryptionKeyAsync(cancellationToken, initializeIfMissing: restore is null);
        void Report(double fraction, string message) =>
            progress?.Report(new AppBackupProgress(fraction, message));
        Report(0, "正在读取备份文件…");
        using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
        await RecoverPendingImportsAsync(_paths, cancellationToken);
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("请选择要导入的备份文件。", nameof(sourcePath));

        sourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("备份文件不存在。", sourcePath);

        _paths.EnsureDirectories();
        var stagingRoot = CreateWorkingDirectory(".libzora-import-");
        try
        {
            var decryptedPath = Path.Combine(stagingRoot, "decrypted-archive.zip");
            Report(0.01, "正在使用同步密钥验证并解密备份…");
            await using (var encrypted = File.OpenRead(sourcePath))
            await using (var decrypted = new FileStream(decryptedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                // A byte count describes only the input read, not successful authentication.
                using var tracked = new SyncProgressReadStream(encrypted, encrypted.Length, (read, total) =>
                    progress?.Report(new AppBackupProgress(0.01 + 0.34 * read / Math.Max(1, total),
                        "正在使用同步密钥验证并解密备份…", read, total)));
                await BackupEncryption.DecryptAsync(tracked, decrypted, encryptionKey, cancellationToken);
            }
            BackupManifest manifest;
            BackupSettings? backupSettings;
            bool hasReadingMaterialCovers;
            using (var archive = ZipFile.OpenRead(decryptedPath))
            {
                manifest = await ReadManifestAsync(archive, cancellationToken);
                ValidateManifest(manifest);
                hasReadingMaterialCovers = archive.Entries.Any(entry =>
                {
                    var name = NormalizeEntryName(entry.FullName);
                    return name.Equals(ReadingMaterialCoversDirectory, StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith(ReadingMaterialCoversDirectory + "/", StringComparison.OrdinalIgnoreCase);
                });
                var totalBytes = archive.Entries
                    .Where(entry => IsSupportedEntry(NormalizeEntryName(entry.FullName)))
                    .Sum(entry => entry.Length);
                var extractedBytes = 0L;
                var lastReportedBytes = 0L;
                await ExtractSupportedEntriesAsync(archive, stagingRoot, cancellationToken, length =>
                {
                    extractedBytes += length;
                    if (extractedBytes < totalBytes && extractedBytes - lastReportedBytes < 256 * 1024) return;
                    lastReportedBytes = extractedBytes;
                    var fraction = totalBytes > 0 ? Math.Min(1, (double)extractedBytes / totalBytes) : 1;
                    progress?.Report(new AppBackupProgress(0.35 + 0.45 * fraction,
                        "正在解压备份…", extractedBytes, totalBytes));
                });
            }
            File.Delete(decryptedPath);
            Report(0.82, "正在检查备份数据…");

            var stagedDatabasePath = Path.Combine(stagingRoot, DatabaseEntryName.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(stagedDatabasePath))
                throw new InvalidDataException("备份包缺少书库数据库。 ");

            var summary = await ValidateDatabaseAsync(stagedDatabasePath, cancellationToken);
            if (summary.BookCount != manifest.BookCount || summary.FileCount != manifest.FileCount)
                throw new IncompleteBookBackupException(0, restoring: true);
            await NormalizeSnapshotPathsAsync(stagedDatabasePath, cancellationToken);
            // Check the authenticated staging area before touching the current library.
            var stagedLibraryPath = Path.Combine(stagingRoot, "library");
            await CheckBookFilesAsync(stagedDatabasePath, summary.FileCount,
                EnumerateExportFiles(stagedLibraryPath).Select(path =>
                    (path, $"library/{RelativeEntryPath(stagedLibraryPath, path)}")), restoring: true, cancellationToken);
            await using (var staged = new SqliteConnection($"Data Source={stagedDatabasePath};Pooling=False"))
            {
                await staged.OpenAsync(cancellationToken);
                await ReaderDataService.PreparePageTabsForRestoreAsync(_paths, staged, cancellationToken);
                await ReaderRecoveryEpoch.RotateForImportAsync(staged, cancellationToken);
            }
            // A history archive comes from a scratch library. Its connection defaults
            // must never replace, move or re-encrypt the device's protected profiles.
            backupSettings = restore is not null ? null : await ReadBackupSettingsAsync(
                Path.Combine(stagingRoot, SettingsEntryName.Replace('/', Path.DirectorySeparatorChar)),
                cancellationToken);
            using var settingsLease = restore is null ? null : await SettingsWriteLock.AcquireAsync(_paths, cancellationToken);
            var currentAiSettings = await _aiSettingsStore.LoadAsync(cancellationToken);
            var currentKindleEmailSettings = await _kindleEmailSettingsStore.LoadAsync(cancellationToken);
            var currentS3Settings = await _s3SyncSettingsStore.LoadAsync(cancellationToken, initializeIfMissing: false);
            var importedAiSettings = BuildImportedAiSettings(backupSettings?.Ai, currentAiSettings);
            var importedKindleEmailSettings = BuildImportedKindleEmailSettings(
                backupSettings?.KindleEmail,
                currentKindleEmailSettings);
            // Account-bound connections and the local key never travel with a portable library.
            var importedS3Settings = _accountScopedSync || backupSettings is null
                ? null : BuildImportedS3Settings(backupSettings.S3, currentS3Settings);

            var stagedCoversPath = Path.Combine(stagingRoot, "covers");
            var stagedReadingMaterialCoversPath = Path.Combine(stagingRoot, ReadingMaterialCoversDirectory);
            var stagedTrashPath = Path.Combine(stagingRoot, "trash");
            Directory.CreateDirectory(stagedLibraryPath);
            Directory.CreateDirectory(stagedCoversPath);
            if (hasReadingMaterialCovers) Directory.CreateDirectory(stagedReadingMaterialCoversPath);
            Directory.CreateDirectory(stagedTrashPath);

            // A cloud restore can have spent minutes preparing its archive. The
            // root writer lock is held here; do not erase edits made since preview.
            var preferences = restore is null ? null : await restore.ValidateAsync(cancellationToken);
            var baselineResetMarker = Path.Combine(_paths.Data, PendingSyncBaselineResetFileName);
            var previousBaselineMarker = File.Exists(baselineResetMarker)
                ? await File.ReadAllTextAsync(baselineResetMarker, cancellationToken) : null;
            var rollbackRoot = CreateWorkingDirectory(".libzora-rollback-");
            var journal = new ImportJournal
            {
                StagingDirectory = Path.GetFileName(stagingRoot),
                ReplaceReadingMaterialCovers = hasReadingMaterialCovers,
                PreserveConnections = backupSettings is null,
                PreserveSyncSettings = importedS3Settings is null,
                ReplaceAppSettings = preferences?.App is not null,
                PreviousBaselineResetMarker = previousBaselineMarker
            };
            journal.OriginalPaths = ReplacementPaths(journal).Where(name => PathExists(Path.Combine(_paths.Data, name))).ToList();
            var retainRollback = false;
            var importCommitted = false;
            var replacementStarted = false;
            try
            {
                await WriteImportJournalAsync(rollbackRoot, journal, cancellationToken);
                // If the process stops after replacing the library but before
                // the sync baseline is reset, the next sync sees this marker
                // and completes the reset before detecting deletions.
                await File.WriteAllTextAsync(
                    baselineResetMarker,
                    preferences?.BaselineMarker ?? DateTimeOffset.UtcNow.ToString("O"),
                    cancellationToken);
                await CreateDatabaseSnapshotAsync(
                    Path.Combine(rollbackRoot, "libzora.db"),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                Report(0.9, "正在还原书库…");
                using (restore is null ? null : await restore.AcquireOwnerAsync(cancellationToken))
                {
                    journal.Phase = ImportPhase.Replacing;
                    await WriteImportJournalAsync(rollbackRoot, journal, cancellationToken);
                    replacementStarted = true;
                    MoveCurrentDataToRollback(rollbackRoot, journal);
                    Directory.Move(stagedLibraryPath, _paths.Library);
                    Directory.Move(stagedCoversPath, _paths.Covers);
                    if (hasReadingMaterialCovers)
                        Directory.Move(stagedReadingMaterialCoversPath, Path.Combine(_paths.Data, ReadingMaterialCoversDirectory));
                    Directory.Move(stagedTrashPath, _paths.Trash);
                    await ReplaceDatabaseFromSnapshotAsync(stagedDatabasePath, cancellationToken);

                    if (!journal.PreserveConnections)
                    {
                        await _aiSettingsStore.SaveAsync(importedAiSettings, cancellationToken);
                        await _kindleEmailSettingsStore.SaveAsync(importedKindleEmailSettings, cancellationToken);
                    }
                    if (importedS3Settings is not null)
                        await _s3SyncSettingsStore.SaveAsync(currentS3Settings.DeviceId, importedS3Settings, cancellationToken);
                    if (preferences?.App is { } app)
                        await new AppSettingsStore(_paths).SaveUnderLockAsync(app, cancellationToken, preferences.UpdatedAt);
                    journal.Phase = ImportPhase.Committed;
                    await WriteImportJournalAsync(rollbackRoot, journal, cancellationToken);
                    importCommitted = true;
                }
                Report(1, "备份已恢复。");

                return new AppBackupImportResult(
                    summary.BookCount,
                    summary.FileCount,
                    importedAiSettings,
                    importedKindleEmailSettings)
                {
                    S3Settings = importedS3Settings
                };
            }
            catch (Exception importException)
            {
                try
                {
                    if (!importCommitted && replacementStarted)
                    {
                        // Cancellation of the import must never cancel recovery.
                        await RestoreImportAsync(_paths, rollbackRoot, journal, CancellationToken.None);
                    }
                    if (!importCommitted) RestoreBaselineResetMarker(_paths, journal);
                }
                catch (Exception rollbackException)
                {
                    retainRollback = true;
                    throw new AppBackupRollbackException(
                        $"备份导入失败，自动恢复未完成。恢复副本已保留在：{rollbackRoot}",
                        new AggregateException(importException, rollbackException));
                }
                throw;
            }
            finally
            {
                if (!retainRollback) TryDeleteDirectory(rollbackRoot);
            }
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    public async Task EnsureEncryptionConfiguredAsync(CancellationToken cancellationToken = default) =>
        _ = await RequireEncryptionKeyAsync(cancellationToken);

    private async Task<string> RequireEncryptionKeyAsync(CancellationToken cancellationToken, bool initializeIfMissing = true)
    {
        var stored = await _s3SyncSettingsStore.LoadAsync(cancellationToken, initializeIfMissing);
        if (string.IsNullOrWhiteSpace(stored.Settings.EncryptionKey)) throw new SyncEncryptionKeyRequiredException();
        return stored.Settings.EncryptionKey;
    }

    private async Task<BackupSettings> BuildExportSettingsAsync(CancellationToken cancellationToken)
    {
        var ai = await _aiSettingsStore.LoadAsync(cancellationToken);
        var kindleEmail = await _kindleEmailSettingsStore.LoadAsync(cancellationToken);
        var s3 = await _s3SyncSettingsStore.LoadAsync(cancellationToken);
        return new BackupSettings
        {
            Ai = new BackupAiSettings
            {
                Provider = ai.Provider,
                BaseUrl = ai.BaseUrl,
                Model = ai.Model
            },
            KindleEmail = new BackupKindleEmailSettings
            {
                KindleEmailAddress = kindleEmail.KindleEmailAddress,
                SenderEmailAddress = kindleEmail.SenderEmailAddress,
                SmtpHost = kindleEmail.SmtpHost,
                SmtpPort = kindleEmail.SmtpPort,
                SmtpUsername = kindleEmail.SmtpUsername,
                EnableSsl = kindleEmail.EnableSsl
            },
            S3 = _accountScopedSync ? null : new BackupS3Settings
            {
                Provider = s3.Settings.Provider,
                ProviderChosenByUser = s3.Settings.ProviderChosenByUser,
                Enabled = s3.Settings.Enabled,
                AutomaticSyncEnabled = s3.Settings.AutomaticSyncEnabled,
                IntervalMinutes = s3.Settings.IntervalMinutes,
                Endpoint = s3.Settings.Endpoint,
                WebDavEndpoint = s3.Settings.WebDavEndpoint,
                WebDavAuthenticationRequired = s3.Settings.WebDavUsername.Length > 0,
                Bucket = s3.Settings.Bucket,
                Region = s3.Settings.Region,
                PathStyle = s3.Settings.PathStyle,
                SkipTlsVerify = s3.Settings.SkipTlsVerify,
                TimeoutSeconds = s3.Settings.TimeoutSeconds,
                ConcurrentRequests = s3.Settings.ConcurrentRequests,
                Prefix = s3.Settings.Prefix,
                EncryptionEnabled = !string.IsNullOrWhiteSpace(s3.Settings.EncryptionKey)
            }
        };
    }
}

public sealed record AppBackupExportResult(int BookCount, int FileCount, long ArchiveSize);

public sealed record AppBackupImportResult(
    int BookCount,
    int FileCount,
    AiConnectionSettings AiSettings,
    KindleEmailSettings KindleEmailSettings)
{
    public S3SyncSettings? S3Settings { get; init; }
}
