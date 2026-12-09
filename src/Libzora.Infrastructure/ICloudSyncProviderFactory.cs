using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Registered only by Apple platform heads with an entitled file system.</summary>
public sealed class ICloudSyncProviderFactory(IICloudSyncFileSystem fileSystem)
    : ISyncProviderFactory, ISyncProviderAccountBinding, ISyncProviderReadiness
{
    public SyncProviderDescriptor Descriptor { get; } = new(
        SyncProvider.ICloud,
        SyncProviderIds.ICloud,
        "iCloud",
        // iCloud Drive is eventually consistent, not an authoritative remote
        // listing. Never retire snapshots or collect blobs from its local view.
        new SyncProviderCapabilities(SupportsRangeRead: false, ReliableListing: false,
            ReliableLastModified: false, MaxConcurrentRequests: 1),
        new SyncProviderUiHints(SupportsProfileImportExport: false));

    private readonly object _readinessGate = new();
    private Task<(SyncProviderReadinessState State, string? Identity)>? _readinessProbe;

    public async Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<(SyncProviderReadinessState State, string? Identity)> probe;
        lock (_readinessGate)
        {
            // Foundation calls cannot be interrupted once running. Cancel only the waiter;
            // keep one actual probe occupied until the native work has really completed.
            probe = _readinessProbe is { IsCompleted: false } pending ? pending
                : _readinessProbe = Task.Run(ProbeSystemAsync);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        SyncProviderReadinessState state;
        try
        {
            var checkedState = await probe.WaitAsync(deadline.Token);
            state = checkedState.State;
            if (state == SyncProviderReadinessState.Ready && !string.IsNullOrEmpty(settings.ICloudAccountIdentity)
                && settings.ICloudAccountIdentity != checkedState.Identity)
                state = SyncProviderReadinessState.AccountChanged;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            state = SyncProviderReadinessState.Unavailable;
        }
        return new(state, state switch
        {
            SyncProviderReadinessState.Ready => UiText.Get("iCloud 同步使用系统 Apple 账户，无需登录 Libzora 账号。"),
            SyncProviderReadinessState.SignedOut => UiText.Get("请在系统设置中登录 Apple 账户并开启 iCloud 云盘。"),
            SyncProviderReadinessState.AccountChanged => UiText.Get("系统 iCloud 账户已更改。请确认当前 Apple 账户后重新保存同步设置。"),
            _ => UiText.Get("当前应用无法访问 iCloud 云盘，请检查 iCloud 设置和应用权限。")
        });
    }

    private async Task<(SyncProviderReadinessState State, string? Identity)> ProbeSystemAsync()
    {
        string? identity = null;
        try
        {
            identity = fileSystem.AccountIdentity;
            if (string.IsNullOrEmpty(identity)) return (SyncProviderReadinessState.SignedOut, null);
            var directory = await fileSystem.GetContainerDirectoryAsync(CancellationToken.None).ConfigureAwait(false);
            var current = fileSystem.AccountIdentity;
            if (string.IsNullOrEmpty(current)) return (SyncProviderReadinessState.SignedOut, null);
            if (identity != current) return (SyncProviderReadinessState.AccountChanged, current);
            return (string.IsNullOrWhiteSpace(directory) ? SyncProviderReadinessState.Unavailable : SyncProviderReadinessState.Ready, current);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The real adapter throws when an account changes during container resolution.
            // Prefer that state over a generic access failure, without exposing native errors.
            if (!string.IsNullOrEmpty(identity))
            {
                try
                {
                    var current = fileSystem.AccountIdentity;
                    if (string.IsNullOrEmpty(current)) return (SyncProviderReadinessState.SignedOut, null);
                    if (identity != current) return (SyncProviderReadinessState.AccountChanged, current);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { }
            }
            return (SyncProviderReadinessState.Unavailable, null);
        }
    }

    public S3SyncSettings BindAccount(S3SyncSettings settings, bool allowAccountChange = false)
    {
        settings = S3SyncSettings.Normalize(settings);
        var identity = fileSystem.AccountIdentity;
        if (string.IsNullOrEmpty(identity))
            throw new InvalidOperationException(UiText.Get("请在系统设置中登录 Apple 账户并开启 iCloud 云盘。"));
        if (!allowAccountChange && settings.ICloudAccountIdentity.Length > 0
            && !string.Equals(settings.ICloudAccountIdentity, identity, StringComparison.Ordinal))
            throw new InvalidOperationException(UiText.Get("系统 iCloud 账户已更改。请确认当前 Apple 账户后重新保存同步设置。"));
        return settings with { ICloudAccountIdentity = identity };
    }

    public ISyncObjectStore Create(S3SyncSettings settings) =>
        new ICloudSyncObjectStore(fileSystem, BindAccount(settings));

    public string BuildStorageIdentity(S3SyncSettings settings) => string.Join(
        "|", "iCloud", fileSystem.ContainerIdentifier,
        settings.ICloudAccountIdentity.Length > 0
            ? settings.ICloudAccountIdentity : "unbound",
        settings.Prefix,
        settings.EncryptionKey.Length > 0
            ? $"encrypted:{SyncProviderIdentity.EncryptionKeyFingerprint(settings.EncryptionKey)}" : "plain");

    public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) =>
        string.Equals(left.ICloudAccountIdentity, right.ICloudAccountIdentity, StringComparison.Ordinal);
}
