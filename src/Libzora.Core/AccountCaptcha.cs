namespace Libzora.Core;

/// <summary>Public server capability only. The client never receives a Turnstile secret or verification verdict.</summary>
public sealed record AccountCaptchaConfiguration(bool Enabled);
public sealed record AccountCaptchaRequest(bool Enabled, string PageUrl);

/// <summary>Safe business error metadata; no provider response, token, quota or server configuration is exposed.</summary>
public sealed class AccountApiException(string message, string code, int? retryAfterSeconds = null) : InvalidOperationException(message)
{
    public string Code { get; } = code;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}
