using System.Runtime.InteropServices;
using Libzora.Infrastructure;

namespace Libzora.Platform.Common;

public sealed partial class AppleICloudSyncFileSystem
{
    internal static (int Status, string? Value) RunCloudKit(
        string zone, int action, string? record, string? key, string? path, string? expectedAccount, double timeout)
    {
        RequireApple();
        var status = Native.CloudKitCall(ICloudSyncContainer.Identifier, zone, action, record, key, path,
            expectedAccount, timeout, out var pointer);
        return (status, TakeString(pointer));
    }

    private static partial class Native
    {
        [DllImport(Library, EntryPoint = "lz_cloudkit_call", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CloudKitCall(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string container,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string zone, int action,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? record,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? key,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? path,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? expectedAccount,
            double timeout, out IntPtr value);
    }
}
