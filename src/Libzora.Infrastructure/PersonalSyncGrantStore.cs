using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

// Not an AccountMembership or an official storage capability. Only the authenticated
// device read can issue this local proof; settings, purchase receipts and UI cannot.
internal sealed record PersonalSyncOwner(string Channel, string Origin, AccountRegion Region,
    Guid Account, Guid Device, string AuthenticationRevision);
internal sealed record PersonalSyncGrant(PersonalSyncOwner Owner, string Tier, DateTimeOffset CheckedAt,
    DateTimeOffset Until, DateTimeOffset SeenAt, long Uptime, long SeenUptime, DateTimeOffset? RetryAt = null);

[JsonSerializable(typeof(PersonalSyncGrant))]
internal partial class PersonalSyncJson : JsonSerializerContext;

internal sealed class PersonalSyncGrantStore(AppPaths paths, ISecretProtector protector)
{
    // Foreground and background compositions can share one installation. Serialize
    // replacements and fence pre-refund device requests even across those instances.
    private sealed class State { internal long Version; internal bool Blocked; }
    private static readonly ConcurrentDictionary<string, State> States = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _file = Path.GetFullPath(Path.Combine(paths.Root, "account-sync", "personal-sync-v1.bin"));
    private State Gate => States.GetOrAdd(_file, static _ => new());
    internal long Version { get { lock (Gate) return Gate.Version; } }
    internal bool HasProof { get { lock (Gate) return !Gate.Blocked && File.Exists(_file); } }

    internal void Clear()
    {
        lock (Gate)
        {
            Gate.Version++;
            Gate.Blocked = true;
            try { File.Delete(_file); }
            catch (Exception e) when (StorageFailure(e)) { /* Never reuse it in this process. */ }
        }
    }

    internal void Replace(long version, PersonalSyncOwner owner, AccountStatus scope, DeviceFeatureStatus status,
        DateTimeOffset? serverDate, DateTimeOffset now)
    {
        lock (Gate)
        {
            if (version != Gate.Version) throw new DeviceFeatureRequiredException(SyncBuyoutSession.Requirement);
            var member = status.Membership;
            var lifetime = member.Tier == "lifetime" && (member.ManualLifetime || member.AppleStoreKitLifetime);
            if (serverDate is not { } server || (server - now).Duration() > TimeSpan.FromMinutes(2)
                || scope.ExpiresAt is not { } sessionEnd || sessionEnd <= now
                || !SyncBuyoutSession.IncludesVerifiedSync(status, now, scope)
                || (!lifetime && member.Tier is not ("trial" or "pro"))
                || (!lifetime && member.EntitlementExpiresAt is null))
            {
                Clear(); // Legacy replies without a reliable time/source remain online-only.
                return;
            }
            var end = now.AddDays(lifetime ? 7 : 1);
            if (member.EntitlementExpiresAt is { } featureEnd && featureEnd < end) end = featureEnd;
            if (sessionEnd < end) end = sessionEnd;
            if (server > now) end -= server - now;
            var uptime = Environment.TickCount64;
            if (end <= now || uptime <= 0 || !Save(new(owner, member.Tier, now, end, now, uptime, uptime))) Clear();
        }
    }

    // Only a transport outage may move the next attempt, never CheckedAt or Until.
    internal PersonalSyncGrant? Read(PersonalSyncOwner owner, DateTimeOffset now, TimeSpan? retryAfter)
    {
        lock (Gate)
        {
            if (Gate.Blocked || !File.Exists(_file)) return null;
            try
            {
                var proof = Load();
                if (proof is null || proof.Owner != owner) return null;
                var uptime = Environment.TickCount64;
                var lifetime = proof.Tier == "lifetime";
                if (proof.Tier is not ("lifetime" or "trial" or "pro")
                    || proof.Until - proof.CheckedAt > TimeSpan.FromDays(lifetime ? 7 : 1)
                    || now >= proof.Until || now < proof.SeenAt || proof.SeenAt < proof.CheckedAt
                    || proof.Uptime <= 0 || proof.SeenUptime < proof.Uptime || uptime < proof.SeenUptime
                    || uptime - proof.Uptime > (now - proof.CheckedAt).TotalMilliseconds + 1000
                    || uptime - proof.SeenUptime > (now - proof.SeenAt).TotalMilliseconds + 1000
                    || uptime - proof.Uptime >= (proof.Until - proof.CheckedAt).TotalMilliseconds)
                {
                    Clear(); // Clock rollback, elapsed-time reset or hard expiry requires a live check.
                    return null;
                }
                var due = now - proof.CheckedAt >= TimeSpan.FromDays(1)
                    || uptime - proof.Uptime >= TimeSpan.FromDays(1).TotalMilliseconds;
                var next = proof;
                if (due && lifetime && retryAfter is { } delay) next = next with { RetryAt = now + delay };
                if (now - proof.SeenAt >= TimeSpan.FromMinutes(1) || next != proof)
                {
                    next = next with { SeenAt = now, SeenUptime = uptime };
                    if (!Save(next)) { Clear(); return null; }
                }
                return !due || (lifetime && next.RetryAt > now) ? next : null;
            }
            catch (Exception e) when (StorageFailure(e)) { return null; }
        }
    }

    private PersonalSyncGrant? Load()
    {
        using var stream = File.OpenRead(_file);
        if (stream.Length is <= 0 or > 8192) return null;
        var cipher = new byte[stream.Length];
        stream.ReadExactly(cipher);
        var data = protector.Unprotect(cipher);
        try { return JsonSerializer.Deserialize(data, PersonalSyncJson.Default.PersonalSyncGrant); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private bool Save(PersonalSyncGrant proof)
    {
        var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var data = JsonSerializer.SerializeToUtf8Bytes(proof, PersonalSyncJson.Default.PersonalSyncGrant);
            try
            {
                using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(protector.Protect(data));
                stream.Flush(true);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
            SettingsFile.Publish(temp, _file);
            Gate.Blocked = false;
            return true;
        }
        catch (Exception e) when (StorageFailure(e)) { return false; }
        finally
        {
            try { File.Delete(temp); } catch (Exception e) when (StorageFailure(e)) { }
        }
    }

    private static bool StorageFailure(Exception e) => e is IOException or UnauthorizedAccessException
        or CryptographicException or SecretStoreUnavailableException or JsonException or FormatException;
}
