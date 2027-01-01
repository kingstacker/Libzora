using System.Security.Cryptography;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    // Experimental composition seam only; no registered provider or account data
    // migration. Use the same encrypted names, padding and cipher as normal v6 sync.
    internal Task<Guid> StageOfficialCloudBookAsync(OfficialCloudWorkerUpload transport, AccountChangeScope scope,
        S3SyncSettings settings, string sha256, Stream plaintext, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(settings.EncryptionKey) || !IsSha256(sha256) || !plaintext.CanSeek
            || !plaintext.CanRead || plaintext.Position != 0)
            throw new InvalidOperationException("Official cloud uploads require checked source content and a sync key.");
        var objectKey = BlobKey(settings, sha256);
        return transport.StageAsync(scope, objectKey, createOnly: true, ifMatch: null, async (path, ct) =>
        {
            // Hash the bytes that actually feed encryption, not a separate
            // read of a potentially edited source. Never persist or send it.
            using var checkedInput = new OfficialCloudBookInput(plaintext);
            await EncryptStreamToPathAsync(checkedInput, path, settings.EncryptionKey, ct);
            if (!checkedInput.FinishHash().Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Local book changed while being staged.");
        }, token);
    }

    internal Task<Guid> StageOfficialCloudSnapshotAsync(OfficialCloudWorkerUpload transport, AccountChangeScope scope,
        S3SyncSettings settings, S3SyncSnapshot snapshot, string? previousETag, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(settings.EncryptionKey))
            throw new InvalidOperationException("Official cloud uploads require a sync key.");
        return transport.StageAsync(scope, SnapshotKey(settings, snapshot.DeviceId), createOnly: previousETag is null, previousETag,
            async (path, ct) =>
            {
                var compressed = await CompressSnapshotAsync(snapshot, ct);
                try
                {
                    var payload = ProtectPayloadForSync(compressed, settings.EncryptionKey);
                    EnsureSnapshotSize(payload.Length);
                    await File.WriteAllBytesAsync(path, payload, ct);
                }
                finally { CryptographicOperations.ZeroMemory(compressed); }
            }, token);
    }

    private sealed class OfficialCloudBookInput(Stream input) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public override bool CanRead => true;
        // The encoder queries Length and Position but never seeks.
        public override bool CanSeek => input.CanSeek;
        public override bool CanWrite => false;
        public override long Length => input.Length;
        public override long Position { get => input.Position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = input.Read(buffer, offset, count);
            _hash.AppendData(buffer, offset, read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var read = await input.ReadAsync(buffer, token);
            _hash.AppendData(buffer.Span[..read]);
            return read;
        }

        internal string FinishHash() => Convert.ToHexString(_hash.GetHashAndReset());
        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
