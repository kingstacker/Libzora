using System.Net.Mail;
using System.Text.Json.Serialization;

namespace Libzora.Core;

public enum AccountRegion { China = 0, International = 1 }

public static class AccountRegions
{
    public static string Slug(AccountRegion region) => region switch
    { AccountRegion.China => "china", AccountRegion.International => "international", _ => throw new ArgumentOutOfRangeException(nameof(region)) };
    public static string DefaultServerUrl(AccountRegion region) => AccountServerEndpoints.DefaultServerUrl(region);
    public static string DisplayName(AccountRegion region) => region switch
    { AccountRegion.China => "中国区", AccountRegion.International => "国际区", _ => throw new ArgumentOutOfRangeException(nameof(region)) };
}

public sealed record AccountUser(Guid Id, string Username, string? Email = null, bool EmailVerified = false, bool AppleLinked = false, bool HasPassword = true, string? AvatarId = null, Dictionary<string, string>? CompanionNames = null)
{
    // Preserve value equality across independent deserializations; Dictionary
    // otherwise compares reference identity.
    public bool Equals(AccountUser? other) => other is not null
        && Id == other.Id && Username == other.Username && Email == other.Email
        && EmailVerified == other.EmailVerified && AppleLinked == other.AppleLinked
        && HasPassword == other.HasPassword && AvatarId == other.AvatarId
        && (CompanionNames is null ? other.CompanionNames is null : other.CompanionNames is { } names
            && CompanionNames.Count == names.Count
            && CompanionNames.All(pair => names.TryGetValue(pair.Key, out var value)
                && string.Equals(pair.Value, value, StringComparison.Ordinal)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id); hash.Add(Username); hash.Add(Email); hash.Add(EmailVerified);
        hash.Add(AppleLinked); hash.Add(HasPassword); hash.Add(AvatarId);
        hash.Add(CompanionNames is not null);
        if (CompanionNames is not null)
        {
            foreach (var pair in CompanionNames.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                hash.Add(pair.Key, StringComparer.Ordinal);
                hash.Add(pair.Value, StringComparer.Ordinal);
            }
        }
        return hash.ToHashCode();
    }
}

public sealed class AccountAvatarUpdate
{
    public string? AvatarId { get; init; }
}

public static class AccountAvatars
{
    public static readonly IReadOnlyList<string> BuiltInIds =
    [
        "pine", "camphor", "maple", "willow", "ginkgo", "cypress",
        "sakura", "bamboo", "palm", "plum", "birch", "baobab"
    ];

    private static readonly HashSet<string> BuiltInSet = new(BuiltInIds, StringComparer.OrdinalIgnoreCase);

    public static string? NormalizeBuiltInId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().ToLowerInvariant();
        return BuiltInSet.Contains(trimmed) ? trimmed : null;
    }

    public static bool IsValidBuiltInId(string? value) => NormalizeBuiltInId(value) is not null;
}
public sealed record AccountSessionInfo(AccountUser User, DateTimeOffset ExpiresAt, AccountRegion Region = AccountRegion.China);
public sealed record AccountChangeScope(Guid AccountId, AccountRegion Region, string ServerUrl, long? SessionGeneration = null);
public sealed record AccountStatus(string ServerUrl, AccountUser? User, DateTimeOffset? ExpiresAt,
    AccountRegion Region = AccountRegion.International, bool RequiresDataRestart = false)
{
    public bool IsLoggedIn => User is not null;
    /// <summary>Process-local session epoch. Not a secret and never persisted or sent to an account server.</summary>
    public long SessionGeneration { get; init; }
}

