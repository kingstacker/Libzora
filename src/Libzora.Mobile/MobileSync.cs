using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile;

/// <summary>
/// The one path every sync takes on the phone. Manual and automatic runs share
/// a gate, because two passes over the same local database and bucket would race.
/// </summary>
public sealed class MobileSync(ApplicationModules modules)
{
    // Process-wide: the background job builds its own modules for the same files.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private bool _deletionTrackingReady;
    // Includes book imports/metadata as well as reader records. The historic
    // reader-exit request now also denotes a change-only automatic request.
    private long _readerVersion;
    private long _acknowledgedReaderVersion;
    private long _completedRounds;
    private long _requestEpoch;
    private long _lastAttemptVersion = -1;
    private long _lastSuccessfulVersion = -1;
    private Guid? _lastDeferredFile;
    private DateTimeOffset _lastAttemptAt = DateTimeOffset.MinValue;

    internal void MarkReaderChanged() => Interlocked.Increment(ref _readerVersion);

    internal bool HasPendingChanges => Interlocked.Read(ref _readerVersion) != Interlocked.Read(ref _acknowledgedReaderVersion);

    // Drop notifications from an old login, not the library itself. A later
    // explicit enable/manual run still scans all durable data in the engine.
    internal void ResetAutomaticRequests()
    {
        Interlocked.Increment(ref _requestEpoch);
        Interlocked.Exchange(ref _acknowledgedReaderVersion, Interlocked.Read(ref _readerVersion));
        _lastAttemptVersion = _lastSuccessfulVersion = -1;
        _lastDeferredFile = null;
        LastRunAt = DateTimeOffset.MinValue;
    }

    public readonly record struct AutomaticRequest(
        long CompletedRounds,
        TimeSpan MinimumGap,
        bool ReaderExit,
        bool RemotePush = false);

    internal long CompletedRounds => Interlocked.Read(ref _completedRounds);

    internal AutomaticRequest? CaptureRequest(TimeSpan minimumGap, bool readerExit, bool remotePush = false,
        long? queuedRound = null)
    {
        if (!remotePush && readerExit && Interlocked.Read(ref _readerVersion) == Interlocked.Read(ref _acknowledgedReaderVersion))
            return null;
        return new(queuedRound ?? Interlocked.Read(ref _completedRounds), minimumGap, readerExit, remotePush);
    }

    public DateTimeOffset LastRunAt { get; private set; } = DateTimeOffset.MinValue;
    public Func<Guid?>? ActiveReadingBookFileIdProvider { get; set; }

