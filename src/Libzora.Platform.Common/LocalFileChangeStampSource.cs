using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Libzora.Core;
using Microsoft.Win32.SafeHandles;

namespace Libzora.Platform.Common;

/// <summary>
/// Kernel identity + change time, not the user-restorable modification time.
/// Coarse timestamps, unsupported calls and non-regular files fail closed.
/// A privileged filesystem rollback or forged kernel metadata is outside this
/// contract; portable library restore must reset the sync baseline as before.
/// </summary>
public sealed class LocalFileChangeStampSource : ILocalFileChangeStampSource
{
    private static readonly LocalFileChangeStamp Missing = new(false, 0, "missing");

    public LocalFileChangeStamp? Read(string path)
    {
        try
        {
            // Remote/coarse filesystems may cache metadata or have no durable
            // change clock. Never turn their mtime/size into an idle proof.
            // DriveInfo on Unix accepts a path on the actual mounted filesystem.
            if (File.Exists(path))
            {
                var format = new DriveInfo(path).DriveFormat.ToLowerInvariant();
                if (format is not ("apfs" or "ntfs" or "refs" or "ext2" or "ext3" or "ext4"
                    or "btrfs" or "xfs" or "tmpfs" or "overlay" or "overlayfs")) return null;
            }
            if (OperatingSystem.IsWindows()) return ReadWindows(path);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
                return ReadApple(path);
            if (OperatingSystem.IsLinux()) return ReadLinux(path);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
        {
            return null;
        }
    }

    private static LocalFileChangeStamp? ReadApple(string path)
    {
        // Darwin 64-bit struct stat (144 bytes), identical on x64/arm64.
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) return null;
        var data = new byte[144];
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? AppleStat64(path, data) : AppleStat(path, data);
        if (result != 0) return Marshal.GetLastPInvokeError() is 2 or 20 ? Missing : null;
        if ((U16(data, 4) & 0xf000) != 0x8000) return null;
        var changedSeconds = I64(data, 64); var changedNanos = I64(data, 72);
        // HFS/FAT-like coarse clocks cannot distinguish rapid same-size writes.
        if (changedSeconds <= 0 || changedNanos <= 0 || changedNanos >= 1_000_000_000) return null;
        var length = I64(data, 96);
        if (length < 0) return null;
        return new(true, length, $"darwin:{U32(data, 0)}:{U64(data, 8)}:{U32(data, 120)}:"
            + $"{changedSeconds}:{changedNanos}:{I64(data, 48)}:{I64(data, 56)}:{I64(data, 80)}:{I64(data, 88)}:{length}");
    }

    private static LocalFileChangeStamp? ReadLinux(string path)
    {
        // statx has a fixed 256-byte ABI on all Linux architectures. Request
        // inode, mode, size, mtime, ctime and birthtime; absent fields fail closed.
        var data = new byte[256];
        const uint required = 0x001 | 0x040 | 0x080 | 0x100 | 0x200;
        if (LinuxStatx(-100, path, 0x100, required | 0x800, data) != 0)
            return Marshal.GetLastPInvokeError() is 2 or 20 ? Missing : null;
        if ((U32(data, 0) & required) != required || (U16(data, 28) & 0xf000) != 0x8000) return null;
        var changedSeconds = I64(data, 96); var changedNanos = U32(data, 104);
        if (changedSeconds <= 0 || changedNanos == 0 || changedNanos >= 1_000_000_000) return null;
        var length = I64(data, 40); if (length < 0) return null;
        return new(true, length, $"statx:{U32(data, 136)}:{U32(data, 140)}:{U64(data, 32)}:"
            + $"{changedSeconds}:{changedNanos}:{I64(data, 112)}:{U32(data, 120)}:{I64(data, 80)}:{U32(data, 88)}:{length}");
    }

    private static LocalFileChangeStamp? ReadWindows(string path)
    {
        SafeFileHandle handle;
        try { handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return Missing; }
        catch (DirectoryNotFoundException) { return Missing; }
        using (handle)
        {
            if (!GetBasicInfo(handle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>())
                || !GetIdInfo(handle, 18, out var id, (uint)Marshal.SizeOf<IdInfo>())
                || !GetStandardInfo(handle, 1, out var standard, (uint)Marshal.SizeOf<StandardInfo>())
                || basic.ChangeTime <= 0 || standard.Directory || standard.EndOfFile < 0
                || (basic.Attributes & 0x400) != 0) return null; // reparse point
            return new(true, standard.EndOfFile,
                $"win:{id.Volume}:{id.Low}:{id.High}:{basic.ChangeTime}:{basic.WriteTime}:{basic.CreationTime}:{standard.EndOfFile}");
        }
    }

    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static ulong U64(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset));
    private static long I64(byte[] bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset));
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "lstat", SetLastError = true)]
    private static extern int AppleStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] data);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int AppleStat64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] data);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, [Out] byte[] data);
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public long CreationTime, AccessTime, WriteTime, ChangeTime; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo { public ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile; public uint Links;
        [MarshalAs(UnmanagedType.U1)] public bool DeletePending;
        [MarshalAs(UnmanagedType.U1)] public bool Directory;
    }
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInfo(SafeFileHandle handle, int kind, out BasicInfo info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdInfo(SafeFileHandle handle, int kind, out IdInfo info, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandardInfo(SafeFileHandle handle, int kind, out StandardInfo info, uint size);
}
