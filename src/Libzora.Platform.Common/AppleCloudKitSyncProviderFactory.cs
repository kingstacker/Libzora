using System.Security.Cryptography;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Platform.Common;

/// <summary>Apple-only private CloudKit storage for the existing encrypted sync protocol.</summary>
public sealed class AppleCloudKitSyncProviderFactory : ISyncProviderFactory, ISyncProviderValidator,
    ISyncProviderAccountBinding, ISyncProviderReadiness, ISyncProviderLocalActivation, ISyncProviderAsyncActivation, ISyncProviderVerifiedMembership
{
    // A same-bundle upgrade must not silently activate the old container.
    private static string BindingVersion => AccountServerEndpoints.IsFullBetaBuild ? "ck-beta1:" : "ck1:";
    internal const string AutomaticPrefix = "libzora";
    internal delegate (int Status, string? Value) CloudKitCall(
        string zone, int action, string? record, string? key, string? path, string? account, double timeout);

    private readonly CloudKitCall _call;
    private readonly object _probeGate = new();
    private Task<(int Status, string? Value)>? _probe;

    public AppleCloudKitSyncProviderFactory() : this(AppleICloudSyncFileSystem.RunCloudKit) { }

    internal AppleCloudKitSyncProviderFactory(CloudKitCall call) => _call = call;

    public SyncProviderDescriptor Descriptor { get; } = new(
        SyncProvider.ICloud, SyncProviderIds.ICloud, "iCloud",
        // Keep conservative cleanup until remote listing and recovery have been
        // validated on real devices; use the existing authenticated snapshots.
        new SyncProviderCapabilities(SupportsRangeRead: false, ReliableListing: false,
            ReliableLastModified: false, MaxConcurrentRequests: 2),
        new SyncProviderUiHints(SupportsProfileImportExport: false));

    public async Task<SyncProviderReadiness> CheckReadinessAsync(
        S3SyncSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var (status, value) = await ReadIdentityAsync(cancellationToken);
            if (status == 2) return new(SyncProviderReadinessState.SignedOut, SignedOut());
            if (status != 0 || !IsFingerprint(value))
                return new(SyncProviderReadinessState.Unavailable, Unavailable());
            var identity = BindingVersion + value;
            if (settings.ICloudAccountIdentity.StartsWith(BindingVersion, StringComparison.Ordinal)
                && settings.ICloudAccountIdentity != identity)
                return new(SyncProviderReadinessState.AccountChanged, AccountChanged());
            return new(SyncProviderReadinessState.Ready);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or
            TimeoutException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new(SyncProviderReadinessState.Unavailable, Unavailable());
        }
    }

    // An old Drive profile does not have a CloudKit activation marker.
    public bool IsLocallyActivated(S3SyncSettings settings) =>
        settings.ICloudAccountIdentity.StartsWith(BindingVersion, StringComparison.Ordinal) &&
        IsFingerprint(settings.ICloudAccountIdentity[BindingVersion.Length..]);

    public S3SyncSettings Normalize(S3SyncSettings settings) => settings with { Prefix = AutomaticPrefix };
    public string? Validate(S3SyncSettings settings) => settings.AccountUserId == Guid.Empty ||
        string.IsNullOrWhiteSpace(settings.AccountServerUrl) ? MemberEntitlements.AccountCloudRequirement : null;

    public S3SyncSettings BindAccount(S3SyncSettings settings, bool allowAccountChange = false)
    {
        if (!IsLocallyActivated(settings))
            throw new InvalidOperationException(UiText.Get("请重新开启 iCloud 同步。"));
        // No synchronous CloudKit request here: enable probes the live account
        // asynchronously and native transport revalidates it before every call.
        return Normalize(settings);
    }

    public async Task<S3SyncSettings> BindOnEnableAsync(S3SyncSettings settings, CancellationToken cancellationToken)
    {
        if (Validate(settings) is { } error)
            throw new InvalidOperationException(error);
        var (status, value) = await ReadIdentityAsync(cancellationToken);
        if (status == 2) throw new InvalidOperationException(SignedOut());
        if (status != 0 || !IsFingerprint(value)) throw new IOException(Unavailable());
        var identity = BindingVersion + value;
        if (settings.ICloudAccountIdentity.StartsWith(BindingVersion, StringComparison.Ordinal) &&
            !string.Equals(settings.ICloudAccountIdentity, identity, StringComparison.Ordinal))
            throw new InvalidOperationException(AccountChanged());
        // Account availability does not prove the private database is usable.
        // Do not turn the saved switch on if Apple's exact index read is rejected.
        var (zoneStatus, _) = await Task.Run(
            () => _call(ZoneName(settings), 6, null, SnapshotPrefix(settings), null, value, 8), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (zoneStatus == 3) throw new InvalidOperationException(AccountChanged());
        if (zoneStatus == 2) throw new InvalidOperationException(SignedOut());
        if (zoneStatus is not (0 or 8)) throw new IOException(Unavailable());
        return Normalize(settings) with { ICloudAccountIdentity = identity };
    }

    private async Task<(int Status, string? Value)> ReadIdentityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task<(int Status, string? Value)> probe;
        lock (_probeGate)
            probe = _probe is { IsCompleted: false } running ? running :
                _probe = Task.Run(() => _call("", 0, null, null, null, null, 8));
        try { return await probe.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException(Unavailable(), error); }
    }

    public ISyncObjectStore Create(S3SyncSettings settings)
    {
        if (Validate(settings) is { } error)
            throw new InvalidOperationException(error);
        if (string.IsNullOrWhiteSpace(settings.EncryptionKey))
            throw new InvalidOperationException(UiText.Get("请先设置同步密钥。"));
        settings = BindAccount(settings);
        return new AppleCloudKitSyncObjectStore(ZoneName(settings),
            settings.ICloudAccountIdentity[BindingVersion.Length..], settings, _call);
    }

    public string BuildStorageIdentity(S3SyncSettings settings) => string.Join("|",
        "cloudkit-default-v1", ICloudSyncContainer.Identifier, settings.ICloudAccountIdentity, ZoneName(settings),
        Hash(settings.EncryptionKey));

    public bool IsSameRemoteDirectory(S3SyncSettings left, S3SyncSettings right) =>
        left.ICloudAccountIdentity.StartsWith(BindingVersion, StringComparison.Ordinal) &&
        left.ICloudAccountIdentity == right.ICloudAccountIdentity && ZoneName(left) == ZoneName(right);

    // A per-account private CK database already isolates Apple IDs. Inside it,
    // a versioned record namespace isolates authenticated Libzora accounts and regions.
    // Do not incorporate the key (that would hide wrong-key errors in an empty
    // zone), the old user prefix, a device ID or a plaintext book hash.
    internal static string ZoneName(S3SyncSettings settings) => "lz-sync-v1-" + Hash(
        $"libzora/cloudkit/default-namespace/v1\n{AccountRegions.Slug(settings.AccountRegion)}\n{settings.AccountUserId:N}\n{settings.AccountServerUrl}");

    private static string SnapshotPrefix(S3SyncSettings settings) =>
        $"regions/{AccountRegions.Slug(settings.AccountRegion)}/{AutomaticPrefix}/devices/";

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsFingerprint(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string SignedOut() =>
        UiText.Get("请在系统设置中登录 Apple 账户并开启 iCloud。");

    internal static string AccountChanged() =>
        UiText.Get("系统 iCloud 账户已更改，请切换回原 Apple 账户。");

    internal static string Unavailable() =>
        UiText.Get("iCloud 暂不可用，请检查账户和网络后重试。");
}
