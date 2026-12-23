using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncSettingsStore
{
    // Keep the old file read-only. Even a signed-out key edit must leave a
    // legacy owner's original connection, key and activation state intact.
    private AccountRegion? _backupRegion { get; init; }
    private bool _readOnlyLegacy { get; init; }
    private bool _isProfile { get; init; }
    private S3SyncSettingsStore LegacyStore() => new(_paths, _protector) { _readOnlyLegacy = true };
    internal Task<S3SyncStoredSettings> LoadLegacyAsync(CancellationToken token) =>
        LegacyStore().LoadAsync(token, initializeIfMissing: false);

    internal static S3SyncSettingsStore LocalBackup(AppPaths paths, ISecretProtector protector, AccountRegion region) =>
        new(paths, protector) { _fileName = "sync-backup-key.json", _backupRegion = region };

    private static bool IsUnbound(S3SyncSettings settings) =>
        settings.AccountUserId == Guid.Empty && settings.AccountServerUrl.Length == 0;

    private readonly AccountService? _accounts;
    private readonly AccountRegion? _dataRegion;
    internal bool IsAccountScoped => _accounts is not null;

    internal S3SyncSettingsStore(AppPaths paths, ISecretProtector protector, AccountService accounts, AccountRegion region)
        : this(paths, protector)
    {
        _accounts = accounts;
        _dataRegion = region;
    }

    // No email, endpoint or user ID appears in a filename. Channel isolation also
    // applies when two build channels happen to use the same account endpoint.
    internal static string ProfileIdentity(AccountRegion region, string server, Guid user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"libzora:sync-profile:v1|{Channel}|{(int)region}|{server}|{user:N}"))).ToLowerInvariant();

    private static string Channel => AccountServerEndpoints.IsFullBetaBuild ? "beta"
        : AccountServerEndpoints.IsProductionBuild ? "production"
        : AccountServerEndpoints.IsAppleStoreKitSandboxBuild ? "apple-sandbox" : "development";

    private S3SyncSettingsStore ProfileStore(AccountStatus account) => new(_paths, _protector)
    {
        _isProfile = true,
        _fileName = $"sync-accounts/{ProfileIdentity(account.Region, account.ServerUrl, account.User!.Id)}.json"
    };

    internal async Task<bool> CanReadProfileAsync(S3SyncSettings settings, CancellationToken token)
    {
        if (_accounts is null) return true;
        var account = await _accounts.GetStatusAsync(cancellationToken: token);
        return account.IsLoggedIn && !account.RequiresDataRestart && account.Region == _dataRegion && Owns(settings, account);
    }

    private static bool Owns(S3SyncSettings settings, AccountStatus account) =>
        settings.AccountRegion == account.Region && settings.AccountUserId == account.User?.Id
        && settings.AccountServerUrl == account.ServerUrl;

    /// <summary>
    /// Returns the encryption key last committed to the active account's persisted
    /// sync profile without overlaying the device-local backup key, or null when no
    /// owned account-scoped profile exists.
    /// </summary>
    internal async Task<string?> LoadCommittedProfileKeyAsync(CancellationToken token)
    {
        if (_accounts is null) return null;
        var account = await _accounts.GetStatusAsync(cancellationToken: token);
        if (!account.IsLoggedIn || account.RequiresDataRestart || account.Region != _dataRegion)
            return null;
        var store = ProfileStore(account);
        var exists = File.Exists(store.SettingsPath);
        var stored = await (exists ? store : LegacyStore()).LoadAsync(token, initializeIfMissing: false);
        return Owns(stored.Settings, account) ? stored.Settings.EncryptionKey : null;
    }

    private async Task<S3SyncStoredSettings> LoadAccountProfileAsync(CancellationToken token, bool initializeIfMissing)
    {
        var account = await _accounts!.GetStatusAsync(cancellationToken: token);
        if (account.RequiresDataRestart || account.Region != _dataRegion)
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        var local = LocalBackup(_paths, _protector, account.Region);
        var backup = await local.LoadAsync(token, initializeIfMissing);
        // The backup key is device-local. It may be reused only after explicit
        // first-enable confirmation; never expose old connection credentials.
        var empty = backup with
        {
            Settings = new S3SyncSettings { AccountRegion = account.Region, EncryptionKey = backup.Settings.EncryptionKey },
            ActivationBinding = null, Suspended = false, LibrarySyncConfirmed = false
        };
        if (!account.IsLoggedIn)
        {
            // An enabled, unbound connection from an ungated host is paused.
            // Do not disclose even the presence of another account's profile.
            var legacy = (await LoadLegacyAsync(token)).Settings;
            return empty with { Suspended = IsUnbound(legacy) && legacy.AccountRegion == account.Region && legacy.Enabled };
        }
        var store = ProfileStore(account);
        var exists = File.Exists(store.SettingsPath);
        var stored = await (exists ? store : LegacyStore()).LoadAsync(token, initializeIfMissing: false);
        // An unbound legacy connection has no provable owner. Keep it on disk,
        // but never automatically reveal or claim it for whichever account logs
        // in first. Only a complete matching legacy binding may become a draft.
        if (!Owns(stored.Settings, account)) return empty;
        if (!exists && stored.Settings.Enabled)
            stored = stored with { LibrarySyncConfirmed = true };
        if (stored.Settings.EncryptionKey != backup.Settings.EncryptionKey)
            stored = stored with { Settings = stored.Settings with { EncryptionKey = backup.Settings.EncryptionKey } };
        var scope = new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, account.SessionGeneration);
        var binding = await _accounts.GetSyncSessionBindingAsync(scope, token);
        if (binding is null) throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        if (stored.Settings.Enabled && (stored.ActivationBinding is null || stored.ActivationBinding != binding))
            stored = stored with { Settings = stored.Settings with { Enabled = false }, Suspended = true };
        return stored;
    }

    internal async Task SaveCloudResetProfileAsync(string deviceId, S3SyncSettings settings, CancellationToken token)
    {
        if (settings.Provider != SyncProvider.OfficialCloud || settings.Enabled || settings.OfficialCloudGeneration <= 0)
            throw new InvalidOperationException("Invalid reset profile.");
        if (_accounts is null)
        {
            await SaveFileAsync(deviceId, settings, token, librarySyncConfirmed: false);
            return;
        }
        var account = await _accounts.GetStatusAsync(cancellationToken: token);
        if (!account.IsLoggedIn || account.RequiresDataRestart || account.Region != _dataRegion || !Owns(settings, account))
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        var store = ProfileStore(account);
        Directory.CreateDirectory(Path.GetDirectoryName(store.SettingsPath)!);
        await store.SaveFileAsync(deviceId, settings, token, librarySyncConfirmed: false);
    }

    private async Task SaveAccountProfileAsync(string deviceId, S3SyncSettings settings, CancellationToken token)
    {
        var account = await _accounts!.GetStatusAsync(cancellationToken: token);
        if (!account.IsLoggedIn || account.RequiresDataRestart || account.Region != _dataRegion || !Owns(settings, account))
            throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        var scope = new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, account.SessionGeneration);
        var binding = await _accounts.GetSyncSessionBindingAsync(scope, token);
        if (binding is null) throw new DeviceFeatureRequiredException(SyncBuyoutSession.SignIn);
        var store = ProfileStore(account);
        Directory.CreateDirectory(Path.GetDirectoryName(store.SettingsPath)!);
        var previous = await store.LoadAsync(token, initializeIfMissing: false);
        if (File.Exists(store.SettingsPath) && !Owns(previous.Settings, account))
            throw new InvalidDataException(UiText.Get("无法读取同步详情"));
        // A failed key write must not leave an active profile behind.
        var local = LocalBackup(_paths, _protector, account.Region);
        var backup = await local.LoadAsync(token, initializeIfMissing: false);
        if (settings.Enabled && string.IsNullOrWhiteSpace(backup.Settings.EncryptionKey) && !string.IsNullOrWhiteSpace(settings.EncryptionKey))
            await local.SaveAsync(deviceId, backup.Settings with { EncryptionKey = settings.EncryptionKey }, token);
        await store.SaveFileAsync(deviceId, settings, token, settings.Enabled ? binding : null,
            settings.Enabled || previous.LibrarySyncConfirmed);
    }
}
