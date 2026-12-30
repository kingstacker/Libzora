using Libzora.Core;
using Libzora.Platform.Common;
using Libzora.Platform.MacOS.Mtp;

namespace Libzora.Platform.MacOS;

public sealed partial class MtpKindleDeviceService : IKindleReadingBatch
{
    public Task<IReadOnlyDictionary<KindleBook, byte[]>> ReadReadingStatesAsync(KindleDevice device,
        IReadOnlyList<KindleBook> books, CancellationToken token)
    {
        if (device.Transport == KindleTransport.MassStorage)
            return KindleReadingStateFiles.ReadMountedBatchAsync(device, books, token);
        KindleReadingStateFiles.ResetPdfIds(books);
        if (device.Transport != KindleTransport.Mtp) throw new NotSupportedException();
        return WithSessionAsync(device, session => new MtpReadingState(session).ReadBatch(device, books, token), token);
    }

    public Task<byte[]?> ReadReadingStateAsync(KindleDevice device, KindleBook book,
        CancellationToken cancellationToken = default)
    {
        book.PdfSidecarId = null;
        if (device.Transport != KindleTransport.Mtp || KindleReadingStateFiles.BookPath(device, book) is not { } parts)
            return Task.FromResult<byte[]?>(null);
        return WithSessionAsync(device, session => new MtpReadingState(session).Read(parts, cancellationToken, book), cancellationToken);
    }

    public Task WriteReadingStateAsync(KindleDevice device, KindleBook book, byte[] expected, byte[] replacement,
        CancellationToken cancellationToken = default)
    {
        if (device.Transport != KindleTransport.Mtp || KindleReadingStateFiles.BookPath(device, book, forWrite: true) is not { } parts)
            throw new NotSupportedException();
        var pdfId = book.PdfSidecarId;
        (expected, replacement) = KindleReadingStateFiles.Snapshot(expected, replacement);
        return WithSessionAsync(device, session =>
        {
            new MtpReadingState(session).Write(_paths, device, parts, expected, replacement, cancellationToken, pdfId);
            return true;
        }, cancellationToken);
    }

    private sealed class MtpReadingState(MtpDeviceSession session) : KindleReadingStateFiles.Portable<MtpEntry>
    {
        protected override IEnumerable<Entry> Children(MtpEntry? folder, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return session.RefreshChildren(folder).Select(item =>
                new Entry(item, $"{item.StorageId}:{item.ItemId}", item.Name, item.IsFolder, item.Size));
        }

        protected override void Download(MtpEntry file, string destination, CancellationToken token) =>
            session.Download(file, destination, cancellationToken: token, maximumBytes: KindleReadingStateFiles.MaximumBytes);

        protected override void Upload(MtpEntry folder, string source, string name, CancellationToken token) =>
            session.UploadNew(folder, source, name, null, token);

        protected override void Delete(MtpEntry file) => session.Delete(file);

        protected override string Install(MtpEntry folder, MtpEntry current, MtpEntry staged, string candidate,
            string name, string verifiedBackup, CancellationToken token)
        {
            var installed = session.CommitStaged(folder, current, staged, candidate, name, token, verifiedBackup);
            return $"{installed.StorageId}:{installed.ItemId}";
        }
    }
}
