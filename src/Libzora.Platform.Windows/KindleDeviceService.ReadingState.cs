using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.Common;

namespace Libzora.Platform.Windows;

public sealed partial class KindleDeviceService : IKindleReadingBatch
{
    private static readonly SemaphoreSlim ReadingStateGate = new(1, 1);

    public Task<IReadOnlyDictionary<KindleBook, byte[]>> ReadReadingStatesAsync(KindleDevice device,
        IReadOnlyList<KindleBook> books, CancellationToken token)
    {
        if (device.Transport == KindleTransport.MassStorage)
            return KindleReadingStateFiles.ReadMountedBatchAsync(device, books, token);
        KindleReadingStateFiles.ResetPdfIds(books);
        if (device.Transport != KindleTransport.Wpd) throw new NotSupportedException();
        return WithReadingStateSessionAsync(device, store => store.ReadBatch(device, books, token), token);
    }

    public Task<bool> SaveReadingIndexAsync(KindleDevice device, IReadOnlyList<KindleReadingIndexUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        if (!device.Profile.SupportsRootIndex || updates.Count == 0) return Task.FromResult(false);
        if (device.Transport == KindleTransport.MassStorage)
            return KindleDeviceIndex.SaveMountedAsync(device, updates, cancellationToken);
        if (device.Transport != KindleTransport.Wpd) return Task.FromResult(false);
        return WithReadingStateSessionAsync(device, store => store.Index.SaveReading(device, updates, cancellationToken),
            cancellationToken);
    }

    private sealed class WpdIndex(WpdNativeSession session) : KindleDeviceIndex.Portable<WpdObjectInfo>
    {
        protected override IEnumerable<Entry> Root(CancellationToken token) =>
            session.EnumerateChildren(session.StorageObjectId, token, requireComplete: true).Select(item =>
                new Entry(item, item.ObjectId, item.FileName, item.Size, item.IsFolder));

        protected override void Download(WpdObjectInfo file, string destination, CancellationToken token) =>
            session.CopyObjectToLocal(file.ObjectId, destination, file.Size, token, maximumBytes: KindleDeviceIndex.MaximumIndexBytes);

        protected override void Upload(string source, string name, CancellationToken token)
        {
            // WPD can acknowledge deletion before the object disappears. Avoid an auto-renamed
            // duplicate, including when restoring the original after a failed installation.
            var deadline = Environment.TickCount64 + 10_000;
            while (Root(token).Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                if (Environment.TickCount64 >= deadline) throw new IOException();
                if (token.WaitHandle.WaitOne(150)) token.ThrowIfCancellationRequested();
            }
            session.UploadFileToParent(session.StorageObjectId, source, name, token);
        }

        protected override void Delete(WpdObjectInfo file) => session.DeleteObjectById(file.ObjectId);
    }

    public Task<byte[]?> ReadReadingStateAsync(KindleDevice device, KindleBook book,
        CancellationToken cancellationToken = default)
    {
        if (device.Transport == KindleTransport.MassStorage)
            return KindleReadingStateFiles.ReadMountedAsync(device, book, cancellationToken);
        book.PdfSidecarId = null;
        if (device.Transport != KindleTransport.Wpd || KindleReadingStateFiles.BookPath(device, book) is not { } parts)
            return Task.FromResult<byte[]?>(null);
        return WithReadingStateSessionAsync(device, store => store.Read(parts, cancellationToken, book), cancellationToken);
    }

    public Task WriteReadingStateAsync(KindleDevice device, KindleBook book, byte[] expected, byte[] replacement,
        CancellationToken cancellationToken = default)
    {
        if (_paths is null) throw new NotSupportedException(UiText.Get("当前运行环境没有可用的 Kindle 批注备份目录。"));
        if (device.Transport == KindleTransport.MassStorage)
            return KindleReadingStateFiles.WriteMountedAsync(_paths, device, book, expected, replacement, cancellationToken);
        if (device.Transport != KindleTransport.Wpd || KindleReadingStateFiles.BookPath(device, book, forWrite: true) is not { } parts)
            throw new NotSupportedException();
        var pdfId = book.PdfSidecarId;
        (expected, replacement) = KindleReadingStateFiles.Snapshot(expected, replacement);
        return WithReadingStateSessionAsync(device, store =>
        {
            store.Write(_paths, device, parts, expected, replacement, cancellationToken, pdfId);
            return true;
        }, cancellationToken);
    }

    private static async Task<T> WithReadingStateSessionAsync<T>(KindleDevice device,
        Func<WpdReadingState, T> action, CancellationToken token)
    {
        await ReadingStateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var session = new WpdNativeSession(device);
                return action(new WpdReadingState(session));
            }, token).ConfigureAwait(false);
        }
        finally { ReadingStateGate.Release(); }
    }

    private sealed class WpdReadingState(WpdNativeSession session) : KindleReadingStateFiles.Portable<WpdObjectInfo>
    {
        public WpdIndex Index => new(session);

        protected override IEnumerable<Entry> Children(WpdObjectInfo? folder, CancellationToken token) =>
            session.EnumerateChildren(folder?.ObjectId ?? session.StorageObjectId, token, requireComplete: true)
                .Select(item => new Entry(item, item.ObjectId, item.FileName, item.IsFolder, item.Size));

        protected override void Download(WpdObjectInfo file, string destination, CancellationToken token) =>
            session.CopyObjectToLocal(file.ObjectId, destination, file.Size, token, maximumBytes: KindleReadingStateFiles.MaximumBytes);

        protected override void Upload(WpdObjectInfo folder, string source, string name, CancellationToken token)
        {
            // WPD can silently auto-rename an upload while a deletion is pending.
            // Wait only for the final sidecar, never for the staged .part file.
            var extension = Path.GetExtension(name).ToLowerInvariant();
            if (extension is ".yjf" or ".azw3f" or ".mbs")
            {
                var deadline = Environment.TickCount64 + 10_000;
                while (Children(folder, token).Any(item => item.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                {
                    if (Environment.TickCount64 >= deadline) throw new IOException();
                    if (token.WaitHandle.WaitOne(150)) token.ThrowIfCancellationRequested();
                }
            }
            session.UploadFileToParent(folder.ObjectId, source, name, token);
        }

        protected override void Delete(WpdObjectInfo file) => session.DeleteObjectById(file.ObjectId);
    }
}