// Secret-bearing DTOs deliberately use classes, whose ToString does not print fields.
public sealed class AccountCredentials
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReplacesRegistrationId { get; init; }
    public AccountRegion Region { get; init; }
    public string Username { get; init; } = "";
    public string? Email { get; init; }
    public string Password { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfirmPassword { get; init; }
    public Guid DeviceId { get; init; }
    public string DeviceName { get; init; } = "";
    public string Platform { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TurnstileToken { get; init; }
}

public sealed class AccountProfileUpdate
{
    public string Username { get; init; } = "";
    public string CurrentPassword { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleIdentityToken { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleNonce { get; init; }
}

public sealed class AccountPasswordChange
{
    public string CurrentPassword { get; init; } = "";
    public string NewPassword { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleIdentityToken { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleNonce { get; init; }
}

public sealed class AccountClosureRequest
{
    public string CurrentPassword { get; init; } = "";
    public string Confirmation { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleIdentityToken { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleNonce { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppleAuthorizationCode { get; init; }
}

/// <summary>Anonymous recovery request; the server never reveals whether the account exists.</summary>
public sealed class AccountPasswordResetRequest
{
    /// <summary>Username or registered email.</summary>
    public string Username { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TurnstileToken { get; init; }
    public Guid DeviceId { get; init; }
}

public sealed class AccountPasswordResetConfirm
{
    public string Username { get; init; } = "";
    public string Code { get; init; } = "";
    public string NewPassword { get; init; } = "";
    public string ConfirmPassword { get; init; } = "";
}

public sealed class AccountEmailVerificationConfirm
{
    public string Code { get; init; } = "";
}

/// <summary>Platform-neutral credential returned by Sign in with Apple.</summary>
public sealed class AppleSignInCredential
{
    /// <summary>Device-only stable Apple user identifier; never serialized to account-server requests.</summary>
    public string? UserIdentifier { get; init; }
    public string IdentityToken { get; init; } = "";
    public string? AuthorizationCode { get; init; }
    public string? Nonce { get; init; }
    public string? Email { get; init; }
    public string? DisplayName { get; init; }
}

public enum AppleCredentialState { Authorized = 0, Revoked = 1, NotFound = 2, Transferred = 3, Unavailable = 4 }

/// <summary>Implemented by platform heads that support Sign in with Apple (iOS, macOS, Android, Linux).</summary>
public interface IAppleSignInProvider
{
    bool IsSupported { get; }
    /// <summary>Authorizes with Apple using the server-issued raw challenge <paramref name="nonce"/>.</summary>
    Task<AppleSignInCredential?> SignInAsync(string nonce, CancellationToken cancellationToken = default);
}

/// <summary>Optional platform revocation query and notification bridge (macOS/iOS).</summary>
public interface IAppleCredentialRevocationProvider
{
    event EventHandler? CredentialRevoked;
    Task<AppleCredentialState> GetCredentialStateAsync(string userIdentifier, CancellationToken cancellationToken = default);
}

public sealed class AppleChallengeRequest
{
    public string Action { get; init; } = "";
}

public sealed record AppleChallengeResponse(string Nonce, DateTimeOffset ExpiresAt);

public sealed class AppleSignInRequest
{
    public AccountRegion Region { get; init; }
    public string IdentityToken { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorizationCode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Nonce { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Email { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
    public Guid DeviceId { get; init; }
    public string DeviceName { get; init; } = "";
    public string Platform { get; init; } = "";
}

public sealed class AppleBindRequest
{
    public string IdentityToken { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorizationCode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Nonce { get; init; }
    public string CurrentPassword { get; init; } = "";
}

public sealed class AppleUnbindRequest
{
    public string CurrentPassword { get; init; } = "";
}

public sealed class AccountSessionResponse
{
    public AccountRegion Region { get; init; }
    public AccountUser User { get; init; } = new(Guid.Empty, "");
    public string Token { get; init; } = "";
    public DateTimeOffset ExpiresAt { get; init; }
}

public sealed record AccountApiError(string Message);
public sealed record AccountSyncObjectMetadata(string Key, DateTimeOffset LastModified);

/// <summary>Reserves an upload. The server answers with a short-lived signed URL for the storage service.</summary>
public sealed class SyncUploadRequest
{
    public string Key { get; init; } = "";
    public long Length { get; init; }
}
public sealed record SyncUploadGrant(Guid UploadId, Uri Url, DateTimeOffset ExpiresAt);
public sealed class SyncDownloadRequest
{
    public string Key { get; init; } = "";
    public long Offset { get; init; }
    public long? Length { get; init; }
}
/// <summary>A signed download. <see cref="Range"/> must be sent verbatim when present.</summary>
public sealed record SyncDownloadGrant(Uri Url, string? Range, long Offset, long Length, long TotalLength,
    DateTimeOffset LastModified, DateTimeOffset ExpiresAt);

public static class AccountValidation
{
    public static bool IsUsername(string? value) => value is { Length: >= 3 and <= 32 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    public static bool IsPassword(string? value) => value is { Length: >= 8 and <= 128 }
        && !string.IsNullOrWhiteSpace(value);
    public static bool IsEmail(string? value) => value is { Length: >= 3 and <= 254 }
        && !value.Any(char.IsWhiteSpace) && MailAddress.TryCreate(value, out var address)
        && address.DisplayName.Length == 0 && string.Equals(address.Address, value, StringComparison.OrdinalIgnoreCase);
    public static bool IsLogin(string? value) => IsUsername(value) || IsEmail(value);

    // Loopback URLs may be parsed for offline fixtures and legacy settings. Actual
    // transport is independently restricted by AccountService before dispatch.
    public static bool IsAllowedPlainHttpHost(Uri uri) => uri.Scheme == "http" && uri.IsLoopback;

    public static Uri ServerUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || !Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入有效的账号服务地址。", nameof(value));
        if (uri.Scheme == "http" && !IsAllowedPlainHttpHost(uri))
            throw new ArgumentException("账号服务须使用 HTTPS；本机验证可使用 localhost 或 127.0.0.1。", nameof(value));
        return uri;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AccountCaptchaConfiguration))]
[JsonSerializable(typeof(AccountCaptchaRequest))]
[JsonSerializable(typeof(AccountCredentials))]
[JsonSerializable(typeof(AccountRegistrationPending))]
[JsonSerializable(typeof(AccountRegistrationConfirm))]
[JsonSerializable(typeof(AccountRegistrationResend))]
[JsonSerializable(typeof(AccountUser))]
[JsonSerializable(typeof(AccountAvatarUpdate))]
[JsonSerializable(typeof(AccountCompanionNameUpdate))]
[JsonSerializable(typeof(AccountProfileUpdate))]
[JsonSerializable(typeof(AccountPasswordChange))]
[JsonSerializable(typeof(AccountClosureRequest))]
[JsonSerializable(typeof(AccountDeletionCapability))]
[JsonSerializable(typeof(AccountDeletionRequest))]
[JsonSerializable(typeof(AccountDeletionStatusRequest))]
[JsonSerializable(typeof(AccountDeletionResult))]
[JsonSerializable(typeof(AccountPasswordResetRequest))]
[JsonSerializable(typeof(AccountPasswordResetConfirm))]
[JsonSerializable(typeof(AccountEmailVerificationConfirm))]
[JsonSerializable(typeof(AppleChallengeRequest))]
[JsonSerializable(typeof(AppleChallengeResponse))]
[JsonSerializable(typeof(AppleSignInRequest))]
[JsonSerializable(typeof(AppleBindRequest))]
[JsonSerializable(typeof(AppleUnbindRequest))]
[JsonSerializable(typeof(AccountSessionResponse))]
[JsonSerializable(typeof(AccountSessionInfo))]
[JsonSerializable(typeof(AccountStatus))]
[JsonSerializable(typeof(AccountApiError))]
[JsonSerializable(typeof(AccountSyncObjectMetadata[]))]
[JsonSerializable(typeof(SyncUploadRequest))]
[JsonSerializable(typeof(SyncUploadGrant))]
[JsonSerializable(typeof(SyncDownloadRequest))]
[JsonSerializable(typeof(SyncDownloadGrant))]
[JsonSerializable(typeof(AccountMembership))]
[JsonSerializable(typeof(StoreKitConfiguration))]
[JsonSerializable(typeof(StoreKitTransactionRequest))]
[JsonSerializable(typeof(AccountDevice[]))]
[JsonSerializable(typeof(DeviceFeatureStatus))]
[JsonSerializable(typeof(DeviceEnrollmentRequest))]
[JsonSerializable(typeof(MembershipProduct[]))]
[JsonSerializable(typeof(PurchaseRequest))]
[JsonSerializable(typeof(PurchaseOrder))]
[JsonSerializable(typeof(PurchaseOrder[]))]
[JsonSerializable(typeof(FeedbackReceipt))]
[JsonSerializable(typeof(FeedbackItem))]
[JsonSerializable(typeof(FeedbackItem[]))]
public partial class AccountJsonContext : JsonSerializerContext;
