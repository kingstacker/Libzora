namespace Libzora.Core;

public enum SyncProvider
{
    S3 = 0,
    WebDav = 1,
    // Reserved solely to recognize and disable historical official-cloud settings.
    AccountServer = 2,
    ICloud = 3,
    // Extensible slot for future cloud drives (OneDrive, Google Drive, Dropbox, etc.)
    // or a future self-hosted official sync server identified by CustomProviderId.
    Custom = 4,
    // First-party R2 transport. Never reuse the retired AccountServer wire value.
    OfficialCloud = 5
}

public enum SyncConnectionHealth
{
    Disabled = 0,
    Ready = 1,
    NeedsConfiguration = 2,
    NeedsReauth = 3,
    AccountChanged = 4,
    QuotaExceeded = 5,
    UnsupportedOnPlatform = 6
}

public sealed record SyncConnectionStatus(
    SyncConnectionHealth Health,
    string ProviderId,
    string DisplayName,
    string? Message = null);

/// <summary>
/// Sync configuration. The historical type and settings file names are kept
/// for compatibility. Provider credentials are independent and are protected
/// by <c>S3SyncSettingsStore</c>; scheduling and encryption settings are shared.
/// </summary>
public sealed record S3SyncSettings
{
    public SyncProvider Provider { get; init; } = SyncProvider.S3;
    // Records the user's explicit choice of their own storage connection.
    public bool ProviderChosenByUser { get; init; }
    public bool Enabled { get; init; }
    public bool AutomaticSyncEnabled { get; init; } = true;
    // Metadata-only remains the default so a first sync does not pull every
    // book file onto a new device. Users can opt into a full content pull.
    public bool DownloadBookFilesOnSync { get; init; }
    public int IntervalMinutes { get; init; } = 30;
    public string Endpoint { get; init; } = string.Empty;
    public string AccessKey { get; init; } = string.Empty;
    public string SecretKey { get; init; } = string.Empty;
    public string WebDavEndpoint { get; init; } = string.Empty;
    public string WebDavUsername { get; init; } = string.Empty;
    public string WebDavPassword { get; init; } = string.Empty;
    // Local-only account binding. Portable backups and sync snapshots omit it.
    public string ICloudAccountIdentity { get; init; } = string.Empty;
    public string Bucket { get; init; } = string.Empty;
    public string Region { get; init; } = "us-east-1";
    // AWS S3 uses virtual-hosted-style addressing by default. S3-compatible
    // services that require path-style can still opt in from the settings UI.
    public bool PathStyle { get; init; }
    public bool SkipTlsVerify { get; init; }
    public int TimeoutSeconds { get; init; } = 60;
    public int ConcurrentRequests { get; init; } = 4;
    public string Prefix { get; init; } = "libzora";
    // Local-only: former personal namespace, not used by the official transport.
    public string PersonalStoragePrefix { get; init; } = string.Empty;
    public string EncryptionKey { get; init; } = string.Empty;
    public AccountRegion AccountRegion { get; init; }
    public string AccountServerUrl { get; init; } = string.Empty;
    public Guid AccountUserId { get; init; }
    // Device-local accepted cloud generation. A reset on another device must
    // stop old sync rather than silently adopt a new empty cloud library.
    public long OfficialCloudGeneration { get; init; }
    /// <summary>
    /// Stable string identifier for extensible providers when <see cref="Provider"/>
    /// is <see cref="SyncProvider.Custom"/> (e.g. <c>"onedrive"</c>, <c>"official-cloud"</c>).
    /// </summary>
    public string CustomProviderId { get; init; } = string.Empty;
    /// <summary>Non-secret provider-specific configuration bag (safe for portable backups).</summary>
    public IReadOnlyDictionary<string, string>? ProviderOptions { get; init; }
    /// <summary>
    /// Provider-specific credentials/tokens (e.g. OAuth refresh token, session token).
    /// Protected by <c>ISecretProtector</c> at rest and omitted from backups/snapshots.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ProviderSecrets { get; init; }

    public string EffectiveProviderId => Provider switch
    {
        SyncProvider.S3 => "s3",
        SyncProvider.WebDav => "webdav",
        SyncProvider.ICloud => "icloud",
        SyncProvider.OfficialCloud => "official-cloud",
        SyncProvider.Custom => (CustomProviderId ?? string.Empty).Trim().ToLowerInvariant(),
        _ => string.Empty
    };

