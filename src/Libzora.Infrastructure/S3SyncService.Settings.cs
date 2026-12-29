using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Libzora.Core;
using Microsoft.Data.Sqlite;

namespace Libzora.Infrastructure;

/// <summary>
/// Provider store, settings, status and on-demand download.
/// </summary>
public sealed partial class S3SyncService : ISyncService
{
    /// <summary>
    /// Creates the storage adapter for one sync run. Provider factories are
    /// the only place that knows about a concrete backend; the engine sees only
    /// <see cref="ISyncObjectStore"/>.
    /// </summary>
    private ISyncObjectStore CreateStore(S3SyncSettings settings, SyncBuyoutSession? session = null)
    {
        if (_accounts is not null && _dataRegion is { } expectedRegion && settings.AccountRegion != expectedRegion)
            throw new InvalidOperationException("同步区域与当前书库不一致，请检查区域设置。");
        var hasFactory = _providers.TryGet(settings, out var factory);
        var rawStore = _storeFactoryOverride?.Invoke(settings)
            ?? (hasFactory && factory is OfficialCloudProviderFactory official && session is not null
                ? official.MakeStore(settings, verifiedCloud: session.VerifiedOfficialCloud)
                : hasFactory ? factory.Create(settings) : _providers.Get(settings).Create(settings));
        var capabilities = hasFactory ? factory.Descriptor.Capabilities : new SyncProviderCapabilities();
        ISyncObjectStore store = new GuardedSyncObjectStore(rawStore, capabilities, retryThrottle: rawStore is not OfficialCloudQaObjectStore);
        return _accounts is { } accounts && _dataRegion is { } region
            ? new RegionalSyncObjectStore(store, accounts, region)
            : store;
    }

    public IReadOnlyList<SyncProviderDescriptor> AvailableProviders => _providers.Descriptors;

    /// <summary>
    /// Evaluates the current connection health in a provider-agnostic way so
    /// desktop and mobile UIs can show consistent status for any sync provider.
    /// </summary>
    public async Task<SyncConnectionStatus> EvaluateConnectionStatusAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _settingsStore.LoadAsync(cancellationToken, initializeIfMissing: false);
        var settings = stored.Settings;
        var providerId = settings.EffectiveProviderId;
        if (!_providers.TryGet(settings, out var factory))
        {
            return new SyncConnectionStatus(
                SyncConnectionHealth.UnsupportedOnPlatform,
                providerId,
                settings.ProviderName,
                UiText.Get("当前平台不支持此同步方式。"));
        }

        var displayName = factory.Descriptor.DisplayName;
        if (!settings.Enabled)
        {
            return new SyncConnectionStatus(SyncConnectionHealth.Disabled, factory.Descriptor.Id, displayName);
        }

        var validation = ValidateWithProvider(settings, factory);
        if (validation is not null)
        {
            return new SyncConnectionStatus(SyncConnectionHealth.NeedsConfiguration, factory.Descriptor.Id, displayName, validation);
        }

        if (factory is ISyncProviderAccountBinding binding)
        {
            try
            {
                var bound = binding.BindAccount(settings);
                if (bound != settings)
                {
                    return new SyncConnectionStatus(SyncConnectionHealth.AccountChanged, factory.Descriptor.Id, displayName,
                        UiText.Get("系统同步账户已更改，请重新保存设置。"));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                return new SyncConnectionStatus(SyncConnectionHealth.AccountChanged, factory.Descriptor.Id, displayName, ex.Message);
            }
        }

        return new SyncConnectionStatus(SyncConnectionHealth.Ready, factory.Descriptor.Id, displayName);
    }

