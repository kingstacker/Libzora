using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Portable synchronization operations required by an application shell.</summary>
public interface ISyncService
{
    /// <summary>Only providers registered by this platform's composition root.</summary>
    IReadOnlyList<SyncProviderDescriptor> AvailableProviders => SyncProviderRegistry.CreateDefault().Descriptors;

    /// <summary>Checks local system-account/container prerequisites without saving or syncing.</summary>
    Task<SyncProviderReadiness> CheckProviderReadinessAsync(S3SyncSettings settings, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SyncProviderReadiness(settings.Provider == SyncProvider.ICloud
            ? SyncProviderReadinessState.Unsupported : SyncProviderReadinessState.Ready));

    event EventHandler? RemoteSettingsApplied;
    Task<S3SyncStoredSettings> LoadSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(string deviceId, S3SyncSettings settings, CancellationToken cancellationToken = default);
    Task ResetLocalBaselineAsync(string deviceId, CancellationToken cancellationToken = default);
    Task TestConnectionAsync(S3SyncSettings settings, CancellationToken cancellationToken = default);
    Task<S3SyncStatusSummary> GetStatusAsync(string deviceId, S3SyncSettings settings, CancellationToken cancellationToken = default);
    Task<string> EnsureBookFileDownloadedAsync(string deviceId, S3SyncSettings settings, BookFile file,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, BookSyncStatus>> GetBookSyncStatusesAsync(string deviceId, S3SyncSettings settings,
        IReadOnlyCollection<Book> books, CancellationToken cancellationToken = default);
    Task<S3SyncResult> SyncAsync(string deviceId, S3SyncSettings settings, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, S3SyncOptions? options = null);
    Task InitializeDeletionTrackingAsync(CancellationToken cancellationToken = default, string? deviceId = null);

    /// <summary>Evaluates provider-agnostic sync connection health for settings UIs.</summary>
    Task<SyncConnectionStatus> EvaluateConnectionStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new SyncConnectionStatus(SyncConnectionHealth.Disabled, string.Empty, string.Empty));
}
