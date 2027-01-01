using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>International first-party sync over the isolated VPS/Worker/R2 transport.</summary>
public sealed class OfficialCloudProviderFactory : ISyncProviderFactory, ISyncProviderValidator,
    ISyncProviderAccountBinding, ISyncProviderAsyncActivation, ISyncProviderLocalActivation,
    ISyncProviderReadiness, ISyncProviderVerifiedMembership
{
    public const string ProviderId = "official-cloud";
    public const string DisplayLabel = "Libzora Cloud";
    private const string Prefix = "libzora";
    private readonly AccountService _accounts;
    private readonly string _cache;
    private readonly string _server;
    private readonly bool _sandbox;
    private readonly Func<HttpMessageHandler>? _offlineDownload;
    private readonly Func<HttpMessageHandler>? _offlineWorker;
    private readonly IOfficialCloudBackgroundUploader? _backgroundUploader;
    private readonly OfficialCloudQaBackoff _backoff = new();
    private readonly OfficialCloudHttpPool _httpPool;

    public OfficialCloudProviderFactory(AccountService accounts, string privateBackupExcludedCache,
        IOfficialCloudBackgroundUploader? backgroundUploader = null)
        : this(accounts, privateBackupExcludedCache, null, null, backgroundUploader) { }

    internal OfficialCloudProviderFactory(AccountService accounts, string privateBackupExcludedCache,
        Func<HttpMessageHandler>? offlineDownload, Func<HttpMessageHandler>? offlineWorker,
        IOfficialCloudBackgroundUploader? backgroundUploader = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        if (!accounts.OfficialCloudProductConfigured || !Path.IsPathFullyQualified(privateBackupExcludedCache))
            throw new InvalidOperationException("Official cloud is not configured for this application.");
        _accounts = accounts;
        _httpPool = OfficialCloudHttpPool.For(accounts);
        _server = accounts.OfficialCloudProductOrigin;
        _sandbox = accounts.OfficialCloudUsesSandbox;
        _offlineDownload = offlineDownload;
        _offlineWorker = offlineWorker;
        _backgroundUploader = backgroundUploader;
        // A separate cache partition even if a host supply mistake reuses a path.
        _cache = Path.Combine(privateBackupExcludedCache, _sandbox ? "sandbox" : "production");
    }

    public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.OfficialCloud, ProviderId, DisplayLabel,
        new(SupportsRangeRead: true, SupportsAtomicReplace: true, ReliableListing: true,
            ReliableLastModified: true, MaxConcurrentRequests: 2, MaxObjectBytes: OfficialCloudWorkerUpload.MaxObjectBytes,
            MaxConcurrentDownloads: 6),
        new(SupportsProfileImportExport: false));

    public S3SyncSettings Normalize(S3SyncSettings settings) => TransferSettings(settings);

    internal static S3SyncSettings TransferSettings(S3SyncSettings settings) => settings with
    {
        CustomProviderId = "", Prefix = Prefix, PersonalStoragePrefix = "", Endpoint = "", Bucket = "", AccessKey = "", SecretKey = "",
        Region = "us-east-1", WebDavEndpoint = "", WebDavUsername = "", WebDavPassword = "",
        ICloudAccountIdentity = "", SkipTlsVerify = false, PathStyle = false,
        ProviderOptions = null, ProviderSecrets = null, ConcurrentRequests = 2, TimeoutSeconds = 60
    };

    internal static S3SyncSettings RetainPersonalFields(S3SyncSettings official, S3SyncSettings current) => official with
    {
        // Only the former local encrypted profile may supply dormant credentials.
        Endpoint = current.Endpoint, Bucket = current.Bucket, Region = current.Region,
        AccessKey = current.AccessKey, SecretKey = current.SecretKey,
        WebDavEndpoint = current.WebDavEndpoint, WebDavUsername = current.WebDavUsername,
        WebDavPassword = current.WebDavPassword, ICloudAccountIdentity = current.ICloudAccountIdentity,
        PathStyle = current.PathStyle, SkipTlsVerify = current.SkipTlsVerify,
        TimeoutSeconds = current.TimeoutSeconds, ConcurrentRequests = current.ConcurrentRequests,
        PersonalStoragePrefix = current.Provider == SyncProvider.OfficialCloud ? current.PersonalStoragePrefix : current.Prefix,
        ProviderOptions = current.ProviderOptions, ProviderSecrets = current.ProviderSecrets
    };

    public string? Validate(S3SyncSettings settings) => settings.Provider != SyncProvider.OfficialCloud
        || settings.AccountRegion != AccountRegion.International || settings.Prefix != Prefix
        || (settings.AccountUserId == Guid.Empty ? settings.AccountServerUrl != "" : settings.AccountServerUrl != _server)
        ? UiText.Get("官方云同步仅在国际区提供。") : null;

    public S3SyncSettings BindAccount(S3SyncSettings settings, bool allowAccountChange = false)
    {
        if (Validate(settings) is { } problem) throw new InvalidOperationException(problem);
        return settings;
    }

    public async Task<S3SyncSettings> BindOnEnableAsync(S3SyncSettings settings, CancellationToken token)
    {
        BindAccount(settings);
        if (!settings.Enabled || !settings.ProviderChosenByUser || string.IsNullOrWhiteSpace(settings.EncryptionKey))
            throw new InvalidOperationException(UiText.Get("请先选择同步方式并保存同步密钥。"));
        var status = await _accounts.GetStatusAsync(cancellationToken: token);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(status, settings, _server, _accounts.Clock.GetUtcNow());
        // The engine's verified session has checked this account's live device
        // and plan. Recheck transport before persisting activation.
        using var store = MakeStore(settings);
        await store.VerifyReadyAsync(token);
        token.ThrowIfCancellationRequested();
        return Normalize(settings) with { AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
    }

    public bool IsLocallyActivated(S3SyncSettings settings) =>
        settings.Enabled && settings.ProviderChosenByUser && settings.AccountUserId != Guid.Empty
        && !string.IsNullOrWhiteSpace(settings.EncryptionKey) && Validate(settings) is null;

    public async Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            using var store = MakeStore(BindAccount(settings));
            await store.VerifyReadyAsync(cancellationToken);
            return new(SyncProviderReadinessState.Ready);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException)
        {
            return new(SyncProviderReadinessState.Unavailable,
                UiText.Get("官方云同步暂不可用，请稍后重试。"));
        }
    }

    public ISyncObjectStore Create(S3SyncSettings settings) => MakeStore(BindAccount(settings));

    internal OfficialCloudQaObjectStore MakeStore(S3SyncSettings settings, AccountChangeScope? exportOnly = null,
        RetainedCloudExportLease? exportLease = null, OfficialCloudStorageStatus? verifiedCloud = null) =>
        new(_accounts, settings, _cache, _backoff, _offlineDownload?.Invoke(), _offlineWorker?.Invoke(),
            sandbox: _sandbox, product: true, exportOnly: exportOnly, exportLease: exportLease, verifiedCloud: verifiedCloud,
            httpPool: _httpPool, backgroundUploader: _backgroundUploader);

    public string BuildStorageIdentity(S3SyncSettings settings) =>
        ProviderId + "|" + _server + "|" + settings.AccountUserId.ToString("N") + "|" + Prefix
        + (settings.OfficialCloudGeneration > 0 ? "|generation:" + settings.OfficialCloudGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");

    public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) =>
        left.AccountUserId != Guid.Empty && left.AccountUserId == right.AccountUserId
        && left.AccountRegion == AccountRegion.International && right.AccountRegion == AccountRegion.International
        && left.AccountServerUrl == _server && right.AccountServerUrl == _server;
}
