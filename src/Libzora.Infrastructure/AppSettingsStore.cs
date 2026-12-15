using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly AppPaths _paths;
    public AppSettingsStore(AppPaths paths) => _paths = paths;

    // Only local SaveAsync writes can enqueue a preference transfer. Remote
    // merges use SaveUnderLockAsync, so applying a snapshot cannot echo it.
    public event EventHandler? SyncedPreferencesChanged;

    private AppSettings RestoreOnboarding(AppSettings? settings)
    {
        var normalized = AppSettings.Normalize(settings);
        if (!InstallationOnboardingState.IsCompleted(_paths, normalized.OnboardingCompleted)) return normalized;
        return normalized with { OnboardingCompleted = true };
    }

    // The first window surface must be selected before Avalonia presents the
    // desktop window. Keep this small synchronous bootstrap read separate from
    // the full async startup load used by MainWindow.
    public AppSettings LoadSynchronously()
    {
        try
        {
            _paths.EnsureDirectories();
            if (!File.Exists(_paths.Settings)) return RestoreOnboarding(null);
            using var stream = new FileStream(_paths.Settings, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return RestoreOnboarding(JsonSerializer.Deserialize<AppSettings>(stream, JsonOptions));
        }
        catch (JsonException)
        {
            return RestoreOnboarding(null);
        }
        catch (IOException)
        {
            return RestoreOnboarding(null);
        }
        catch (UnauthorizedAccessException)
        {
            return RestoreOnboarding(null);
        }
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectories();
        if (!File.Exists(_paths.Settings)) return RestoreOnboarding(null);
        try
        {
            await using var stream = new FileStream(_paths.Settings, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, true);
            return RestoreOnboarding(await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, cancellationToken));
        }
        catch (JsonException) { return RestoreOnboarding(null); }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        DataRootMigrationState.ThrowIfActive(_paths);
        var notify = SyncedPreferencesChanged;
        bool changed;
        using (await SettingsWriteLock.AcquireAsync(_paths, cancellationToken))
        {
            changed = notify is not null && S3SyncService.HaveSyncedAppSettingsChanged(
                await LoadAsync(cancellationToken), settings);
            await SaveUnderLockAsync(settings, cancellationToken);
        }
        if (changed)
        {
            // A closing observer must not turn a successful disk write into a failed save.
            try { notify?.Invoke(this, EventArgs.Empty); }
            catch { }
        }
    }

    internal async Task SaveUnderLockAsync(AppSettings settings, CancellationToken cancellationToken, DateTimeOffset? syncedAt = null)
    {
        DataRootMigrationState.ThrowIfActive(_paths);
        _paths.EnsureDirectories();
        settings = RestoreOnboarding(settings);
        var temporary = _paths.Settings + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            await JsonSerializer.SerializeAsync(stream, AppSettings.Normalize(settings), JsonOptions, cancellationToken);
        if (syncedAt is { } timestamp) File.SetLastWriteTimeUtc(temporary, timestamp.UtcDateTime);
        SettingsFile.Publish(temporary, _paths.Settings);
        if (settings.OnboardingCompleted) InstallationOnboardingState.MarkCompleted(_paths);
    }
}
