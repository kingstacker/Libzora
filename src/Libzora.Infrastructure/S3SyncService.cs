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
/// An on-demand download completed after its BookFiles row was deleted or
/// changed. Callers must not treat the staged bytes as a valid local file.
/// </summary>
public sealed class SyncedBookFileChangedException(string message, string relativePath) : IOException(message)
{
    public string RelativePath { get; } = relativePath;
}

/// <summary>
/// S3/WebDAV synchronisation for Libzora's logical data.
///
/// The live SQLite database is never placed in the bucket. Each device owns a
/// compressed snapshot and book bytes are stored as content-addressed objects
/// (keyed names when encrypted). Snapshots are merged by stable IDs/content hashes,
/// and timestamped tombstones carry deletions between devices. This follows
/// the important part of SiYuan/dejavu's design while keeping Libzora's
/// existing SQLite schema and reader services intact.
/// </summary>

public sealed partial class S3SyncService : ISyncService
{
    // Keyed object names and padded blobs require reader 6. Future additive
    // changes can still be read when MinimumReaderVersion explicitly permits it.
    private const int SnapshotVersion = 6;
    private const long MaxSnapshotBytes = 256L * 1024 * 1024;
    private const int EncryptionSaltBytes = 16;
    private const int EncryptionNonceBytes = 12;
    private const int EncryptionTagBytes = 16;
    private const int EncryptionKeyBytes = 32;
    private const int EncryptionIterations = 120_000;
    private const int BlobEncryptionChunkBytes = 1024 * 1024;
    private const double LargeDeletionRatio = 0.50;
    private const int LargeDeletionMinimumEntities = 10;
    private static readonly TimeSpan RetiredDeviceSnapshotRetention = TimeSpan.FromDays(365);
    private static readonly TimeSpan UnreferencedBlobRetention = TimeSpan.FromDays(30);
    private static readonly byte[] EncryptionMagic = Encoding.ASCII.GetBytes("LIBZORA-SYNC1");
    private static readonly byte[] StreamingEncryptionMagic = Encoding.ASCII.GetBytes("LIBZORA-SYNC2");
    private static readonly byte[] PaddedEncryptionMagic = Encoding.ASCII.GetBytes("LIBZORA-SYNC3");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly AppPaths _paths;
    private readonly S3SyncSettingsStore _settingsStore;
    private readonly S3SyncSettingsStore _localBackupStore;
    private readonly SyncProviderRegistry _providers;
    private readonly Func<S3SyncSettings, ISyncObjectStore>? _storeFactoryOverride;
    private readonly IDeviceFeatureAccess _features;
    private readonly AccountService? _accounts;
    private readonly AccountRegion? _dataRegion;
    private readonly AppSettingsStore _appSettingsStore;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CachedFileHash> _fileHashCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]> _derivedEncryptionKeys =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _legacyBlobGate = new(1, 1);
    private IReadOnlyDictionary<string, string>? _legacyBlobKeys;
    private EncryptionSession? _encryptionSession;

    private sealed record CachedFileHash(long Length, DateTime LastWriteTimeUtc, string Sha256);

    private sealed class EncryptionSession
    {
        public EncryptionSession(string passphrase, byte[] salt, byte[] key)
        {
            Passphrase = passphrase;
            Salt = salt;
            Key = key;
        }

        public string Passphrase { get; }
        public byte[] Salt { get; }
        public byte[] Key { get; }
    }

    public S3SyncService(AppPaths paths, ISecretProtector protector)
        : this(paths, protector, SyncProviderRegistry.CreateDefault(), features: null)
    {
    }

    public S3SyncService(AppPaths paths, ISecretProtector protector, SyncProviderRegistry providers,
        IDeviceFeatureAccess? features = null)
        : this(paths, protector, providers, features, storeFactoryOverride: null)
    {
    }

    public S3SyncService(AppPaths paths, ISecretProtector protector, AccountService accounts, AccountRegion dataRegion,
        IDeviceFeatureAccess? features = null)
        : this(paths, protector, accounts, dataRegion, features, SyncProviderRegistry.CreateDefault())
    {
    }

    /// <summary>
    /// Composition overload for platform heads that register additional sync
    /// providers. The caller should start from
    /// <see cref="SyncProviderRegistry.CreateDefault"/> and add factories;
    /// the built-in S3/WebDAV behavior is unchanged.
    /// </summary>
    public S3SyncService(AppPaths paths, ISecretProtector protector, AccountService accounts, AccountRegion dataRegion,
        IDeviceFeatureAccess? features, SyncProviderRegistry providers)
        : this(paths, protector, providers, features ?? new DeviceMembershipService(accounts))
    {
        _accounts = accounts;
        _dataRegion = dataRegion;
        if (_features is DeviceMembershipService { RequireSyncBuyout: true })
        {
            _settingsStore = new S3SyncSettingsStore(paths, protector, accounts, dataRegion);
            _localBackupStore = S3SyncSettingsStore.LocalBackup(paths, protector, dataRegion);
        }
    }

    internal S3SyncService(AppPaths paths, ISecretProtector protector, Func<S3SyncSettings, IAmazonS3> clientFactory,
        IDeviceFeatureAccess? features = null)
        : this(paths, protector, SyncProviderRegistry.CreateDefault(), features,
            settings => new S3SyncObjectStore(settings, clientFactory(settings)))
    {
    }

    internal S3SyncService(AppPaths paths, ISecretProtector protector, Func<S3SyncSettings, ISyncObjectStore> clientFactory,
        IDeviceFeatureAccess? features = null)
        : this(paths, protector, SyncProviderRegistry.CreateDefault(), features, clientFactory)
    {
    }

    private S3SyncService(AppPaths paths, ISecretProtector protector, SyncProviderRegistry providers,
        IDeviceFeatureAccess? features, Func<S3SyncSettings, ISyncObjectStore>? storeFactoryOverride = null)
    {
        _paths = paths;
        _providers = providers;
        _storeFactoryOverride = storeFactoryOverride;
        _features = features ?? DeniedDeviceFeatureAccess.Instance;
        _settingsStore = _localBackupStore = new S3SyncSettingsStore(paths, protector);
        _appSettingsStore = new AppSettingsStore(paths);
    }

    // Both inputs are normalized. A reload allocates new dictionaries even
    // when the imported provider's options and protected values are unchanged.
    private static bool SameSavedProfile(S3SyncSettings saved, S3SyncSettings draft)
    {
        if (saved.Provider == SyncProvider.OfficialCloud && draft.Provider == SyncProvider.OfficialCloud)
            return OfficialCloudProviderFactory.TransferSettings(saved) == OfficialCloudProviderFactory.TransferSettings(draft);
        static bool SameBag(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b) =>
            a is null ? b is null : b is not null && a.Count == b.Count
                && a.All(pair => b.TryGetValue(pair.Key, out var value) && pair.Value == value);

        return saved == draft with { ProviderOptions = saved.ProviderOptions, ProviderSecrets = saved.ProviderSecrets }
            && SameBag(saved.ProviderOptions, draft.ProviderOptions)
            && SameBag(saved.ProviderSecrets, draft.ProviderSecrets);
    }

    private bool RequiresVerifiedMembership(S3SyncSettings settings) =>
        _features is DeviceMembershipService { RequireSyncBuyout: true }
        || (_providers.TryGet(settings, out var factory) && factory is ISyncProviderVerifiedMembership);

    private DeviceMembershipService VerifiedMembership()
    {
        if (_features is DeviceMembershipService { RequireSyncBuyout: true } membership)
            return membership;
        if (_accounts is not { } accounts)
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        return new DeviceMembershipService(accounts) { RequireSyncBuyout = true };
    }

    // Bind the caller before queuing, then verify against the account service
    // inside the transfer gate. Legacy clients keep their existing preflight.
    private async Task<SyncBuyoutSession?> EnterTransferAsync(S3SyncSettings settings,
        CancellationToken token, bool saving = false, bool preview = false, bool requireVerifiedSave = false,
        bool downloadOnly = false, string? prefetchSnapshotsExcludeDeviceId = null)
    {
        if (!RequiresVerifiedMembership(settings))
        {
            if (!saving) await _features.EnsureFeatureAsync(MemberEntitlements.SyncFeature(settings.Provider), token);
            await _syncGate.WaitAsync(token);
            return null;
        }

        if (saving && !requireVerifiedSave && !settings.Enabled)
        {
            // A local-only disable or backup key edit must stay available offline.
            // No provider, account, credentials or auto-sync edits are exempt.
            await _syncGate.WaitAsync(token);
            try
            {
                var current = (await _settingsStore.LoadAsync(token, initializeIfMissing: false)).Settings;
                var local = current with { Enabled = false, EncryptionKey = settings.EncryptionKey,
                    AccountRegion = _dataRegion ?? current.AccountRegion };
                if (SameSavedProfile(local, settings)) return null;
            }
            catch { _syncGate.Release(); throw; }
            _syncGate.Release();
        }

        var session = await VerifiedMembership().TrackSyncAsync(settings.Provider, token);
        try
        {
            await _syncGate.WaitAsync(session.Token);
            try
            {
                session.Bind(settings, allowUnbound: saving || preview);
                if (!saving && !preview)
                {
                    // An automatic run or deferred download may have queued
                    // before a disable, provider change or credential edit.
                    var saved = await _settingsStore.LoadAsync(session.Token, initializeIfMissing: false);
                    if (!saved.Settings.Enabled || !SameSavedProfile(saved.Settings, settings))
                        throw new DeviceFeatureRequiredException(SyncBuyoutSession.Unbound);
                }
                if (downloadOnly) await session.AuthorizeDownloadAsync();
                else if (prefetchSnapshotsExcludeDeviceId is not null && settings.Provider == SyncProvider.OfficialCloud)
                    await session.AuthorizeAsync(settings.OfficialCloudGeneration, prefetchSnapshotsExcludeDeviceId);
                else await session.AuthorizeAsync();
            }
            catch { _syncGate.Release(); throw; }
            return session;
        }
        catch { session.Dispose(); throw; }
    }
}