    /// <returns>Null when the user, or a background pass, declines a deletion.</returns>
    public async Task<S3SyncResult?> RunAsync(
        S3SyncStoredSettings stored,
        IProgress<string>? progress,
        Func<S3SyncDeletionConfirmationRequiredException, CancellationToken, Task<bool>> confirmDeletion,
        CancellationToken cancellationToken)
    {
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null) return null;
        return await RunAsync(stored, progress, confirmDeletion, cancellationToken, operation);
    }

    /// <summary>
    /// Runs under the caller's lease, acquired before reading settings or initializing data.
    /// The caller must keep it alive until the entire sync task has finished.
    /// </summary>
    public async Task<S3SyncResult?> RunAsync(
        S3SyncStoredSettings stored,
        IProgress<string>? progress,
        Func<S3SyncDeletionConfirmationRequiredException, CancellationToken, Task<bool>> confirmDeletion,
        CancellationToken cancellationToken,
        MobileDataCoordinator.OperationLease operation) =>
        (await RunCoreAsync(stored, progress, confirmDeletion, cancellationToken, operation, null)).Result;

    public Task<(bool Started, S3SyncResult? Result)> RunAutomaticAsync(
        S3SyncStoredSettings stored, AutomaticRequest request, CancellationToken token,
        MobileDataCoordinator.OperationLease operation, IProgress<string>? progress = null) =>
        RunCoreAsync(stored, progress, (_, _) => Task.FromResult(false), token, operation, request);

    private async Task<(bool Started, S3SyncResult? Result)> RunCoreAsync(
        S3SyncStoredSettings stored,
        IProgress<string>? progress,
        Func<S3SyncDeletionConfirmationRequiredException, CancellationToken, Task<bool>> confirmDeletion,
        CancellationToken cancellationToken,
        MobileDataCoordinator.OperationLease operation,
        AutomaticRequest? automatic)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!operation.IsActive) throw new ObjectDisposedException(nameof(operation));
        var requestEpoch = Interlocked.Read(ref _requestEpoch);
        // An operation queued behind a deletion prompt must not run as a later login.
        using var session = modules.Accounts.Membership.RequireSyncBuyout
            ? await modules.Accounts.Membership.TrackSyncAsync(stored.Settings.Provider, cancellationToken)
            : null;
        cancellationToken = session?.Token ?? cancellationToken;
        await Gate.WaitAsync(cancellationToken);
        var started = false;
        try
        {
            var sync = modules.Sync.Service;
            if (automatic is { } request)
            {
                // Settings, session or reader state may have changed while this
                // event waited behind another pass. Never run a stale request.
                var current = await sync.LoadSettingsAsync(cancellationToken);
                if (current.Suspended || current.Settings is not { Enabled: true, AutomaticSyncEnabled: true, IsConfigured: true }
                    || !SyncScheduleTarget.Same(stored, current)) return (false, null);
                stored = current;
                var version = Interlocked.Read(ref _readerVersion);
                if (!request.RemotePush && request.ReaderExit && version == Interlocked.Read(ref _acknowledgedReaderVersion))
                    return (false, null);
                // Leaving the reader changes what can be published even if the
                // last page turn preceded an annotation-triggered pass.
                if (!request.RemotePush && version == _lastAttemptVersion &&
                    (_lastDeferredFile is null || _lastDeferredFile == ActiveReadingBookFileIdProvider?.Invoke()) &&
                    ((request.CompletedRounds != Interlocked.Read(ref _completedRounds) && version == _lastSuccessfulVersion)
                        || DateTimeOffset.UtcNow - _lastAttemptAt < TimeSpan.FromSeconds(2)))
                    return (false, null);
                // A new import or reader write is never a routine lifecycle
                // event: do not lose its final upload to the resume rate gap.
                if (!request.RemotePush && !HasPendingChanges && DateTimeOffset.UtcNow - LastRunAt < request.MinimumGap) return (false, null);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (requestEpoch != Interlocked.Read(ref _requestEpoch)) return (false, null);
            var attemptedVersion = Interlocked.Read(ref _readerVersion);
            _lastAttemptVersion = attemptedVersion;
            started = true;
            // The gated engine initializes tracking itself after verification.
            if (!_deletionTrackingReady && session is null)
            {
                await sync.InitializeDeletionTrackingAsync(cancellationToken, stored.DeviceId);
                _deletionTrackingReady = true;
            }

            var deferredProgressBookFileId = stored.Settings.Provider == SyncProvider.OfficialCloud
                ? null : ActiveReadingBookFileIdProvider?.Invoke();
            var result = await SyncDeletionCoordinator.RunAsync(
                (options, token) => sync.SyncAsync(
                    stored.DeviceId,
                    stored.Settings,
                    progress,
                    token,
                    deferredProgressBookFileId is { } deferredId
                        ? (options ?? new S3SyncOptions()) with { DeferredProgressBookFileId = deferredId }
                        : options),
                confirmDeletion,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (requestEpoch != Interlocked.Read(ref _requestEpoch)) throw new OperationCanceledException(cancellationToken);
            LastRunAt = DateTimeOffset.UtcNow;
            if (result is { IsPartial: false })
            {
                _lastSuccessfulVersion = attemptedVersion;
                _lastDeferredFile = deferredProgressBookFileId;
                if (deferredProgressBookFileId is null)
                    Interlocked.Exchange(ref _acknowledgedReaderVersion, attemptedVersion);
            }
            return (true, result);
        }
        finally
        {
            if (started)
            {
                _lastAttemptAt = DateTimeOffset.UtcNow;
                Interlocked.Increment(ref _completedRounds);
            }
            Gate.Release();
        }
    }

    /// <summary>A silent pass for a platform scheduler while no window exists.</summary>
    public static async Task RunInBackgroundAsync(MobileServices services, CancellationToken cancellationToken)
    {
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null) return;
        using var permitted = CancellationTokenSource.CreateLinkedTokenSource(services.NetworkPermit, cancellationToken);
        if (permitted.IsCancellationRequested) return;
        cancellationToken = permitted.Token;
        using var modules = MobileComposition.Create(services);
        if (services.UsesNativeRoot)
        {
            // A restored sync profile is not a substitute for accepting the
            // agreement, even when there is no window to present onboarding.
            var preferences = new MobilePreferencesStore(modules.Paths);
            preferences.Load();
            if (!preferences.Current.OnboardingAccepted) return;
        }
        // Initialization completes any interrupted import before settings are read.
        await modules.Library.Books.InitializeAsync(cancellationToken);
        await modules.Reader.Data.InitializeAsync(cancellationToken);
        var stored = await modules.Sync.Service.LoadSettingsAsync(cancellationToken);
        if (stored.Settings is not { Enabled: true, AutomaticSyncEnabled: true, IsConfigured: true }) return;
        await new MobileSync(modules).RunAsync(stored, null, (_, _) => Task.FromResult(false), cancellationToken, operation);
    }
}
