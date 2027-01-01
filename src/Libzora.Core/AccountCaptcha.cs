namespace Libzora.Core;

/// <summary>Public server capability only. The client never receives a Turnstile secret or verification verdict.</summary>
public sealed record AccountCaptchaConfiguration(bool Enabled);
public sealed record AccountCaptchaRequest(bool Enabled, string PageUrl);

/// <summary>Safe business error metadata; no provider response, token, quota or server configuration is exposed.</summary>
public sealed class AccountApiException(string message, string code, int? retryAfterSeconds, Exception? innerException)
    : InvalidOperationException(message, innerException)
{
    public AccountApiException(string message, string code, int? retryAfterSeconds = null)
        : this(message, code, retryAfterSeconds, null) { }

    // A pending code cannot restore a withdrawn invitation or reserve a seat.
    public static bool EndsRegistration(string code) => code is
        "registration_expired" or "OTP_EXPIRED" or "registration_already_completed" or
        "registration_not_allowed" or "beta_invitation_required" or "beta_capacity_reached";
    public bool RegistrationEnded => EndsRegistration(Code);
    public string Code { get; } = code;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}
