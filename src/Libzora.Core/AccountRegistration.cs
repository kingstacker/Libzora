namespace Libzora.Core;

/// <summary>Anonymous pending registration, not an account or a session.</summary>
public sealed record AccountRegistrationPending(Guid RegistrationId, DateTimeOffset ExpiresAt)
{
    public int? RetryAfterSeconds { get; init; }
}

// A code is secret-bearing: do not use a record whose ToString exposes it.
public sealed class AccountRegistrationConfirm
{
    public Guid RegistrationId { get; init; }
    public string Code { get; init; } = "";
}

public sealed class AccountRegistrationResend
{
    public Guid RegistrationId { get; init; }
    public string? TurnstileToken { get; init; }
}

/// <summary>Transient UI state; never persists credentials or crosses an account region.</summary>
public sealed class AccountRegistrationProgress
{
    public AccountRegistrationPending? Pending { get; private set; }
    public DateTimeOffset ResendAt { get; private set; }
    public bool IsResumed { get; private set; }
    public void Update(AccountRegistrationPending pending, DateTimeOffset now, bool resumed = false)
    {
        IsResumed = resumed || (IsResumed && Pending?.RegistrationId == pending.RegistrationId);
        Pending = pending;
        var next = now.AddSeconds(Math.Clamp(pending.RetryAfterSeconds ?? 60, resumed ? 0 : 1, 86400));
        if (!resumed || next > ResendAt) ResendAt = next;
    }
    public void ApplyRetryAfter(int seconds, DateTimeOffset now)
    {
        var next = now.AddSeconds(Math.Clamp(seconds, 1, 86400));
        if (next > ResendAt) ResendAt = next;
    }
    public void Clear() { InvalidatePending(); ResendAt = default; }
    /// <summary>Editing credentials invalidates the pending code, not the server's resend limit.</summary>
    public void InvalidatePending() { Pending = null; IsResumed = false; }
    public bool CanRequestCode(DateTimeOffset now) => ResendSeconds(now) == 0;
    public bool IsExpired(DateTimeOffset now) => Pending is null || Pending.ExpiresAt <= now;
    public int RemainingSeconds(DateTimeOffset now) => Pending is null ? 0 : Seconds(Pending.ExpiresAt, now);
    public int ResendSeconds(DateTimeOffset now) => Seconds(ResendAt, now);
    public static bool IsCode(string? code) => code is { Length: 6 or 8 } && code.All(char.IsAsciiDigit);
    private static int Seconds(DateTimeOffset until, DateTimeOffset now) =>
        (int)Math.Clamp(Math.Ceiling((until - now).TotalSeconds), 0, int.MaxValue);
}
