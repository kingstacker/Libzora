#if LIBZORA_SWIFT_UI
using System.Runtime.InteropServices;
using System.Text.Json;
using Foundation;
using Libzora.Core;
using Security;

namespace Libzora.iOSHead;

// This item is not shared with widgets, iCloud Keychain, exports or backups.
// Legacy unbounded evidence is not a verified, time-limited entitlement.
internal static class IOSLocalGrantStore
{
    internal static readonly string Channel = AccountServerEndpoints.IsFullBetaBuild ? "full-beta"
        : AccountServerEndpoints.IsProductionBuild ? "production" : "fixture";

    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "clock_gettime_nsec_np")]
    private static extern ulong ContinuousNanoseconds(int clock);

    // Darwin CLOCK_MONOTONIC_RAW (includes sleep). Used locally for elapsed
    // time only; never sent to the account service or to analytics.
    internal static long Elapsed => (long)(ContinuousNanoseconds(4) / 1_000_000);

    private static SecRecord Query() => new(SecKind.GenericPassword)
    {
        Service = NSBundle.MainBundle.BundleIdentifier ?? "com.kingstacker.libzora",
        Account = "local-only-grant-v3." + Channel, Synchronizable = false
    };

    // A failed Keychain invalidation may only deny access. This preference
    // can never mint a grant, and is cleared only by a successful replacement.
    private static string Blocked => "libzora.local-grant.blocked." + Channel;
    private static bool _blocked;

    internal static IOSLocalEntitlement? Read()
    {
        try
        {
            if (_blocked || NSUserDefaults.StandardUserDefaults.BoolForKey(Blocked)) return null;
            using var query = Query();
            using var data = SecKeyChain.QueryAsData(query, false, out var status);
            return status == SecStatusCode.Success && data is not null
                ? JsonSerializer.Deserialize(data.ToArray(), IOSLocalGrantContext.Default.IOSLocalEntitlement)
                : null;
        }
        catch (Exception) { return null; }
    }

    internal static bool Replace(IOSLocalEntitlement? value)
    {
        try
        {
            _blocked = true;
            NSUserDefaults.StandardUserDefaults.SetBool(true, Blocked);
            using var query = Query();
            if (SecKeyChain.Remove(query) is not (SecStatusCode.Success or SecStatusCode.ItemNotFound)) return false;
            if (value is null) return true;
            using var record = Query();
            record.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
            using var data = NSData.FromArray(JsonSerializer.SerializeToUtf8Bytes(value,
                IOSLocalGrantContext.Default.IOSLocalEntitlement));
            record.ValueData = data;
            if (SecKeyChain.Add(record) != SecStatusCode.Success) return false;
            NSUserDefaults.StandardUserDefaults.RemoveObject(Blocked);
            _blocked = false;
            return true;
        }
        catch (Exception) { return false; }
    }
}
#endif
