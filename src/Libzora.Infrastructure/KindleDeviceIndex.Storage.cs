using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal static partial class KindleDeviceIndex
{
    private static readonly object WriteGate = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static KindleDeviceIndexDocument? Parse(byte[] bytes)
    {
        var payload = bytes.AsSpan();
        if (payload.StartsWith(Encoding.UTF8.Preamble)) payload = payload[Encoding.UTF8.Preamble.Length..];
        return TryParse(Utf8.GetString(payload));
    }

    // Only restore over our own candidate or a torn transfer. A complete JSON document
    // might be a newer version written by another client, even if we cannot parse its schema.
    private static bool CanRestore(byte[]? current, byte[] replacement)
    {
        if (current is null || current.AsSpan().SequenceEqual(replacement)) return true;
        try
        {
            using var json = JsonDocument.Parse(current);
            return false;
        }
        catch (JsonException) { return true; }
    }

    private static bool Unavailable(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or COMException
        or ArgumentException or OverflowException;

    private static void Verify(byte[]? actual, byte[]? expected)
    {
        if ((actual is null) != (expected is null) || !actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException();
    }

    private static byte[] ReadBounded(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > MaximumIndexBytes) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    private static void CreateVerified(string path, byte[] bytes)
    {
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        Verify(ReadBounded(path), bytes);
    }

    // A store belongs to a single scan or confirmed sync. Keep the exact bytes read before
    // metadata enrichment so even a scan cannot overwrite a newer reading baseline.
    internal abstract class Store
    {
        private byte[]? _observed;
        private bool _writable;

        protected abstract byte[]? ReadBytes(CancellationToken token);
        protected abstract void Replace(byte[]? original, byte[] replacement, CancellationToken token);

        public KindleDeviceIndexDocument? Read(CancellationToken token)
        {
            _writable = false;
            try
            {
                token.ThrowIfCancellationRequested();
                lock (WriteGate) _observed = ReadBytes(token);
                if (_observed is null)
                {
                    _writable = true;
                    return null;
                }
                var index = Parse(_observed);
                if (index is null || !ValidDeviceId(index, out _)
                    || ToDictionary(index, ReaderDeviceProfiles.Kindle.BooksDirectory).Count != index.Entries.Count) return null;
                _writable = !index.Entries.Any(entry => entry.InvalidReadingSync);
                return index;
            }
            catch (Exception error) when (Unavailable(error)) { return null; }
        }

        private bool Save(KindleDeviceIndexDocument index, CancellationToken token)
        {
            if (!_writable) return false;
            var replacement = Utf8.GetBytes(Serialize(index));
            if (replacement.Length > MaximumIndexBytes) return false;
            try
            {
                lock (WriteGate)
                {
                    token.ThrowIfCancellationRequested();
                    Replace(_observed, replacement, token);
                }
                return true;
            }
            catch (Exception error) when (Unavailable(error)) { return false; }
        }

        public bool SaveReading(KindleDevice device, IReadOnlyList<KindleReadingIndexUpdate> updates, CancellationToken token)
        {
            if (!device.Profile.SupportsRootIndex || updates.Count == 0) return false;
            var index = Read(token);
            return _writable && TryApplyUpdates(index, device.Profile.BooksDirectory, updates) && Save(index!, token);
        }

        public void FinishScan(KindleDevice device, KindleDeviceIndexDocument? previous,
            IEnumerable<KindleScanCacheEntry> entries, IEnumerable<KindleBook> enumerated,
            IEnumerable<KindleBook> visible, CancellationToken token)
        {
            var directory = device.Profile.BooksDirectory;
            var (updated, changed) = BuildUpdated(previous, entries, directory, enumerated);
            var persisted = !changed ? previous : Save(updated, token) ? updated : Read(token);
            ApplyReadingIndex(persisted, visible, directory);
        }
    }

    public static Task<bool> SaveMountedAsync(KindleDevice device, IReadOnlyList<KindleReadingIndexUpdate> updates,
        CancellationToken token) => Task.Run(() => device.Transport == KindleTransport.MassStorage
            && new Mounted(device.RootPath).SaveReading(device, updates, token), token);

    internal sealed class Mounted(string root) : Store
    {
        private readonly string _path = Path.Combine(root, FileName);

        protected override byte[]? ReadBytes(CancellationToken token)
        {
            if (!Path.IsPathFullyQualified(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
            try
            {
                if (File.GetAttributes(_path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
                return ReadBounded(_path);
            }
            catch (FileNotFoundException) { return null; }
        }

        protected override void Replace(byte[]? original, byte[] replacement, CancellationToken token)
        {
            var staged = $"{_path}.{Guid.NewGuid():N}.part";
            var backup = $"{_path}.{Guid.NewGuid():N}.bak";
            try
            {
                CreateVerified(staged, replacement);
                Verify(ReadBytes(token), original);
                token.ThrowIfCancellationRequested();
                if (original is null) File.Move(staged, _path);
                else File.Replace(staged, _path, backup, ignoreMetadataErrors: true);
                try
                {
                    if (original is not null) Verify(ReadBounded(backup), original);
                    Verify(ReadBytes(token), replacement);
                }
                catch
                {
                    // Restore the actual displaced file, including an edit that raced the replace.
                    if (original is not null && !File.GetAttributes(backup).HasFlag(FileAttributes.ReparsePoint))
                    {
                        var current = ReadBytes(token);
                        if (CanRestore(current, replacement))
                        {
                            File.Move(backup, _path, overwrite: true);
                            Verify(ReadBytes(token), original);
                        }
                    }
                    throw;
                }
                TryDelete(backup);
            }
            finally { TryDelete(staged); }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception error) when (Unavailable(error)) { }
        }
    }

    internal abstract class Portable<T> : Store where T : class
    {
        protected sealed record Entry(T Handle, string Id, string Name, long Size, bool IsFolder = false);
        protected abstract IEnumerable<Entry> Root(CancellationToken token);
        protected abstract void Download(T file, string destination, CancellationToken token);
        protected abstract void Upload(string source, string name, CancellationToken token);
        protected abstract void Delete(T file);

        private Entry? Find(string name, CancellationToken token)
        {
            var entry = Root(token).SingleOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            // Rollback and temporary cleanup may delete only positively identified files.
            if (entry is not null && (entry.IsFolder || entry.Size < 0 || string.IsNullOrEmpty(entry.Id)))
                throw new InvalidDataException();
            return entry;
        }

        private byte[] ReadFile(Entry entry, CancellationToken token)
        {
            if (entry.Size is <= 0 or > MaximumIndexBytes) throw new InvalidDataException();
            var temp = Directory.CreateTempSubdirectory();
            try
            {
                var path = Path.Combine(temp.FullName, FileName);
                Download(entry.Handle, path, token);
                var bytes = ReadBounded(path);
                if (bytes.Length != entry.Size) throw new InvalidDataException();
                return bytes;
            }
            finally { Cleanup(temp); }
        }

        protected override byte[]? ReadBytes(CancellationToken token) =>
            Find(FileName, token) is { } file ? ReadFile(file, token) : null;

        protected virtual void Install(T current, T staged, string candidate, string name, string backup,
            CancellationToken token)
        {
            Delete(current);
            Upload(candidate, name, token);
        }

        protected override void Replace(byte[]? original, byte[] replacement, CancellationToken token)
        {
            var temp = Directory.CreateTempSubdirectory();
            var backup = Path.Combine(temp.FullName, FileName);
            var candidate = Path.Combine(temp.FullName, "candidate");
            var stageName = $"{FileName}.{Guid.NewGuid():N}.part";
            Entry? staged = null;
            var keepBackup = false;
            try
            {
                CreateVerified(candidate, replacement);
                if (original is null)
                {
                    Verify(ReadBytes(token), null);
                    Upload(candidate, FileName, token);
                    Verify(ReadBytes(token), replacement);
                    return;
                }
                CreateVerified(backup, original);
                Upload(candidate, stageName, token);
                staged = Find(stageName, token) ?? throw new InvalidDataException();
                Verify(ReadFile(staged, token), replacement);
                var current = Find(FileName, token) ?? throw new InvalidDataException();
                Verify(ReadFile(current, token), original);
                token.ThrowIfCancellationRequested();
                Entry? installed = null;
                try
                {
                    Install(current.Handle, staged.Handle, candidate, current.Name, backup, token);
                    installed = Find(FileName, token) ?? throw new InvalidDataException();
                    Verify(ReadFile(installed, token), replacement);
                }
                catch
                {
                    keepBackup = true;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    Restore(current.Name, installed, backup, original, replacement, timeout.Token);
                    keepBackup = false;
                    throw;
                }
            }
            finally
            {
                // libmtp may have renamed the staged object to the final name.
                try
                {
                    if (staged is not null && Find(stageName, default) is { } leftover && leftover.Id == staged.Id)
                        Delete(leftover.Handle);
                }
                catch (Exception error) when (Unavailable(error)) { }
                if (!keepBackup) Cleanup(temp);
                else
                {
                    // If the reader disconnected, keep only the verified original for recovery.
                    try { File.Delete(candidate); }
                    catch (Exception error) when (Unavailable(error)) { }
                }
            }
        }

        private void Restore(string name, Entry? installed, string backup, byte[] original, byte[] replacement,
            CancellationToken token)
        {
            Verify(ReadBounded(backup), original);
            if (Find(FileName, token) is { } current)
            {
                if (installed is not null && installed.Id != current.Id) throw new InvalidDataException();
                if (current.Size > 0)
                {
                    var bytes = ReadFile(current, token);
                    if (bytes.AsSpan().SequenceEqual(original)) return;
                    if (!CanRestore(bytes, replacement)) throw new InvalidDataException();
                }
                Delete(current.Handle);
            }
            Upload(backup, name, token);
            Verify(ReadBytes(token), original);
        }

        private static void Cleanup(DirectoryInfo temp)
        {
            try { temp.Delete(recursive: true); }
            catch (Exception error) when (Unavailable(error)) { }
        }
    }
}
