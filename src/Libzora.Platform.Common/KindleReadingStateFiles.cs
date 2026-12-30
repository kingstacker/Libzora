using System.Security.Cryptography;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Platform.Common;

/// <summary>Only existing, unique sidecars are eligible. PDF writes also require the UUID observed on read.</summary>
public static class KindleReadingStateFiles
{
    public const int MaximumBytes = 1024 * 1024;
    private static readonly SemaphoreSlim MountedWriteGate = new(1, 1);

    private static bool SafeName(string name) =>
        !string.IsNullOrWhiteSpace(name) && !name.StartsWith('.') && !name.EndsWith('.') && !name.EndsWith(' ')
        && name.IndexOfAny(['/', '\\', ':', '\0']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private const string PdfState = ".yjf";

    private static string? StateExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".azw3" => ".azw3f",
        ".mobi" => ".mbs",
        ".pdf" => PdfState,
        _ => null
    };

    private static bool IsPdfId(string name) => name.Length == 36 && Guid.TryParseExact(name, "D", out var id)
        && name.Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase);

    public static string[]? BookPath(KindleDevice device, KindleBook book, bool forWrite = false)
    {
        var path = book.RelativePath;
        if (device.Profile.Family != ReaderDeviceFamily.Kindle || StateExtension(path) is not { } extension
            || forWrite && extension == PdfState && book.PdfSidecarId.GetValueOrDefault() == Guid.Empty)
            return null;
        // WPD scans produce paths relative to documents; the other scans include it.
        var parts = path.Split(['/', '\\']);
        if (device.Transport == KindleTransport.Wpd) parts = ["documents", .. parts];
        if (parts.Length < 2 || !parts[0].Equals("documents", StringComparison.OrdinalIgnoreCase)
            || !device.Profile.IsBookPath(path) || !parts.All(SafeName))
            throw new InvalidOperationException(UiText.Get("设备书籍路径无效。"));
        return parts;
    }

    private static bool IsKpp(string name) => name.StartsWith("kpp_", StringComparison.OrdinalIgnoreCase);

    private static string ValidateWrite(KindleDevice device, string[] parts, Guid? pdfId, byte[] expected, byte[] replacement)
    {
        var extension = StateExtension(parts[^1]) ?? throw new NotSupportedException();
        if (extension != PdfState) return extension;
        if (pdfId.GetValueOrDefault() == Guid.Empty || device.Profile.Family != ReaderDeviceFamily.Kindle
            || parts.Length < 2 || !parts[0].Equals("documents", StringComparison.OrdinalIgnoreCase)
            || !device.Profile.IsBookPath(string.Join('/', parts)) || !parts.All(SafeName) || parts.Any(IsKpp))
            throw new NotSupportedException();
        if (!KindleReadingSidecar.IsPdfPositionUpdate(expected, replacement)) throw new InvalidDataException();
        return extension;
    }

    public static (byte[] Expected, byte[] Replacement) Snapshot(byte[] expected, byte[] replacement)
    {
        CheckSize(expected.Length);
        CheckSize(replacement.Length);
        if (expected.Length == 0 || replacement.Length == 0) throw new InvalidDataException();
        return (expected.ToArray(), replacement.ToArray());
    }

    private static void CheckSize(long size)
    {
        if (size is < 0 or > MaximumBytes) throw new InvalidDataException(UiText.Get("Kindle 阅读记录大小无效。"));
    }

    private static T? Unique<T>(IEnumerable<T> entries) where T : class
    {
        using var iterator = entries.GetEnumerator();
        if (!iterator.MoveNext()) return null;
        var first = iterator.Current;
        if (iterator.MoveNext()) throw new InvalidDataException(UiText.Get("无法唯一确认 Kindle 阅读记录。"));
        return first;
    }

    private static IOException Changed() => new(UiText.Get("Kindle 阅读记录已变化，请重新检测。"));

    private static void Verify(byte[] actual, byte[] expected)
    {
        if (!actual.AsSpan().SequenceEqual(expected)) throw Changed();
    }

    private static byte[] ReadBounded(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = source.Length;
        CheckSize(length);
        var data = new byte[(int)length];
        source.ReadExactly(data);
        if (source.ReadByte() != -1) throw Changed();
        return data;
    }

    private static void CreateVerified(string path, byte[] data)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(data);
            file.Flush(flushToDisk: true);
        }
        Verify(ReadBounded(path), data);
    }

    private static string Backup(AppPaths paths, KindleDevice device, string[] parts, byte[] original)
    {
        var bookKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('/', parts))))[..16];
        var directory = Path.Combine(paths.Backups, "KindleReadingState", KindleAnnotationBackupStore.ComputeDeviceKey(device), bookKey);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var backup = Path.Combine(directory, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}{StateExtension(parts[^1])}");
        CreateVerified(backup, original);
        return backup;
    }

    private static IOException RecoveryFailed(string backup, Exception failure, Exception recovery) =>
        new(UiText.Get("Kindle 阅读记录写入和自动恢复失败。本地备份：{0}", backup), new AggregateException(failure, recovery));

    private static void TryDelete(FileSystemInfo item)
    {
        try
        {
            if (item is DirectoryInfo directory) directory.Delete(recursive: true);
            else item.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? MountedFile(KindleDevice device, string[] parts, out Guid? pdfId)
    {
        pdfId = null;
        var extension = StateExtension(parts[^1]) ?? throw new NotSupportedException();
        if (device.Transport != KindleTransport.MassStorage || !Path.IsPathFullyQualified(device.RootPath))
            throw new InvalidOperationException(UiText.Get("设备书籍路径无效。"));
        var root = Path.GetFullPath(device.RootPath);
        RejectLink(root);
        var folder = ReaderDevicePaths.ResolveDirectory(root, Path.Combine(parts[..^1]));
        var book = Path.Combine(folder, parts[^1]);
        if (!File.Exists(book)) return null;
        RejectLink(book);
        var sidecar = Path.ChangeExtension(book, ".sdr");
        if (!Directory.Exists(sidecar)) return null;
        RejectLink(sidecar);
        if (extension == PdfState)
        {
            var identity = Unique(Directory.EnumerateDirectories(sidecar).Where(dir => IsPdfId(Path.GetFileName(dir))));
            if (identity is null) return null;
            RejectLink(identity);
            pdfId = Guid.ParseExact(Path.GetFileName(identity), "D");
            sidecar = Unique(Directory.EnumerateDirectories(identity).Where(dir =>
                Path.GetFileName(dir).Equals("book.sdr", StringComparison.OrdinalIgnoreCase)));
            if (sidecar is null) return null;
            RejectLink(sidecar);
        }
        var path = Unique(Directory.EnumerateFiles(sidecar).Where(file => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));
        if (path is null) return null;
        if (!SafeName(Path.GetFileName(path))) throw Changed();
        RejectLink(path);
        return path;
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(UiText.Get("设备目录不能是链接或联接点。"));
    }

    private static byte[]? ReadMounted(KindleDevice device, KindleBook book, string[] parts)
    {
        if (MountedFile(device, parts, out var pdfId) is not { } file) return null;
        var data = ReadBounded(file);
        if (data.Length > 0) book.PdfSidecarId = pdfId;
        return data;
    }

    public static Task<byte[]?> ReadMountedAsync(KindleDevice device, KindleBook book, CancellationToken token)
    {
        book.PdfSidecarId = null;
        var parts = BookPath(device, book);
        return Task.Run(() => parts is null ? null : ReadMounted(device, book, parts), token);
    }

    // Clear identities even when cancellation or an error opening the device prevents the first read.
    public static void ResetPdfIds(IReadOnlyList<KindleBook> books)
    {
        foreach (var book in books) book.PdfSidecarId = null;
    }

    public static Task<IReadOnlyDictionary<KindleBook, byte[]>> ReadMountedBatchAsync(KindleDevice device,
        IReadOnlyList<KindleBook> books, CancellationToken token)
    {
        ResetPdfIds(books);
        return Task.Run(() => CollectStates(device, books, token, (book, parts) => ReadMounted(device, book, parts)), token);
    }

    private static IReadOnlyDictionary<KindleBook, byte[]> CollectStates(KindleDevice device,
        IReadOnlyList<KindleBook> books, CancellationToken token, Func<KindleBook, string[], byte[]?> read)
    {
        var states = new Dictionary<KindleBook, byte[]>();
        foreach (var book in books)
        {
            book.PdfSidecarId = null;
            token.ThrowIfCancellationRequested();
            try
            {
                if (BookPath(device, book) is { } parts && read(book, parts) is { } data)
                    states[book] = data;
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
            {
                states[book] = [];
            }
        }
        return states;
    }

    public static async Task WriteMountedAsync(AppPaths paths, KindleDevice device, KindleBook book,
        byte[] expected, byte[] replacement, CancellationToken token)
    {
        var pdfId = book.PdfSidecarId;
        var parts = BookPath(device, book, forWrite: true) ?? throw new NotSupportedException();
        (expected, replacement) = Snapshot(expected, replacement);
        var extension = ValidateWrite(device, parts, pdfId, expected, replacement);

        string Resolve()
        {
            var file = MountedFile(device, parts, out var id) ?? throw Changed();
            if (extension == PdfState && (id != pdfId || IsKpp(Path.GetFileName(file)))) throw Changed();
            return file;
        }

        await MountedWriteGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var target = Resolve();
                Verify(ReadBounded(target), expected);
                var backup = Backup(paths, device, parts, expected);
                var staged = Path.Combine(Path.GetDirectoryName(target)!, $".libzora-{Guid.NewGuid():N}.part");
                try
                {
                    CreateVerified(staged, replacement);
                    if (Resolve() != target) throw Changed();
                    Verify(ReadBounded(target), expected);
                    Verify(ReadBounded(backup), expected);
                    token.ThrowIfCancellationRequested();
                    File.Replace(staged, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    try
                    {
                        if (Resolve() != target) throw Changed();
                        Verify(ReadBounded(target), replacement);
                    }
                    catch (Exception failure)
                    {
                        try
                        {
                            if (Resolve() != target) throw Changed();
                            CreateVerified(staged, expected);
                            if (Resolve() != target) throw Changed();
                            File.Replace(staged, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                            if (Resolve() != target) throw Changed();
                            Verify(ReadBounded(target), expected);
                        }
                        catch (Exception recovery) { throw RecoveryFailed(backup, failure, recovery); }
                        throw;
                    }
                }
                finally { TryDelete(new FileInfo(staged)); }
            }, token).ConfigureAwait(false);
        }
        finally { MountedWriteGate.Release(); }
    }

    /// <summary>Shared transaction for object stores. All operations use one native session.</summary>
    public abstract class Portable<T> where T : class
    {
        protected sealed record Entry(T Handle, string Id, string Name, bool IsFolder, long Size);
        protected abstract IEnumerable<Entry> Children(T? folder, CancellationToken token);
        protected abstract void Download(T file, string destination, CancellationToken token);
        protected abstract void Upload(T folder, string source, string name, CancellationToken token);
        protected abstract void Delete(T file);

        private static Entry? Named(IEnumerable<Entry> entries, string name) =>
            Unique(entries.Where(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));

        private sealed record StateFolder(Entry Directory, string BookId, string SidecarId,
            Guid? PdfId = null, string? UuidFolderId = null);

        private StateFolder? Folder(string[] parts, string extension, CancellationToken token,
            Dictionary<string, ILookup<string, Entry>>? cache = null)
        {
            ILookup<string, Entry> Index(Entry? entry)
            {
                var key = entry?.Id ?? string.Empty;
                if (cache is not null && cache.TryGetValue(key, out var hit)) return hit;
                var result = Children(entry?.Handle, token).ToLookup(e => e.Name, StringComparer.OrdinalIgnoreCase);
                if (cache is not null) cache[key] = result;
                return result;
            }
            Entry? parent = null;
            foreach (var segment in parts[..^1])
            {
                token.ThrowIfCancellationRequested();
                parent = Unique(Index(parent)[segment]);
                if (parent is not { IsFolder: true }) return null;
            }
            var siblings = Index(parent);
            if (Unique(siblings[parts[^1]]) is not { IsFolder: false } book
                || Unique(siblings[Path.ChangeExtension(parts[^1], ".sdr")]) is not { IsFolder: true } state) return null;
            if (extension != PdfState) return new(state, book.Id, state.Id);
            var identity = Unique(Children(state.Handle, token).Where(entry => entry.IsFolder && IsPdfId(entry.Name)));
            if (identity is null || Named(Children(identity.Handle, token), "book.sdr") is not { IsFolder: true } nested)
                return null;
            return new(nested, book.Id, state.Id, Guid.ParseExact(identity.Name, "D"), identity.Id);
        }

        private Entry? State(Entry folder, string extension, CancellationToken token)
        {
            var file = Unique(Children(folder.Handle, token).Where(entry =>
                !entry.IsFolder && entry.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));
            if (file is not null && !SafeName(file.Name)) throw Changed();
            return file;
        }

        private byte[] Read(Entry file, string destination, CancellationToken token)
        {
            CheckSize(file.Size);
            Download(file.Handle, destination, token);
            var data = ReadBounded(destination);
            if (file.Size > 0 && data.Length != file.Size) throw Changed();
            return data;
        }

        // Reuse a directory listing only for one read-only batch. Writes always re-enumerate.
        public IReadOnlyDictionary<KindleBook, byte[]> ReadBatch(KindleDevice device, IReadOnlyList<KindleBook> books, CancellationToken token)
        {
            var cache = new Dictionary<string, ILookup<string, Entry>>();
            return CollectStates(device, books, token, (book, parts) => Read(parts, token, book, cache));
        }

        public byte[]? Read(string[] parts, CancellationToken token, KindleBook? book = null)
        {
            if (book is not null) book.PdfSidecarId = null;
            return Read(parts, token, book, null);
        }

        private byte[]? Read(string[] parts, CancellationToken token, KindleBook? book,
            Dictionary<string, ILookup<string, Entry>>? cache)
        {
            if (StateExtension(parts[^1]) is not { } extension || Folder(parts, extension, token, cache) is not { } folder
                || State(folder.Directory, extension, token) is not { } file) return null;
            var temp = Directory.CreateTempSubdirectory();
            try
            {
                var data = Read(file, Path.Combine(temp.FullName, "state"), token);
                if (book is not null && data.Length > 0) book.PdfSidecarId = folder.PdfId;
                return data;
            }
            finally { TryDelete(temp); }
        }

        public void Write(AppPaths paths, KindleDevice device, string[] parts, byte[] expected, byte[] replacement,
            CancellationToken token, Guid? pdfSidecarId = null)
        {
            var extension = ValidateWrite(device, parts, pdfSidecarId, expected, replacement);
            var initial = Folder(parts, extension, token) ?? throw Changed();
            if (extension == PdfState && initial.PdfId != pdfSidecarId) throw Changed();
            var folder = initial.Directory;
            var original = State(folder, extension, token) ?? throw Changed();
            if (extension == PdfState && IsKpp(original.Name)) throw Changed();

            Entry? Resolve(CancellationToken cancellation)
            {
                var current = Folder(parts, extension, cancellation) ?? throw Changed();
                if (current.Directory.Id != folder.Id || current.BookId != initial.BookId
                    || current.SidecarId != initial.SidecarId || current.PdfId != initial.PdfId
                    || current.UuidFolderId != initial.UuidFolderId) throw Changed();
                var file = State(current.Directory, extension, cancellation);
                if (file is not null && file.Name != original.Name) throw Changed();
                return file;
            }

            var temp = Directory.CreateTempSubdirectory();
            var candidate = Path.Combine(temp.FullName, "candidate");
            var readback = Path.Combine(temp.FullName, "readback");
            var stageName = $"libzora-{Guid.NewGuid():N}.part";
            Entry? staged = null;
            try
            {
                Verify(Read(original, readback, token), expected);
                var backup = Backup(paths, device, parts, expected);
                CreateVerified(candidate, replacement);
                Upload(folder.Handle, candidate, stageName, token);
                staged = Named(Children(folder.Handle, token), stageName) ?? throw Changed();
                if (staged.IsFolder) throw Changed();
                Verify(Read(staged, readback, token), replacement);

                // Staging may take time. Resolve again without a directory cache and compare the
                // actual bytes (an object ID and size alone do not establish freshness).
                var current = Resolve(token) ?? throw Changed();
                if (current.Id != original.Id) throw Changed();
                Verify(Read(current, readback, token), expected);
                Verify(ReadBounded(backup), expected);
                token.ThrowIfCancellationRequested();
                string? installedId = null;
                try
                {
                    installedId = Install(folder.Handle, current.Handle, staged.Handle, candidate, original.Name, backup, token);
                    // WPD first exposes the new object ID during enumeration. Finish identifying
                    // the uploaded file even if cancellation will force us to roll it back.
                    using var identify = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    var installed = Resolve(extension == PdfState && installedId is null ? identify.Token : token) ?? throw Changed();
                    installedId ??= installed.Id;
                    if (installed.Id != installedId) throw Changed();
                    Verify(Read(installed, readback, token), replacement);
                }
                catch (Exception failure)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                        var restore = timeout.Token;
                        var remaining = Resolve(restore);
                        if (remaining is not null && installedId is not null && remaining.Id != installedId) throw Changed();
                        if (remaining is null || !Read(remaining, readback, restore).AsSpan().SequenceEqual(expected))
                        {
                            Verify(ReadBounded(backup), expected);
                            // A failed install may leave someone else's same-named object.
                            if (extension == PdfState && (remaining is not null && installedId is null
                                || Resolve(restore)?.Id != remaining?.Id)) throw Changed();
                            if (remaining is not null) Delete(remaining.Handle);
                            Upload(folder.Handle, backup, original.Name, restore);
                            var restored = Resolve(restore) ?? throw Changed();
                            Verify(Read(restored, readback, restore), expected);
                        }
                    }
                    catch (Exception recovery) { throw RecoveryFailed(backup, failure, recovery); }
                    throw;
                }
            }
            finally
            {
                // MTP firmware may have renamed the staged object to the final name. Never
                // delete by its old ID without also checking its current name.
                if (staged is { IsFolder: false })
                {
                    try
                    {
                        var leftover = Named(Children(folder.Handle, CancellationToken.None), stageName);
                        if (leftover is { IsFolder: false } && leftover.Id == staged.Id) Delete(leftover.Handle);
                    }
                    catch (Exception) { /* Cleanup must not mask the transaction result. */ }
                }
                TryDelete(temp);
            }
        }

        // MTP returns the committed object's identity. WPD assigns a new ID on upload.
        protected virtual string? Install(T folder, T current, T staged, string candidate, string name,
            string verifiedBackup, CancellationToken token)
        {
            Delete(current);
            Upload(folder, candidate, name, token);
            return null;
        }
    }
}