    public bool IsConfigured => Validate() is null;
    /// <summary>A supported storage connection explicitly selected by the user.</summary>
    public bool HasChosenCustomProvider => ProviderChosenByUser && Provider is SyncProvider.S3 or SyncProvider.WebDav or SyncProvider.ICloud or SyncProvider.Custom or SyncProvider.OfficialCloud;
    public string ProviderName => Provider switch
    {
        SyncProvider.WebDav => "WebDAV",
        SyncProvider.S3 => "S3",
        SyncProvider.ICloud => "iCloud",
        SyncProvider.OfficialCloud => "Libzora Cloud",
        SyncProvider.Custom => string.IsNullOrWhiteSpace(CustomProviderId) ? UiText.Get("自定义同步") : CustomProviderId.Trim(),
        _ => UiText.Get("不支持的同步方式")
    };

    public string? Validate() =>
        ValidateProvider() ?? (string.IsNullOrWhiteSpace(EncryptionKey) ? "请先设置同步密钥。" : null);

    private string? ValidateProvider()
    {
        if (Provider == SyncProvider.AccountServer)
            return "官方云同步已移除，请重新选择并配置自备 S3 或 WebDAV。";
        if (Provider == SyncProvider.OfficialCloud)
            return AccountRegion == AccountRegion.International && Prefix == "libzora"
                ? null : "官方云同步仅在国际区提供。";
        if (Provider is not (SyncProvider.S3 or SyncProvider.WebDav or SyncProvider.ICloud or SyncProvider.Custom))
            return "请选择可用的同步方式。";
        if (Provider == SyncProvider.Custom)
        {
            if (string.IsNullOrWhiteSpace(CustomProviderId)) return "请选择可用的同步方式。";
            if (Prefix.Any(char.IsControl)) return "同步子目录不能包含控制字符。";
            return string.IsNullOrWhiteSpace(Prefix) ? "请输入同步目录前缀。" : null;
        }
        if (Provider == SyncProvider.ICloud)
        {
            if (Prefix.Any(char.IsControl)) return "同步子目录不能包含控制字符。";
            if (Prefix.Contains(':')) return "iCloud 同步对象路径无效。";
            return string.IsNullOrWhiteSpace(Prefix) ? "请输入同步目录前缀。" : null;
        }
        if (Provider == SyncProvider.WebDav)
        {
            if (!Uri.TryCreate(WebDavEndpoint, UriKind.Absolute, out var webDav)
                || webDav.Scheme is not ("http" or "https") || webDav.Host.Length == 0
                || WebDavEndpoint.Contains('\\') || WebDavEndpoint.Any(char.IsControl))
                return "WebDAV 服务地址必须是 HTTP 或 HTTPS 地址。";
            if (webDav.UserInfo.Length > 0 || webDav.Query.Length > 0 || webDav.Fragment.Length > 0)
                return "WebDAV 服务地址不能包含账号密码、查询参数或片段，请在下方填写凭据。";
            if (WebDavUsername.Contains(':') || WebDavUsername.Any(char.IsControl))
                return "WebDAV 用户名不能包含冒号或控制字符。";
            if (WebDavPassword.Length > 0 && string.IsNullOrWhiteSpace(WebDavUsername))
                return "请输入 WebDAV 用户名。";
            if (Prefix.Any(char.IsControl)) return "同步子目录不能包含控制字符。";
            return string.IsNullOrWhiteSpace(Prefix) ? "请输入同步目录前缀。" : null;
        }
        if (string.IsNullOrWhiteSpace(AccessKey)) return "请输入 S3 Access Key。";
        if (string.IsNullOrWhiteSpace(SecretKey)) return "请输入 S3 Secret Key。";
        if (string.IsNullOrWhiteSpace(Bucket)) return "请输入 S3 Bucket。";
        if (!string.IsNullOrWhiteSpace(Endpoint)
            && (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("http" or "https")))
            return "S3 Endpoint 必须是 HTTP 或 HTTPS 地址。";
        if (string.IsNullOrWhiteSpace(Region)) return "请输入 S3 Region。";
        if (string.IsNullOrWhiteSpace(Prefix)) return "请输入同步目录前缀。";
        return null;
    }