    public async Task<S3SyncStoredSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _settingsStore.LoadAsync(cancellationToken);
        if (_dataRegion is { } region && stored.Settings.AccountRegion != region)
            stored = stored with { Settings = stored.Settings with { AccountRegion = region, Enabled = false } };
        if (stored.Settings.Enabled && RequiresVerifiedMembership(stored.Settings))
        {
            // Only use a saved connection in the context that explicitly enabled it.
            // Suspend in memory; never rewrite credentials or keys on an account change.
            var account = _accounts is null ? null : await _accounts.GetStatusAsync(cancellationToken: cancellationToken);
            if (account?.User is null || account.RequiresDataRestart || stored.Settings.AccountUserId != account.User.Id
                || stored.Settings.AccountServerUrl != account.ServerUrl || stored.Settings.AccountRegion != account.Region)
                stored = stored with { Suspended = true, Settings = stored.Settings with { Enabled = false } };
        }
        // A backup may carry an Apple-only or custom provider onto another OS.
        // Keep the choice visible without rerouting it to leftover credentials.
        if (!_providers.TryGet(stored.Settings, out var factory))
            stored = stored with { Settings = stored.Settings with { Enabled = false } };
        else if (stored.Settings.Enabled && factory is OfficialCloudQaProviderFactory qa
            && !await qa.IsBindingCurrentAsync(stored.Settings, cancellationToken))
            stored = stored with { Suspended = true, Settings = stored.Settings with { Enabled = false } };
        else if (stored.Settings.Enabled && factory is ISyncProviderAccountBinding binding)
        {
            // A signed-out/switched system account must not automatically
            // receive this library. Only an explicit settings save can rebind.
            try
            {
                var bound = binding.BindAccount(stored.Settings);
                if (bound != stored.Settings)
                    stored = stored with { Settings = stored.Settings with { Enabled = false } };
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                stored = stored with { Settings = stored.Settings with { Enabled = false } };
            }
        }
        await RequireCurrentOwnerAsync(stored.Settings, cancellationToken);
        return stored;
    }

    private async Task RequireCurrentOwnerAsync(S3SyncSettings settings, CancellationToken token)
    {
        if (_settingsStore.IsAccountScoped && settings.AccountUserId != Guid.Empty
            && !await _settingsStore.CanReadProfileAsync(settings, token))
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
    }

    // A later upload can fail after settings have already been committed.
    public event EventHandler? RemoteSettingsApplied;

    public async Task SaveSettingsAsync(
        string deviceId, S3SyncSettings settings, CancellationToken cancellationToken = default) =>
        _ = await SaveSettingsCoreAsync(deviceId, settings, preserveLocalKey: false, cancellationToken);

    // iOS keeps key edits in Backup & Restore. Read and preserve the key
    // within the same gate as that editor, not from a client or old snapshot.
    public Task<S3SyncSettings> SaveConnectionUsingLocalKeyAsync(
        string deviceId, S3SyncSettings settings, CancellationToken cancellationToken) =>
        SaveSettingsCoreAsync(deviceId, settings, preserveLocalKey: true, cancellationToken);

    private async Task<S3SyncSettings> SaveSettingsCoreAsync(string deviceId, S3SyncSettings settings,
        bool preserveLocalKey, CancellationToken cancellationToken)
    {
        var normalized = S3SyncSettings.Normalize(settings);
        if (_providers.TryGet(normalized, out var factory))
        {
            if (factory is ISyncProviderValidator validator)
                normalized = validator.Normalize(normalized);
            if (normalized.Enabled && !RequiresVerifiedMembership(normalized)
                && factory is ISyncProviderAccountBinding binding)
                normalized = await BindOnEnableAsync(factory, binding, normalized, cancellationToken);
        }
        else if (normalized.Enabled)
        {
            throw new NotSupportedException(UiText.Get("当前平台不支持此同步方式。"));
        }
        if (_dataRegion is { } dataRegion)
        {
            await _accounts!.EnsureSyncRegionAsync(dataRegion, cancellationToken);
            normalized = normalized with { AccountRegion = dataRegion };
        }
        using var session = await EnterTransferAsync(normalized, cancellationToken, saving: true, requireVerifiedSave: preserveLocalKey);
        cancellationToken = session?.Token ?? cancellationToken;
        try
        {
            var current = await _settingsStore.LoadAsync(cancellationToken, initializeIfMissing: false);
            if (preserveLocalKey)
                normalized = normalized with { EncryptionKey = (await _localBackupStore.LoadAsync(cancellationToken, initializeIfMissing: false)).Settings.EncryptionKey };
            if (session is not null)
            {
                session.RequireOwner(current.Settings with { AccountRegion = normalized.AccountRegion });
                normalized = session.Bind(normalized, allowUnbound: true);
                if (normalized.Enabled && factory is ISyncProviderAsyncActivation)
                {
                    ThrowIfInvalid(normalized);
                    // Do not trust a UI draft to replace an existing account binding.
                    if (current.Settings.Provider == normalized.Provider || current.Settings.ICloudAccountIdentity.Length > 0)
                        normalized = normalized with { ICloudAccountIdentity = current.Settings.ICloudAccountIdentity };
                }
                if (normalized.Enabled && factory is ISyncProviderAccountBinding binding)
                    normalized = await BindOnEnableAsync(factory, binding, normalized, cancellationToken);
            }
            if (preserveLocalKey && normalized.Enabled) ThrowIfInvalid(normalized);
            cancellationToken.ThrowIfCancellationRequested();
            await PersistSettingsAsync(deviceId, current, normalized, cancellationToken);
            return normalized;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private static Task<S3SyncSettings> BindOnEnableAsync(ISyncProviderFactory factory,
        ISyncProviderAccountBinding binding, S3SyncSettings settings, CancellationToken token) =>
        factory is ISyncProviderAsyncActivation activation ? activation.BindOnEnableAsync(settings, token)
            : Task.FromResult(binding.BindAccount(settings, allowAccountChange: true));

    // Device-only operations. Never use a provider binding, readiness probe
    // or membership request, even if the profile changes while waiting.
    public async Task<S3SyncStoredSettings> LoadLocalConnectionProfileAsync(CancellationToken token)
    {
        await CheckLocalAccountAsync(token);
        var stored = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
        var backup = await _localBackupStore.LoadAsync(token, initializeIfMissing: false);
        await RequireCurrentOwnerAsync(stored.Settings, token);
        return stored with { Settings = stored.Settings with
        {
            Enabled = stored.Settings.Enabled && IsLocallyActivated(stored.Settings),
            EncryptionKey = backup.Settings.EncryptionKey
        } };
    }

    private bool IsLocallyActivated(S3SyncSettings settings) =>
        !_providers.TryGet(settings, out var factory)
        || factory is not ISyncProviderLocalActivation activation
        || activation.IsLocallyActivated(settings);

    public async Task<(bool HasKey, bool Enabled, long Generation)> LocalBackupStateAsync(CancellationToken token)
    {
        var account = await CheckLocalAccountAsync(token);
        var stored = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
        var backup = await _localBackupStore.LoadAsync(token, initializeIfMissing: false);
        if ((await CheckLocalAccountAsync(token)).SessionGeneration != account.SessionGeneration)
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        return (!string.IsNullOrWhiteSpace(backup.Settings.EncryptionKey), stored.Settings.Enabled && IsLocallyActivated(stored.Settings), account.SessionGeneration);
    }

    // Null means disable only. A key edit must never implicitly disable an
    // enabled connection or overwrite a concurrently changed provider profile.
    // When the dormant provider already has an uploaded snapshot under its old
    // key, keep that dormant profile's old key intact and write the replacement
    // key to the local backup store only: switching to another provider/prefix
    // or restoring a backup with the new key works, while re-enabling the same
    // remote directory still trips CheckKeyChangeAsync.
    public async Task SaveLocalBackupAsync(long generation, string? key, CancellationToken token)
    {
        await _syncGate.WaitAsync(token);
        try
        {
            var current = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
            var account = await CheckLocalAccountAsync(token);
            if (account.SessionGeneration != generation || (key is not null && current.Settings.Enabled && IsLocallyActivated(current.Settings)))
                throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
            var updated = current.Settings with
            {
                AccountRegion = account.Region, Enabled = false,
                EncryptionKey = key ?? current.Settings.EncryptionKey
            };
            var committedKey = await _settingsStore.LoadCommittedProfileKeyAsync(token) ?? current.Settings.EncryptionKey;
            var preserveDormantProviderKey = key is not null
                && !ReferenceEquals(_settingsStore, _localBackupStore)
                && committedKey != key
                && await HasUploadedSnapshotForAsync(current.DeviceId, current.Settings, token);
            if (!preserveDormantProviderKey
                && (!_settingsStore.IsAccountScoped || (account.IsLoggedIn && updated.AccountUserId == account.User!.Id
                    && updated.AccountServerUrl == account.ServerUrl)))
                await PersistSettingsAsync(current.DeviceId, current, updated, token);
            if (key is not null)
                await _localBackupStore.SaveAsync(current.DeviceId,
                    new S3SyncSettings { AccountRegion = account.Region, EncryptionKey = key }, token);
        }
        finally { _syncGate.Release(); }
    }

    private async Task<bool> HasUploadedSnapshotForAsync(string deviceId, S3SyncSettings settings, CancellationToken cancellationToken)
    {
        var state = await LoadStateAsync(NormalizeDeviceId(deviceId), BuildStorageIdentity(settings), cancellationToken);
        return state.LastUploadedSnapshot is not null;
    }

    private async Task<AccountStatus> CheckLocalAccountAsync(CancellationToken token)
    {
        if (_accounts is null || _features is not DeviceMembershipService { RequireSyncBuyout: true })
            throw new InvalidOperationException();
        var account = await _accounts.GetStatusAsync(validateSession: false, cancellationToken: token);
        if (account.RequiresDataRestart || account.Region != _dataRegion)
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        return account;
    }

    private async Task CheckKeyChangeAsync(string deviceId, S3SyncStoredSettings current,
        S3SyncSettings normalized, CancellationToken cancellationToken)
    {
        var committedKey = await _settingsStore.LoadCommittedProfileKeyAsync(cancellationToken) ?? current.Settings.EncryptionKey;
        if (committedKey != normalized.EncryptionKey
            && SameRemoteDirectory(current.Settings, normalized))
        {
            if (await HasUploadedSnapshotForAsync(deviceId, current.Settings, cancellationToken))
                throw new InvalidOperationException(current.Settings.Provider switch
                {
                    SyncProvider.ICloud => UiText.Get("当前 iCloud 同步空间使用原密钥，不能直接更换。"),
                    SyncProvider.OfficialCloud => UiText.Get("当前官方云同步空间使用原密钥，不能直接更换。"),
                    _ => UiText.Get("当前同步目录已使用原加密配置。更换密钥或启停加密时，请改用新的同步子目录，并在其他设备上配置相同的前缀和密钥。")
                });
        }
    }

    private async Task PersistSettingsAsync(string deviceId, S3SyncStoredSettings current,
        S3SyncSettings normalized, CancellationToken cancellationToken)
    {
        await CheckKeyChangeAsync(deviceId, current, normalized, cancellationToken);
        var local = normalized.Provider == SyncProvider.OfficialCloud
            ? OfficialCloudProviderFactory.RetainPersonalFields(normalized, current.Settings) : normalized;
        if (_settingsStore.IsAccountScoped && local.AccountUserId == Guid.Empty)
        {
            // EnterTransferAsync permits this only for a local-only disable/key
            // edit. Never persist a signed-out connection draft as a profile.
            var backup = await _localBackupStore.LoadAsync(cancellationToken, initializeIfMissing: false);
            if (backup.Settings.EncryptionKey == local.EncryptionKey) return;
            await _localBackupStore.SaveAsync(deviceId,
                new S3SyncSettings { AccountRegion = local.AccountRegion, EncryptionKey = local.EncryptionKey }, cancellationToken);
        }
        else await _settingsStore.SaveAsync(deviceId, local, cancellationToken);
    }

    /// <summary>
    /// Clears the local change-detection baseline after a portable backup has
    /// replaced the database and library. The next sync treats the imported
    /// package as the current local state instead of turning package omissions
    /// into deletion tombstones.
    /// </summary>
    public async Task ResetLocalBaselineAsync(
        string deviceId,
        CancellationToken cancellationToken = default)
    {
        deviceId = NormalizeDeviceId(deviceId);
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
            await ResetLocalBaselineCoreAsync(deviceId, cancellationToken);
        }
        finally
        {
            ResetEncryptionSession();
            _syncGate.Release();
        }
    }

    public Task TestConnectionAsync(S3SyncSettings settings, CancellationToken cancellationToken = default) =>
        TestConnectionCoreAsync(settings, useLocalKey: false, cancellationToken);

    public Task TestConnectionUsingLocalKeyAsync(S3SyncSettings settings, CancellationToken cancellationToken) =>
        TestConnectionCoreAsync(settings, useLocalKey: true, cancellationToken);

    private async Task TestConnectionCoreAsync(S3SyncSettings settings, bool useLocalKey, CancellationToken cancellationToken)
    {
        var normalized = NormalizeTransferSettings(settings);
        if (!useLocalKey) ThrowIfInvalid(normalized);

        using var session = await EnterTransferAsync(normalized, cancellationToken, preview: true);
        cancellationToken = session?.Token ?? cancellationToken;
        try
        {
            if (useLocalKey)
            {
                var current = await _settingsStore.LoadAsync(cancellationToken, initializeIfMissing: false);
                session?.RequireOwner(current.Settings with { AccountRegion = normalized.AccountRegion });
                normalized = normalized with { EncryptionKey = (await _localBackupStore.LoadAsync(cancellationToken, initializeIfMissing: false)).Settings.EncryptionKey };
                ThrowIfInvalid(normalized);
            }
            ResetEncryptionSession();
            using var client = CreateStore(normalized, session);
            // Validate every device snapshot before a probe: a supported older
            // device must not hide another device's incompatible protocol.
            // Serialize with sync so session key erasure cannot race decryption.
            var keys = await ListSnapshotKeysAsync(client, normalized, cancellationToken);
            foreach (var key in keys)
            {
                var payload = await DownloadObjectBytesAsync(client, key, cancellationToken);
                var snapshot = await DecodeSnapshotAsync(payload, normalized.EncryptionKey, cancellationToken);
                snapshot = await ResolveCloudHeadAsync(client, normalized, key, snapshot, cancellationToken);
                ValidateSnapshotCompatibility(snapshot);
            }
            await client.TestWriteAsync(normalized.Prefix, cancellationToken);
        }
        finally
        {
            ResetEncryptionSession();
            _syncGate.Release();
        }
    }

    /// Local-only summary for the sync details dialog. It reads the persisted
    /// baseline state and never contacts the remote object store.
    /// </summary>
    public async Task<S3SyncStatusSummary> GetStatusAsync(
        string deviceId,
        S3SyncSettings settings,
        CancellationToken cancellationToken = default) =>
        (await ReadStatusAsync(deviceId, settings, Timeout.Infinite, cancellationToken))!;

    /// <summary>Returns null while a transfer holds the baseline lock.</summary>
    public Task<S3SyncStatusSummary?> TryGetStatusAsync(
        string deviceId,
        S3SyncSettings settings,
        CancellationToken cancellationToken = default) =>
        ReadStatusAsync(deviceId, settings, 0, cancellationToken);

    private async Task<S3SyncStatusSummary?> ReadStatusAsync(
        string deviceId,
        S3SyncSettings settings,
        int lockTimeout,
        CancellationToken cancellationToken)
    {
        var normalized = S3SyncSettings.Normalize(settings);
        if (!_providers.TryGet(normalized, out _) || !await _settingsStore.CanReadProfileAsync(normalized, cancellationToken))
            return new S3SyncStatusSummary(null, 0, 0, 0, 0, 0, 0, null);
        deviceId = NormalizeDeviceId(deviceId);
        var storageIdentity = BuildStorageIdentity(normalized);
        if (!await _syncGate.WaitAsync(lockTimeout, cancellationToken)) return null;
        try
        {
            var state = await LoadStateAsync(deviceId, storageIdentity, cancellationToken);
            if (!await _settingsStore.CanReadProfileAsync(normalized, cancellationToken))
                return new S3SyncStatusSummary(null, 0, 0, 0, 0, 0, 0, null);
            var snapshot = state.LastUploadedSnapshot;
            return new S3SyncStatusSummary(
                state.LastSyncAt,
                state.RemoteBookIds?.Count ?? 0,
                state.RemoteOnlyFileHashes?.Count ?? 0,
                snapshot?.Books.Count ?? 0,
                snapshot?.Files.Count ?? 0,
                snapshot?.Annotations.Count ?? 0,
                snapshot?.Tombstones.Count ?? 0,
                snapshot?.CreatedAt);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    /// Downloads one book file on demand. A normal sync only writes the file's
    /// metadata to SQLite; opening the book is the explicit user action that
    /// fetches the content-addressed object.
    /// </summary>
    public async Task<string> EnsureBookFileDownloadedAsync(
        string deviceId,
        S3SyncSettings settings,
        BookFile file,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var normalized = NormalizeTransferSettings(settings);
        ThrowIfInvalid(normalized);
        using var session = await EnterTransferAsync(normalized, cancellationToken, downloadOnly: true);
        cancellationToken = session?.Token ?? cancellationToken;
        try
        {
            if (!IsSha256(file.Sha256))
                throw new InvalidDataException("同步文件缺少有效的 SHA-256 校验值。");
            var targetPath = ResolveDataPath(file.RelativePath);
            if (targetPath is null)
                throw new InvalidDataException("同步文件目标路径无效。");
            deviceId = NormalizeDeviceId(deviceId);
            ResetEncryptionSession();
            _encryptionSession = normalized.EncryptionKey.Length == 0
                ? null
                : CreateEncryptionSession(normalized.EncryptionKey);
            _paths.EnsureDirectories();

            var storageIdentity = BuildStorageIdentity(normalized);
            var state = await LoadStateAsync(deviceId, storageIdentity, cancellationToken);
            var retainedScope = session?.RetainedReadScope;
            using var client = retainedScope is { } scope
                ? CreateReadOnlyCloudStore(normalized, scope) : CreateStore(normalized, session);
            if (retainedScope is null)
                await InitializeBlobNamingForDownloadAsync(client, normalized, deviceId, storageIdentity, state, cancellationToken);
            progress?.Report(UiText.Get("正在下载《{0}》…", Path.GetFileName(file.RelativePath)));
            var needsDownload = true;
            if (File.Exists(targetPath))
            {
                try
                {
                    needsDownload = !string.Equals(
                        await GetCachedFileHashAsync(targetPath, cancellationToken),
                        file.Sha256,
                        StringComparison.OrdinalIgnoreCase);
                }
                catch (IOException)
                {
                    needsDownload = true;
                }
            }
            if (needsDownload && retainedScope is not null)
                await InitializeRetainedBookNamesAsync(client, normalized, state, cancellationToken);
            var fileProgress = progress as IProgress<S3SyncFileProgress>;
            var downloadFileName = Path.GetFileName(file.RelativePath);
            var staged = needsDownload
                ? await DownloadBlobToStagingAsync(
                    client,
                    normalized,
                    file.Sha256,
                    targetPath,
                    cancellationToken,
                    fileProgress is null ? null : (received, total) =>
                    {
                        var effectiveTotal = total > 0 ? total : Math.Max(1, file.Size);
                        fileProgress.Report(new(
                            S3SyncFileStage.Downloading,
                            0,
                            1,
                            downloadFileName,
                            effectiveTotal,
                            file.BookId,
                            Math.Min(received, effectiveTotal),
                            effectiveTotal));
                    })
                : null;
            if (staged is not null && fileProgress is not null)
            {
                var finalBytes = Math.Max(1, file.Size);
                fileProgress.Report(new(S3SyncFileStage.Downloaded, 1, 1, downloadFileName, finalBytes, file.BookId, finalBytes, finalBytes));
            }
            try
            {
                // Network I/O must not hold the library writer lease. Recheck
                // the live row under the same lease used by DeleteFileAsync/
                // DeleteAsync before publishing, so a format deleted meanwhile
                // is never resurrected at its old path.
                using var processLease = await AppDataProcessLock.AcquireAsync(_paths, cancellationToken);
                if (!await BookFileMatchesAsync(file, targetPath, cancellationToken))
                    throw new SyncedBookFileChangedException(
                        "该书籍格式已在下载期间被删除或更改，已取消写入。",
                        file.RelativePath);

                if (staged is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PublishStagedSyncBlob(staged.Path, targetPath, overwrite: session?.RetainedReadScope is null);
                    progress?.Report(UiText.Get("已下载 {0}", Path.GetFileName(targetPath)));
                }

                state.DeviceId = deviceId;
                state.StorageIdentity = storageIdentity;
                state.RemoteOnlyFileHashes = (state.RemoteOnlyFileHashes ?? [])
                    .Where(hash => !string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                await SaveStateAsync(state, cancellationToken);
                return targetPath;
            }
            finally
            {
                if (staged is not null)
                    TryDeleteSyncPartialFile(staged.Path);
            }
        }
        finally
        {
            ResetEncryptionSession();
            _syncGate.Release();
        }
    }

    /// <summary>
    /// Returns the four-state badge value for the supplied local library view.
    /// The comparison uses only the local metadata baseline and file existence;
    /// it never contacts the remote object store.
    /// </summary>
    public Task<IReadOnlyDictionary<Guid, BookSyncStatus>> GetBookSyncStatusesAsync(
        string deviceId,
        S3SyncSettings settings,
        IReadOnlyCollection<Book> books,
        CancellationToken cancellationToken = default) =>
        GetBookSyncStatusesCoreAsync(deviceId, settings, books, allowCachedWhenBusy: false, cancellationToken);

    /// <summary>
    /// Non-blocking variant for UI shelf refreshes: if a sync pass currently
    /// holds <see cref="_syncGate"/> and the immutable badge index for the same
    /// target is already warm, computes live file-existence statuses immediately
    /// instead of waiting on the gate (preventing timeout badge flicker).
    /// </summary>
    public Task<IReadOnlyDictionary<Guid, BookSyncStatus>> TryGetBookSyncStatusesAsync(
        string deviceId,
        S3SyncSettings settings,
        IReadOnlyCollection<Book> books,
        CancellationToken cancellationToken = default) =>
        GetBookSyncStatusesCoreAsync(deviceId, settings, books, allowCachedWhenBusy: true, cancellationToken);

    private async Task<IReadOnlyDictionary<Guid, BookSyncStatus>> GetBookSyncStatusesCoreAsync(
        string deviceId,
        S3SyncSettings settings,
        IReadOnlyCollection<Book> books,
        bool allowCachedWhenBusy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(books);
        var statuses = books.ToDictionary(book => book.Id, _ => BookSyncStatus.NotSynced);
        var normalized = S3SyncSettings.Normalize(settings);
        if (!normalized.IsConfigured || !_providers.TryGet(normalized, out _)
            || !await _settingsStore.CanReadProfileAsync(normalized, cancellationToken)) return statuses;

        var normalizedDeviceId = NormalizeDeviceId(deviceId);
        var storageIdentity = BuildStorageIdentity(normalized);

        var acquired = allowCachedWhenBusy && await _syncGate.WaitAsync(0, cancellationToken);
        if (allowCachedWhenBusy && !acquired)
        {
            var cached = _badgeIndex;
            if (cached is not null
                && string.Equals(cached.DeviceId, normalizedDeviceId, StringComparison.Ordinal)
                && string.Equals(cached.StorageIdentity, storageIdentity, StringComparison.Ordinal))
            {
                return ComputeBookSyncStatuses(cached, books);
            }
            await _syncGate.WaitAsync(cancellationToken);
        }
        else if (!allowCachedWhenBusy)
        {
            // The local state file is replaced during SyncAsync. Serialize this
            // read with the same gate so callers waiting for post-sync badges
            // never observe a stale pre-write baseline.
            await _syncGate.WaitAsync(cancellationToken);
        }
        try
        {
            var state = await LoadBadgeStateAsync(
                normalizedDeviceId,
                storageIdentity,
                cancellationToken);
            var baseline = state.LastUploadedSnapshot;
            if (baseline is null || !await _settingsStore.CanReadProfileAsync(normalized, cancellationToken)) return statuses;

            var index = _badgeIndex;
            if (index is null || !ReferenceEquals(index.State, state))
            {
                index = new BadgeIndex(state, normalizedDeviceId, storageIdentity);
                _badgeIndex = index;
            }
            return ComputeBookSyncStatuses(index, books);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private Dictionary<Guid, BookSyncStatus> ComputeBookSyncStatuses(
        BadgeIndex index,
        IReadOnlyCollection<Book> books)
    {
        var statuses = books.ToDictionary(book => book.Id, _ => BookSyncStatus.NotSynced);
        var remoteBookIds = index.RemoteBooks;
        var remoteOnlyFileHashes = index.RemoteHashes;
        var booksById = index.Books;
        var filesByBook = index.Files;
        foreach (var book in books)
        {
            var baselineBook = booksById.GetValueOrDefault(book.Id);
            var baselineFiles = filesByBook[book.Id];
            if (baselineBook is null
                || book.UpdatedAt != baselineBook.UpdatedAt
                || !BookFilesMatchBaseline(book.Files, baselineFiles))
            {
                statuses[book.Id] = BookSyncStatus.NotSynced;
                continue;
            }

            var hasRemoteOnlyFile = book.Files.Any(file => remoteOnlyFileHashes.Contains(file.Sha256));
            var hasLocalFile = book.Files.Any(file =>
            {
                if (remoteOnlyFileHashes.Contains(file.Sha256)) return false;
                var path = ResolveDataPath(file.RelativePath);
                return path is not null && File.Exists(path);
            });
            if (!remoteBookIds.Contains(book.Id) && !hasRemoteOnlyFile && hasLocalFile)
            {
                statuses[book.Id] = BookSyncStatus.Synced;
                continue;
            }

            statuses[book.Id] = hasLocalFile
                ? BookSyncStatus.Downloaded
                : BookSyncStatus.NotDownloaded;
        }
        return statuses;
    }

    private static bool BookFilesMatchBaseline(
        IEnumerable<BookFile> currentFiles,
        IEnumerable<S3SyncBookFile> baselineFiles)
    {
        var current = currentFiles.ToArray();
        var baseline = baselineFiles.ToArray();
        return current.Length == baseline.Length
            && current.All(file => baseline.Any(remote =>
                remote.Id == file.Id
                && string.Equals(remote.Format, file.Format, StringComparison.OrdinalIgnoreCase)
                && remote.Size == file.Size
                && string.Equals(remote.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)));
    }
}
