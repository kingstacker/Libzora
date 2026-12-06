using System.Runtime.InteropServices;

namespace Libzora.Platform.MacOS.Mtp;

/// <summary>
/// Minimal libmtp binding. macOS has no MTP driver, so Kindle devices that
/// expose MTP (instead of USB mass storage) can only be reached through
/// libmtp. Calibre uses the same library on macOS.
/// </summary>
internal static class LibMtp
{
    internal const string LibraryName = "libmtp";

    // LIBMTP filetype values (libmtp.h). Folders are type 0.
    internal const int FileTypeFolder = 0;
    internal const int FileTypeUnknown = 44;

    // LIBMTP_FILES_AND_FOLDERS_ROOT
    internal const uint FilesAndFoldersRoot = 0xFFFFFFFF;

    internal const int ErrorNone = 0;

    // A static constructor runs before the first P/Invoke declared on this
    // type, which is exactly when the bundled libmtp needs to be resolved.
    // (CA2255 discourages [ModuleInitializer] in libraries.)
    private static readonly object LibrarySync = new();
    private static IntPtr _library;

    static LibMtp() =>
        NativeLibrary.SetDllImportResolver(typeof(LibMtp).Assembly,
            static (name, _, _) => name == LibraryName ? LoadLibrary() : IntPtr.Zero);

    private static IntPtr LoadLibrary()
    {
        lock (LibrarySync)
        {
            if (_library != IntPtr.Zero) return _library;
            var candidates = LibraryCandidates(AppContext.BaseDirectory, RuntimeInformation.ProcessArchitecture);
            foreach (var candidate in candidates)
            {
                if (!NativeLibrary.TryLoad(candidate, out var library)) continue;
                Console.Error.WriteLine($"MTP native library loaded ({RuntimeInformation.ProcessArchitecture}): {candidate}");
                return _library = library;
            }
            if (NativeLibrary.TryLoad("libmtp.9.dylib", out var fallback)) return _library = fallback;
            var detail = $"Cannot load libmtp and its libusb dependency for {RuntimeInformation.ProcessArchitecture}. " +
                         $"Searched: {string.Join(", ", candidates)}. " +
                         "For a macOS source checkout, run dotnet build src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj " +
                         "or bash scripts/prepare-macos-mtp-debug.sh <output-directory>.";
            Console.Error.WriteLine(detail);
            throw new DllNotFoundException(detail);
        }
    }

