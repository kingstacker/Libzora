using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Checks devices every 24 hours and at a known trial expiry, across app restarts.</summary>
public sealed class AccountDeviceMonitor(AccountService accounts, AppPaths paths, TimeProvider? timeProvider = null) : IDisposable
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private int _started;
    private Task? _worker;
    private string Checkpoint => Path.Combine(paths.Data, "device-check.json");

    public event EventHandler<AccountMembershipExpiredEventArgs>? MembershipExpired;
    public event EventHandler<AccountMembershipExpiringEventArgs>? MembershipExpiring;

    public void Start(Func<CancellationToken>? currentPermit = null)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _worker = RunAsync(currentPermit);
    }

    public async Task<bool> CheckIfDueAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            var account = await accounts.GetStatusAsync(cancellationToken: token);
            if (!account.IsLoggedIn) return false;
            var device = await accounts.GetDeviceAsync(token);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{account.Region}|{account.ServerUrl}|{account.User!.Id}|{device.DeviceId}")));
            var checks = new Dictionary<string, DateTimeOffset>();
            if (File.Exists(Checkpoint) && new FileInfo(Checkpoint).Length <= 65536)
            {
                try
                {
                    checks = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(Checkpoint, token),
                        DeviceCheckJsonContext.Default.DictionaryStringDateTimeOffset) ?? checks;
                }
                catch (JsonException) { }
            }
            var now = _clock.GetUtcNow();
            var activeExpiryKey = "trial-active-expiry:" + key;
            var hasExpiry = checks.TryGetValue(activeExpiryKey, out var activeExpiry)
                || checks.TryGetValue("plus-active-expiry:" + key, out activeExpiry);
            var expiryDue = hasExpiry && activeExpiry <= now;
            var reminderDue = hasExpiry && MemberEntitlements.TrialRenewalReminder(activeExpiry, now) is { } dueThreshold
                && (!checks.TryGetValue("trial-expiring:" + dueThreshold + ":" + key, out var remindedExpiry) || remindedExpiry != activeExpiry);
            // A newly reached 3/2/1-day reminder is due independently of the daily
            // device heartbeat; otherwise a recent check can suppress the next notice.
            if (!expiryDue && !reminderDue && checks.TryGetValue(key, out var previous)
                && previous <= now && now-previous < TimeSpan.FromDays(1)) return false;
            // Connection failures don't erase a valid local session or record a successful check.
            var expected = new AccountChangeScope(account.User!.Id, account.Region, account.ServerUrl, account.SessionGeneration);
            DeviceFeatureStatus? verified;
            try { verified = await new DeviceMembershipService(accounts).RefreshAsync(token, expected); }
            catch (DeviceFeatureRequiredException)
            {
                var current = await accounts.GetStatusAsync(cancellationToken: token);
                if (current.IsLoggedIn || current.Region != account.Region || current.ServerUrl != account.ServerUrl) throw;
                verified = null; // The device endpoint already invalidated this exact session.
            }
            var checkedAccount = await accounts.GetStatusAsync(cancellationToken: token);
            if (checkedAccount.Region != account.Region || checkedAccount.ServerUrl != account.ServerUrl
                || (checkedAccount.IsLoggedIn && (checkedAccount.User?.Id != account.User?.Id
                    || checkedAccount.SessionGeneration != account.SessionGeneration))) return false;
            AccountMembershipExpiredEventArgs? notice = null;
            AccountMembershipExpiringEventArgs? expiring = null;
            if (checkedAccount.IsLoggedIn && verified is { } status)
            {
                now = _clock.GetUtcNow();
                checks.Remove("plus-active-expiry:" + key);
                var hasCloudOnlySubscription = status.Membership is
                    { Tier: "pro", ProExpiresAt: null, CloudProExpiresAt: not null, IndependentTrialProExpiresAt: null };
                var isActiveCloudSubscription = status.Membership is
                    { Tier: "pro", ProExpiresAt: null, CloudProExpiresAt: { } cloudEnd } && cloudEnd > now;
                if (!isActiveCloudSubscription && MemberEntitlements.EffectiveTier(status.Membership, now) == "trial"
                    && status.Membership.FeatureExpiresAt is { } nextExpiry && nextExpiry > now)
                {
                    checks[activeExpiryKey] = nextExpiry;
                    if (MemberEntitlements.TrialRenewalReminder(nextExpiry, now) is { } threshold)
                    {
                        var reminderKey = "trial-expiring:" + threshold + ":" + key;
                        if (!checks.TryGetValue(reminderKey, out var notified) || notified != nextExpiry)
                        {
                            // Persist only the current 3/2/1-day threshold for this expiry.
                            // Reopening does not repeat it, and a first visit within one
                            // day never backfills missed earlier notices.
                            checks[reminderKey] = nextExpiry;
                            expiring = new(nextExpiry, Math.Max(1, (int)Math.Ceiling((nextExpiry - now).TotalDays)),
                                MemberEntitlements.TrialRenewalMessage(nextExpiry, now));
                        }
                    }
                }
                else
                    checks.Remove(activeExpiryKey);
                if (!hasCloudOnlySubscription && status.Membership.FeatureExpiresAt is { } expiry && expiry <= now
                    && MemberEntitlements.EffectiveTier(status.Membership, now) == "free")
                {
                    var noticeKey = "trial-expiry:" + key;
                    if (!checks.TryGetValue(noticeKey, out var notifiedExpiry) || notifiedExpiry != expiry)
                    {
                        checks[noticeKey] = expiry;
                        notice = new(expiry, MemberEntitlements.TrialExpiryMessage(expiry, now));
                    }
                }
            }
            checks[key] = now;
            checks = checks.OrderByDescending(item => item.Value).Take(64).ToDictionary(item => item.Key, item => item.Value);
            using var lease = await SettingsWriteLock.AcquireAsync(paths, token);
            var temporary = Checkpoint + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(checks,
                    DeviceCheckJsonContext.Default.DictionaryStringDateTimeOffset), token);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(temporary, Checkpoint, overwrite: true);
            }
            finally { File.Delete(temporary); }
            if (notice is not null) MembershipExpired?.Invoke(this, notice);
            if (expiring is not null) MembershipExpiring?.Invoke(this, expiring);
            return true;
        }
        finally { _gate.Release(); }
    }

    private async Task RunAsync(Func<CancellationToken>? currentPermit)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), _clock);
        try
        {
            do
            {
                var permit = currentPermit?.Invoke() ?? CancellationToken.None;
                if (permit.IsCancellationRequested) continue;
                using var check = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, permit);
                try { await CheckIfDueAsync(check.Token); }
                catch (OperationCanceledException) when (check.IsCancellationRequested) { }
                catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            } while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        // The cancellation is observed by both the account HTTP request and the timer.
        _ = _worker;
    }
}

public sealed record AccountMembershipExpiredEventArgs(DateTimeOffset ExpiredAt, string Message);

public sealed record AccountMembershipExpiringEventArgs(DateTimeOffset ExpiresAt, int DaysRemaining, string Message);

[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
internal partial class DeviceCheckJsonContext : JsonSerializerContext;
