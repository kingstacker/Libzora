using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Registration is available only from the isolated macOS Debug composition.</summary>
public sealed class OfficialCloudQaProviderFactory : ISyncProviderFactory, ISyncProviderValidator,
    ISyncProviderAccountBinding, ISyncProviderAsyncActivation
{
    public const string ProviderId = "official-cloud-qa";
    public const string DisplayLabel = "Libzora Cloud (QA)";
    public const string SandboxEndpoint = AccountServerEndpoints.AppleStoreKitSandboxServerUrl;
    internal const string Prefix = "libzora";

    internal static bool IsSandboxAccountEndpoint(AccountRegion region, Uri endpoint) =>
        region == AccountRegion.International && endpoint.IsAbsoluteUri && endpoint.AbsoluteUri == SandboxEndpoint + "/";
    private readonly AccountService _accounts;
    private readonly string _cache;
    private readonly OfficialCloudQaBackoff _backoff = new();

    public OfficialCloudQaProviderFactory(AccountService accounts, string privateBackupExcludedCache)
    {
#if DEBUG
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("LIBZORA_ENABLE_OFFICIAL_CLOUD_QA") != "1"
            || !Guid.TryParseExact(Environment.GetEnvironmentVariable("LIBZORA_OFFICIAL_CLOUD_QA_PROFILE"), "N", out var profile) || profile == Guid.Empty)
            throw new InvalidOperationException("Official cloud QA is not enabled.");
        var requiredCache = Path.Combine(Path.GetTempPath(), "libzora-official-cloud-qa", profile.ToString("N"), "cache");
        if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateBackupExcludedCache)) != Path.GetFullPath(requiredCache))
            throw new InvalidOperationException("An isolated official cloud QA profile is required.");
#else
        throw new InvalidOperationException("Official cloud QA is not enabled.");
#endif
        _accounts = accounts;
        _cache = privateBackupExcludedCache;
    }

    public SyncProviderDescriptor Descriptor { get; } = new(SyncProvider.Custom, ProviderId, DisplayLabel,
        new(SupportsRangeRead: true, SupportsAtomicReplace: true, ReliableListing: true,
            ReliableLastModified: true, MaxConcurrentRequests: 2, MaxObjectBytes: OfficialCloudWorkerUpload.MaxObjectBytes),
        new(SupportsProfileImportExport: false));

    public string? Validate(S3SyncSettings settings) =>
        settings.Provider != SyncProvider.Custom || settings.EffectiveProviderId != ProviderId
        || settings.AccountRegion != AccountRegion.International || settings.Prefix != Prefix
            ? "An international QA-only official cloud connection is required." : null;

    public S3SyncSettings Normalize(S3SyncSettings settings) => settings with
    {
        Prefix = Prefix, Endpoint = "", Bucket = "", AccessKey = "", SecretKey = "", Region = "us-east-1",
        WebDavEndpoint = "", WebDavUsername = "", WebDavPassword = "", ICloudAccountIdentity = "",
        SkipTlsVerify = false, PathStyle = false, ProviderSecrets = null, ProviderOptions = null,
        ConcurrentRequests = Math.Min(2, settings.ConcurrentRequests)
    };

    public S3SyncSettings BindAccount(S3SyncSettings settings, bool allowAccountChange = false)
    {
        if (Validate(settings) is { } error) throw new InvalidOperationException(error);
        if (settings.AccountUserId != Guid.Empty && settings.AccountServerUrl != SandboxEndpoint)
            throw new SyncAuthExpiredException("Official cloud QA is restricted to its sandbox account.");
        return settings;
    }

    public async Task<S3SyncSettings> BindOnEnableAsync(S3SyncSettings settings, CancellationToken token)
    {
        BindAccount(settings);
        if (!settings.Enabled || !settings.ProviderChosenByUser || string.IsNullOrWhiteSpace(settings.EncryptionKey))
            throw new InvalidOperationException("Choose the QA provider and save an encryption key before enabling sync.");
        var scope = await CurrentScopeAsync(settings, token);
        using var client = new OfficialCloudQaObjectStore(_accounts, settings, _cache, _backoff);
        await client.VerifyReadyAsync(token);
        return settings with { AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
    }

    internal async Task<bool> IsBindingCurrentAsync(S3SyncSettings settings, CancellationToken token)
    {
        if (!settings.Enabled || settings.AccountUserId == Guid.Empty) return false;
        try { _ = await CurrentScopeAsync(settings, token); return true; }
        catch (SyncAuthExpiredException) { return false; }
    }

    private async Task<AccountChangeScope> CurrentScopeAsync(S3SyncSettings settings, CancellationToken token) =>
        OfficialCloudQaObjectStore.ValidateAccount(await _accounts.GetStatusAsync(cancellationToken: token), settings);

    public ISyncObjectStore Create(S3SyncSettings settings)
    {
        BindAccount(settings);
        return new OfficialCloudQaObjectStore(_accounts, settings, _cache, _backoff);
    }

    public string BuildStorageIdentity(S3SyncSettings settings) =>
        ProviderId + "|" + SandboxEndpoint + "|" + settings.AccountUserId.ToString("N") + "|" + Prefix;

    public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) =>
        left.AccountUserId != Guid.Empty && left.AccountUserId == right.AccountUserId
        && left.AccountServerUrl == SandboxEndpoint && right.AccountServerUrl == SandboxEndpoint
        && left.AccountRegion == right.AccountRegion;
}

internal sealed class OfficialCloudQaBackoff
{
    private long _resumeAt;
    private string _message = "Official cloud QA is temporarily limited.";
    internal void ThrowIfLimited()
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var pending = Volatile.Read(ref _resumeAt) - now;
        if (pending > 0)
            throw new SyncRateLimitedException(Volatile.Read(ref _message), TimeSpan.FromTicks(pending));
    }

    internal void Observe(SyncRateLimitedException error)
    {
        Volatile.Write(ref _message, error.Message);
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var hint = error.RetryAfter is { } delay && delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(1);
        var target = now + Math.Min(hint.Ticks, DateTimeOffset.MaxValue.UtcTicks - now);
        var observed = Volatile.Read(ref _resumeAt);
        while (observed < target)
        {
            var last = Interlocked.CompareExchange(ref _resumeAt, target, observed);
            if (observed == last) break;
            observed = last;
        }
    }
}