    internal static IReadOnlyList<string> LibraryCandidates(string baseDirectory, Architecture architecture)
    {
        // The bundled MCP helper is one directory below the main executable.
        // NuGet-style native layouts must match the running process, not the
        // host OS architecture (which can differ under Rosetta).
        var rid = architecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        return new[] { baseDirectory, Path.GetFullPath(Path.Combine(baseDirectory, "..")) }
            .SelectMany(directory => new[]
            {
                Path.Combine(directory, "libmtp.9.dylib"),
                Path.Combine(directory, "libmtp.dylib"),
                Path.Combine(directory, "runtimes", rid, "native", "libmtp.9.dylib")
            }).ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceEntry
    {
        public IntPtr Vendor;
        public ushort VendorId;
        public IntPtr Product;
        public ushort ProductId;
        public uint DeviceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawDevice
    {
        public DeviceEntry Entry;
        public uint BusLocation;
        public byte DevNum;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct File
    {
        public uint ItemId;
        public uint ParentId;
        public uint StorageId;
        public IntPtr FileName;
        public ulong FileSize;
        public long ModificationDate;
        public int FileType;
        public IntPtr Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceStorage
    {
        public uint Id;
        public ushort StorageType;
        public ushort FilesystemType;
        public ushort AccessCapability;
        public ulong MaxCapacity;
        public ulong FreeSpaceInBytes;
        public ulong FreeSpaceInObjects;
        public IntPtr StorageDescription;
        public IntPtr VolumeIdentifier;
        public IntPtr Next;
        public IntPtr Prev;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Error
    {
        public int ErrorNumber;
        public IntPtr ErrorText;
        public IntPtr Next;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ProgressCallback(ulong sent, ulong total, IntPtr data);

    // LIBMTP_mtpdevice_struct: object_bitsize, params, usbinfo, storage, ...
    // Only the storage pointer is needed; it follows three 8-byte fields.
    internal const int DeviceStorageOffset = 24;

    // libmtp_file_t::next offset (8 bytes of ids + utf8 pointer + size + time + enum + padding).
    internal const int FileNextOffset = 48;

    [DllImport(LibraryName)] internal static extern void LIBMTP_Init();
    [DllImport(LibraryName)] internal static extern int LIBMTP_Detect_Raw_Devices(out IntPtr devices, out int count);
    [DllImport(LibraryName)] internal static extern IntPtr LIBMTP_Open_Raw_Device_Uncached(IntPtr rawDevice);
    [DllImport(LibraryName)] internal static extern void LIBMTP_Release_Device(IntPtr device);
    [DllImport(LibraryName)] internal static extern IntPtr LIBMTP_Get_Modelname(IntPtr device);
    [DllImport(LibraryName)] internal static extern IntPtr LIBMTP_Get_Manufacturername(IntPtr device);
    [DllImport(LibraryName)] internal static extern IntPtr LIBMTP_Get_Serialnumber(IntPtr device);
    [DllImport(LibraryName)] internal static extern int LIBMTP_Get_Storage(IntPtr device, int sortBy);
    [DllImport(LibraryName)] internal static extern IntPtr LIBMTP_Get_Files_And_Folders(IntPtr device, uint storageId, uint parentId);
    [DllImport(LibraryName)] internal static extern IntPtr LIBMTP_new_file_t();
    [DllImport(LibraryName)] internal static extern void LIBMTP_destroy_file_t(IntPtr file);
    [DllImport(LibraryName)] internal static extern int LIBMTP_Send_File_From_File(
        IntPtr device, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr file,
        ProgressCallback? progress, IntPtr data);
    [DllImport(LibraryName)] internal static extern int LIBMTP_Get_File_To_File(
        IntPtr device, uint fileId, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ProgressCallback? progress, IntPtr data);
    [DllImport(LibraryName)] internal static extern int LIBMTP_Delete_Object(IntPtr device, uint objectId);
    [DllImport(LibraryName)] internal static extern uint LIBMTP_Create_Folder(
        IntPtr device, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint parentId, uint storageId);
    [DllImport(LibraryName)] internal static extern int LIBMTP_Set_Object_Filename(
        IntPtr device, uint objectId, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName);
    [DllImport(LibraryName)] internal static extern void LIBMTP_Dump_Errorstack(IntPtr device);
    [DllImport(LibraryName)] internal static extern void LIBMTP_Clear_Errorstack(IntPtr device);
    [DllImport(LibraryName)] internal static extern void LIBMTP_FreeMemory(IntPtr memory);

    internal static string ToString(IntPtr value) =>
        value == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(value) ?? string.Empty;

    internal static string ToOwnedString(IntPtr value)
    {
        try { return ToString(value); }
        finally
        {
            if (value != IntPtr.Zero) LIBMTP_FreeMemory(value);
        }
    }

    internal static IReadOnlyList<string> ReadErrorStack(IntPtr device)
    {
        if (device == IntPtr.Zero) return [];
        var messages = new List<string>();
        // errorstack is the fifth 8-byte field of LIBMTP_mtpdevice_struct.
        var error = Marshal.ReadIntPtr(device, 32);
        while (error != IntPtr.Zero && messages.Count < 8)
        {
            var entry = Marshal.PtrToStructure<Error>(error);
            messages.Add($"[{entry.ErrorNumber}] {ToString(entry.ErrorText)}");
            error = entry.Next;
        }
        return messages;
    }
}