    public static S3SyncSettings Normalize(S3SyncSettings? settings)
    {
        settings ??= new S3SyncSettings();
        var legacyCloud = settings.Provider == SyncProvider.AccountServer;
        var endpoint = (settings.Endpoint ?? string.Empty).Trim().TrimEnd('/');
        if (endpoint.Equals("https://s3.amazonaws.com", StringComparison.OrdinalIgnoreCase))
            endpoint = string.Empty;

        var prefix = string.Join(
            "/",
            (settings.Prefix ?? string.Empty)
                .Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part => part is not "." and not ".."));
        // Apple file systems can treat case/Unicode variants as one directory.
        // Canonicalize only iCloud so aliases cannot bypass the encryption-key
        // change guard; S3/WebDAV addressing and existing baselines stay intact.
        if (settings.Provider == SyncProvider.ICloud)
            prefix = prefix.Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant();

        return settings with
        {
            // Never route an old official-cloud configuration to a different service automatically.
            Provider = legacyCloud ? SyncProvider.S3 : settings.Provider,
            Enabled = !legacyCloud && settings.Enabled,
            ProviderChosenByUser = !legacyCloud && settings.ProviderChosenByUser,
            IntervalMinutes = Math.Clamp(settings.IntervalMinutes, 5, 24 * 60),
            Endpoint = endpoint,
            AccessKey = (settings.AccessKey ?? string.Empty).Trim(),
            SecretKey = settings.SecretKey ?? string.Empty,
            WebDavEndpoint = NormalizeWebDavEndpoint(settings.WebDavEndpoint),
            WebDavUsername = (settings.WebDavUsername ?? string.Empty).Trim(),
            WebDavPassword = settings.WebDavPassword ?? string.Empty,
            ICloudAccountIdentity = (settings.ICloudAccountIdentity ?? string.Empty).Trim(),
            Bucket = (settings.Bucket ?? string.Empty).Trim(),
            Region = string.IsNullOrWhiteSpace(settings.Region) ? "us-east-1" : settings.Region.Trim(),
            TimeoutSeconds = Math.Clamp(settings.TimeoutSeconds, 10, 600),
            ConcurrentRequests = Math.Clamp(settings.ConcurrentRequests, 1, 32),
            Prefix = string.IsNullOrWhiteSpace(prefix) ? "libzora" : prefix,
            PersonalStoragePrefix = (settings.PersonalStoragePrefix ?? string.Empty).Trim(),
            EncryptionKey = settings.EncryptionKey ?? string.Empty,
            AccountServerUrl = (settings.AccountServerUrl ?? string.Empty).Trim().TrimEnd('/'),
            CustomProviderId = (settings.CustomProviderId ?? string.Empty).Trim().ToLowerInvariant(),
            ProviderOptions = NormalizeStringBag(settings.ProviderOptions, trimValues: true),
            ProviderSecrets = NormalizeStringBag(settings.ProviderSecrets, trimValues: false)
        };
    }

    private static IReadOnlyDictionary<string, string>? NormalizeStringBag(
        IReadOnlyDictionary<string, string>? source,
        bool trimValues)
    {
        if (source is null || source.Count == 0) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, rawValue) in source)
        {
            var key = rawKey?.Trim();
            if (string.IsNullOrEmpty(key)) continue;
            var value = rawValue ?? string.Empty;
            result[key] = trimValues ? value.Trim() : value;
        }
        return result.Count > 0 ? result : null;
    }

    private static string NormalizeWebDavEndpoint(string? value)
    {
        var endpoint = (value ?? string.Empty).Trim().TrimEnd('/');
        // Preserve invalid input for validation instead of silently changing
        // a malformed path or embedded credential into another destination.
        return !endpoint.Contains('\\') && !endpoint.Any(char.IsControl) && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri.TrimEnd('/') : endpoint;
    }
}

public enum S3SyncFileStage { Checked, CheckingCloud, Verifying, Encrypting, Uploading, Downloading, Downloaded }

/// <summary>Progress through local file checks, uploads and downloads, including files already in the cloud.</summary>
public sealed record S3SyncFileProgress(
    S3SyncFileStage Stage, int Completed, int Total, string? FileName = null, long Bytes = 0,
    Guid? BookId = null, long CompletedBytes = 0, long TotalBytes = 0)
{
    /// <summary>Byte-weighted progress across distinct bodies of this book. Only confirmed uploads or remote hits can reach 1.</summary>
    public double? BookUploadRatio { get; init; }
}

