namespace Libzora.Core;

public sealed record AccountDeletionCapability(bool Enabled, int ReviewDays);
public sealed record AccountDeletionResult(string Status, bool NeedsAttention = false);

// Never log request data or serialize it into an account status, UI event or deep link.
public sealed class AccountDeletionRequest
{
    public Guid RequestId { get; init; }
    public string Confirmation { get; init; } = "";
    public string CurrentPassword { get; init; } = "";
    public string? AppleIdentityToken { get; init; }
    public string? AppleNonce { get; init; }
    public string? AppleAuthorizationCode { get; init; }
}

public sealed class AccountDeletionStatusRequest
{
    public Guid RequestId { get; init; }
}
