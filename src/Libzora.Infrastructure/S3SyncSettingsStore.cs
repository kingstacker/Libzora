using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Persists sync connection metadata as JSON while keeping credentials and the
/// optional client-side encryption key protected in the platform secret store.
/// The device id is intentionally stable and is used as the owner's snapshot
/// prefix in the shared bucket.
/// </summary>
public sealed partial class S3SyncSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly AppPaths _paths;
    private readonly ISecretProtector _protector;

    public S3SyncSettingsStore(AppPaths paths, ISecretProtector protector)
    {
        _paths = paths;
        _protector = protector;
    }

    private string _fileName { get; init; } = "s3-sync-settings.json";
    public string SettingsPath => Path.Combine(_paths.Data, _fileName);

    public async Task<S3SyncStoredSettings> LoadAsync(
        CancellationToken cancellationToken = default,
        bool initializeIfMissing = true)
    {
        if (_accounts is not null) return await LoadAccountProfileAsync(cancellationToken, initializeIfMissing);
        _paths.EnsureDirectories();
        if (!File.Exists(SettingsPath))
        {
            if (_backupRegion is { } region)
            {
                var legacyStore = LegacyStore();
                var legacy = await legacyStore.LoadAsync(cancellationToken, initializeIfMissing: false);
                var key = legacy.Settings.AccountRegion == region
                    ? legacy.Settings.EncryptionKey : string.Empty;
                if (initializeIfMissing && !File.Exists(legacyStore.SettingsPath))
                {
                    await SaveFileAsync(legacy.DeviceId, new S3SyncSettings { AccountRegion = region }, cancellationToken, createOnly: true);
                    return await LoadAsync(cancellationToken, initializeIfMissing: false);
                }
                return new(legacy.DeviceId, new S3SyncSettings { AccountRegion = region, EncryptionKey = key });
            }
            var initial = new S3SyncStoredSettings(Guid.NewGuid().ToString("N"), new S3SyncSettings());
            if (initializeIfMissing)
                await SaveAsync(initial.DeviceId, initial.Settings, cancellationToken);
            return initial;
        }

        try
        {
            await using var stream = new FileStream(
                SettingsPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                81920,
                useAsync: true);
            var persisted = await JsonSerializer.DeserializeAsync<PersistedS3SyncSettings>(
                stream,
                JsonOptions,
                cancellationToken);
            if (persisted is null) throw new JsonException();

            if (_backupRegion is { } expectedRegion && persisted.AccountRegion != expectedRegion)
                throw new InvalidDataException(UiText.Get("无法读取同步详情"));
            var deviceId = NormalizeDeviceId(persisted.DeviceId);
            var settings = S3SyncSettings.Normalize(new S3SyncSettings
            {
                Provider = persisted.Provider,
                ProviderChosenByUser = persisted.ProviderChosenByUser ?? false,
                Enabled = persisted.Enabled,
                AutomaticSyncEnabled = persisted.AutomaticSyncEnabled,
                DownloadBookFilesOnSync = persisted.DownloadBookFilesOnSync,
                IntervalMinutes = persisted.IntervalMinutes,
                Endpoint = persisted.Endpoint ?? string.Empty,
                AccessKey = Unprotect(persisted.ProtectedAccessKey),
                SecretKey = Unprotect(persisted.ProtectedSecretKey),
                WebDavEndpoint = persisted.WebDavEndpoint ?? string.Empty,
                WebDavUsername = Unprotect(persisted.ProtectedWebDavUsername),
                WebDavPassword = Unprotect(persisted.ProtectedWebDavPassword),
                ICloudAccountIdentity = persisted.ICloudAccountIdentity ?? string.Empty,
                Bucket = persisted.Bucket ?? string.Empty,
                Region = persisted.Region ?? "us-east-1",
                PathStyle = persisted.PathStyle,
                SkipTlsVerify = persisted.SkipTlsVerify,
                TimeoutSeconds = persisted.TimeoutSeconds,
                ConcurrentRequests = persisted.ConcurrentRequests,
                Prefix = persisted.Prefix ?? "libzora",
                PersonalStoragePrefix = persisted.PersonalStoragePrefix ?? "",
                AccountRegion = persisted.AccountRegion,
                AccountServerUrl = persisted.AccountServerUrl ?? string.Empty,
                AccountUserId = persisted.AccountUserId,
                OfficialCloudGeneration = persisted.OfficialCloudGeneration,
                EncryptionKey = Unprotect(persisted.ProtectedEncryptionKey),
                CustomProviderId = persisted.CustomProviderId ?? string.Empty,
                ProviderOptions = persisted.ProviderOptions,
                ProviderSecrets = UnprotectBag(persisted.ProtectedProviderSecrets)
            });

            // Older settings files predate the explicit-choice flag. Preserve
            // their custom connection; a removed official-cloud choice needs user review.
            if (persisted.ProviderChosenByUser is null && persisted.Provider is not (SyncProvider.AccountServer or SyncProvider.OfficialCloud)
                && (settings.Provider is SyncProvider.WebDav or SyncProvider.ICloud
                    || !string.IsNullOrWhiteSpace(settings.Endpoint)
                    || !string.IsNullOrWhiteSpace(settings.AccessKey)
                    || !string.IsNullOrWhiteSpace(settings.SecretKey)
                    || !string.IsNullOrWhiteSpace(settings.Bucket)))
                settings = settings with { ProviderChosenByUser = true };

            // An unavailable machine-bound credential is not an intentional
            // anonymous WebDAV configuration. Never auto-connect anonymously
            // after copying settings to a machine that cannot decrypt them.
            if (settings.Provider == SyncProvider.WebDav
                && ((!string.IsNullOrEmpty(persisted.ProtectedWebDavUsername) && settings.WebDavUsername.Length == 0)
                    || (!string.IsNullOrEmpty(persisted.ProtectedWebDavPassword) && settings.WebDavPassword.Length == 0)))
                settings = settings with { Enabled = false };

            // Non-initializing reads can run under SettingsWriteLock during a guarded import.
            if (initializeIfMissing && !_readOnlyLegacy && !string.Equals(deviceId, persisted.DeviceId, StringComparison.Ordinal))
                await SaveFileAsync(deviceId, settings, cancellationToken, persisted.ActivationBinding, persisted.LibrarySyncConfirmed);
            return new S3SyncStoredSettings(deviceId, settings)
            {
                ActivationBinding = persisted.ActivationBinding,
                LibrarySyncConfirmed = persisted.LibrarySyncConfirmed
            };
        }
        catch (Exception exception) when (exception is IOException
            or JsonException
            or FormatException
            or CryptographicException
            or Win32Exception)
        {
            if (_backupRegion.HasValue) SecretStoreGuard.MarkUnreadable(SettingsPath);
            // A malformed or machine-bound secret must not prevent the app
            // from opening. The user can re-enter the sync credentials.
            return new S3SyncStoredSettings(Guid.NewGuid().ToString("N"), new S3SyncSettings());
        }
        catch (SecretStoreUnavailableException)
        {
            // The Keychain is locked or access was refused. The encrypted
            // credentials are still valid, so keep sync off for this run and
            // refuse saves that would overwrite them with empty values.
            SecretStoreGuard.MarkUnreadable(SettingsPath);
            return new S3SyncStoredSettings(Guid.NewGuid().ToString("N"), new S3SyncSettings());
        }
    }

    public Task SaveAsync(string deviceId, S3SyncSettings settings, CancellationToken cancellationToken = default) =>
        _accounts is not null ? SaveAccountProfileAsync(deviceId, settings, cancellationToken)
            : SaveFileAsync(deviceId, settings, cancellationToken);

    private async Task SaveFileAsync(string deviceId, S3SyncSettings settings, CancellationToken cancellationToken,
        string? activationBinding = null, bool librarySyncConfirmed = false, bool createOnly = false)
    {
        DataRootMigrationState.ThrowIfActive(_paths);
        SecretStoreGuard.ThrowIfUnreadable(SettingsPath);
        using var lease = await SettingsWriteLock.AcquireAsync(_paths, cancellationToken);
        if (createOnly && File.Exists(SettingsPath)) return;
        _paths.EnsureDirectories();
        var normalized = S3SyncSettings.Normalize(settings);
        var persisted = new PersistedS3SyncSettings
        {
            DeviceId = NormalizeDeviceId(deviceId),
            ActivationBinding = activationBinding,
            LibrarySyncConfirmed = librarySyncConfirmed,
            Provider = normalized.Provider,
            ProviderChosenByUser = normalized.ProviderChosenByUser,
            Enabled = normalized.Enabled,
            AutomaticSyncEnabled = normalized.AutomaticSyncEnabled,
            DownloadBookFilesOnSync = normalized.DownloadBookFilesOnSync,
            IntervalMinutes = normalized.IntervalMinutes,
            Endpoint = normalized.Endpoint,
            ProtectedAccessKey = Protect(normalized.AccessKey),
            ProtectedSecretKey = Protect(normalized.SecretKey),
            WebDavEndpoint = normalized.WebDavEndpoint,
            ProtectedWebDavUsername = Protect(normalized.WebDavUsername),
            ProtectedWebDavPassword = Protect(normalized.WebDavPassword),
            ICloudAccountIdentity = normalized.ICloudAccountIdentity,
            Bucket = normalized.Bucket,
            Region = normalized.Region,
            PathStyle = normalized.PathStyle,
            SkipTlsVerify = normalized.SkipTlsVerify,
            TimeoutSeconds = normalized.TimeoutSeconds,
            ConcurrentRequests = normalized.ConcurrentRequests,
            Prefix = normalized.Prefix,
            PersonalStoragePrefix = normalized.PersonalStoragePrefix.Length == 0 ? null : normalized.PersonalStoragePrefix,
            AccountRegion = normalized.AccountRegion,
            AccountServerUrl = normalized.AccountServerUrl,
            AccountUserId = normalized.AccountUserId,
            OfficialCloudGeneration = normalized.OfficialCloudGeneration,
            ProtectedEncryptionKey = Protect(normalized.EncryptionKey),
            CustomProviderId = string.IsNullOrEmpty(normalized.CustomProviderId) ? null : normalized.CustomProviderId,
            ProviderOptions = normalized.ProviderOptions is { Count: > 0 }
                ? new Dictionary<string, string>(normalized.ProviderOptions, StringComparer.Ordinal)
                : null,
            ProtectedProviderSecrets = ProtectBag(normalized.ProviderSecrets)
        };

        var temporaryPath = SettingsPath + ".tmp";
        await using (var stream = new FileStream(
            temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, persisted, JsonOptions, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        SettingsFile.Publish(temporaryPath, SettingsPath);
    }

    private string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return Convert.ToBase64String(_protector.Protect(Encoding.UTF8.GetBytes(value)));
    }

    private string Unprotect(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        try
        {
            return Encoding.UTF8.GetString(_protector.Unprotect(Convert.FromBase64String(value)));
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or Win32Exception)
        {
            if (_backupRegion.HasValue || _isProfile) throw;
            return string.Empty;
        }
    }

    private static string NormalizeDeviceId(string? deviceId) =>
        Guid.TryParseExact(deviceId, "N", out var parsed)
            ? parsed.ToString("N")
            : Guid.NewGuid().ToString("N");

    private sealed class PersistedS3SyncSettings
    {
        public string? DeviceId { get; set; }
        public SyncProvider Provider { get; set; }
        public bool? ProviderChosenByUser { get; set; }
        public bool Enabled { get; set; }
        public bool AutomaticSyncEnabled { get; set; } = true;
        public bool DownloadBookFilesOnSync { get; set; }
        public int IntervalMinutes { get; set; } = 30;
        public string? Endpoint { get; set; }
        public string? ProtectedAccessKey { get; set; }
        public string? ProtectedSecretKey { get; set; }
        public string? WebDavEndpoint { get; set; }
        public string? ProtectedWebDavUsername { get; set; }
        public string? ProtectedWebDavPassword { get; set; }
        public string? ICloudAccountIdentity { get; set; }
        public string? Bucket { get; set; }
        public string? Region { get; set; }
        public bool PathStyle { get; set; }
        public bool SkipTlsVerify { get; set; }
        public int TimeoutSeconds { get; set; } = 60;
        public int ConcurrentRequests { get; set; } = 4;
        public string? Prefix { get; set; }
        public string? PersonalStoragePrefix { get; set; }
        public AccountRegion AccountRegion { get; set; }
        public string? AccountServerUrl { get; set; }
        public Guid AccountUserId { get; set; }
        public long OfficialCloudGeneration { get; set; }
        public string? ActivationBinding { get; set; }
        public bool LibrarySyncConfirmed { get; set; }
        public string? ProtectedEncryptionKey { get; set; }
        public string? CustomProviderId { get; set; }
        public Dictionary<string, string>? ProviderOptions { get; set; }
        public Dictionary<string, string>? ProtectedProviderSecrets { get; set; }
    }

    private Dictionary<string, string>? ProtectBag(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null || values.Count == 0) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrEmpty(value)) continue;
            result[key] = Protect(value);
        }
        return result.Count > 0 ? result : null;
    }

    private Dictionary<string, string>? UnprotectBag(Dictionary<string, string>? protectedValues)
    {
        if (protectedValues is null || protectedValues.Count == 0) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in protectedValues)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var plain = Unprotect(value);
            if (!string.IsNullOrEmpty(plain)) result[key] = plain;
        }
        return result.Count > 0 ? result : null;
    }
}

public sealed record S3SyncStoredSettings(string DeviceId, S3SyncSettings Settings)
{
    // In-memory only: let the user explicitly disable a paused connection.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Suspended { get; init; }

    // Local session digest only, never serialized through a UI or portable backup.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ActivationBinding { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool LibrarySyncConfirmed { get; init; }
}