/// <summary>
/// Reported immediately after remote snapshots and settings have been merged
/// into local storage, before the local converged snapshot is uploaded.
/// UI hosts can refresh open readers right away without waiting for upload RTTs.
/// </summary>
public sealed record S3SyncRemoteApplied(
    int BooksAdded,
    int FilesDownloaded,
    int AnnotationsApplied,
    int SettingsApplied,
    bool Changed);

public sealed record S3SyncResult(
    int DeviceCount,
    int BooksAdded,
    int FilesDownloaded,
    int AnnotationsApplied,
    int SettingsApplied,
    bool Changed,
    string? Warning = null)
{
    public bool IsPartial { get; init; }

    // Resolve titles only in the local UI, never in sync messages or serialized results.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Guid> MissingBookIds { get; init; } = [];
}

/// <summary>Local view of the persisted sync baseline for the details dialog.</summary>
public sealed record S3SyncStatusSummary(
    DateTimeOffset? LastSyncAt,
    int RemoteBookCount,
    int PendingFileDownloadCount,
    int SnapshotBookCount,
    int SnapshotFileCount,
    int SnapshotAnnotationCount,
    int TombstoneCount,
    DateTimeOffset? SnapshotCreatedAt);

public sealed record S3SyncOptions
{
    public string? ConfirmedDeletionFingerprint { get; init; }

    /// <summary>
    /// Book file currently open in the reader. When set, sync holds back this
    /// book's live in-progress reading position (retaining the previously
    /// published baseline entry) so mid-reading annotation/bookmark syncs do
    /// not push or overwrite reading progress until the user exits the book.
    /// </summary>
    public Guid? DeferredProgressBookFileId { get; init; }
}

public sealed class S3SyncDeletionConfirmationRequiredException(
    string message,
    string deletionFingerprint) : InvalidOperationException(message)
{
    public string DeletionFingerprint { get; } = deletionFingerprint;
}

/// <summary>
/// Portable S3 connection profile. Unlike the regular application backup,
/// this deliberately includes the credentials needed to avoid re-entering a
/// connection on another machine. It excludes the local sync encryption key
/// and feature switches.
/// </summary>
public sealed record S3ConnectionProfile
{
    public const string Format = "LibzoraS3ConnectionProfile";
    public const int CurrentVersion = 1;

    public string ProfileFormat { get; init; } = Format;
    public int Version { get; init; } = CurrentVersion;
    public string Endpoint { get; init; } = string.Empty;
    public string AccessKey { get; init; } = string.Empty;
    public string SecretKey { get; init; } = string.Empty;
    public string Bucket { get; init; } = string.Empty;
    public string Region { get; init; } = "us-east-1";
    public string Prefix { get; init; } = "libzora";
    public bool PathStyle { get; init; }
    public bool SkipTlsVerify { get; init; }
    public int TimeoutSeconds { get; init; } = 60;
    public int ConcurrentRequests { get; init; } = 4;

    public static S3ConnectionProfile FromSettings(S3SyncSettings settings)
    {
        var normalized = S3SyncSettings.Normalize(settings);
        return new S3ConnectionProfile
        {
            Endpoint = normalized.Endpoint,
            AccessKey = normalized.AccessKey,
            SecretKey = normalized.SecretKey,
            Bucket = normalized.Bucket,
            Region = normalized.Region,
            Prefix = normalized.Prefix,
            PathStyle = normalized.PathStyle,
            SkipTlsVerify = normalized.SkipTlsVerify,
            TimeoutSeconds = normalized.TimeoutSeconds,
            ConcurrentRequests = normalized.ConcurrentRequests
        };
    }

    public S3SyncSettings ApplyTo(S3SyncSettings current) => S3SyncSettings.Normalize(current with
    {
        Provider = SyncProvider.S3,
        Endpoint = Endpoint,
        AccessKey = AccessKey,
        SecretKey = SecretKey,
        Bucket = Bucket,
        Region = Region,
        Prefix = Prefix,
        PathStyle = PathStyle,
        SkipTlsVerify = SkipTlsVerify,
        TimeoutSeconds = TimeoutSeconds,
        ConcurrentRequests = ConcurrentRequests
    });
}
