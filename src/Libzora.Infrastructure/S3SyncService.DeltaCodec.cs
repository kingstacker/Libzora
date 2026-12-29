using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private const int CloudDeltaFormatVersion = 7;
    private const int CloudDeltaScopeLength = 64;
    private const int CloudDeltaDeviceIdLength = 32;
    private const int CloudDeltaCommitIdLength = 32;
    private const long MaxCloudDeltaDocumentBytes = MaxSnapshotBytes;
    private const long MaxCloudDeltaCompressedBytes = MaxSnapshotBytes;
    private const long MaxCloudDeltaPayloadBytes = MaxSnapshotBytes;
    private static readonly byte[] CloudDeltaEnvelopeTag = Encoding.ASCII.GetBytes("LZ7D");
    private static readonly JsonSerializerOptions CloudDeltaDocumentJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal byte[] EncodeCloudDelta(
        S3SyncSnapshot? previous,
        S3SyncSnapshot current,
        string encryptionKey,
        string scope,
        string previousId,
        string id)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrEmpty(encryptionKey))
            throw new ArgumentException("Cloud delta encryption requires a sync key.", nameof(encryptionKey));
        RequireCanonicalCloudDeltaHex(scope, CloudDeltaScopeLength, nameof(scope));
        RequireCanonicalCloudDeltaHex(id, CloudDeltaCommitIdLength, nameof(id));
        RequireCanonicalCloudDeltaHex(current.DeviceId, CloudDeltaDeviceIdLength, nameof(current.DeviceId));
        ValidateCloudDeltaSnapshot(current);
        var isDelta = previous is not null;
        byte[] baselineHash;
        long baselineTicks;
        if (isDelta)
        {
            RequireCanonicalCloudDeltaHex(
                previousId, CloudDeltaCommitIdLength, nameof(previousId));
            if (string.Equals(previousId, id, StringComparison.Ordinal))
                throw new ArgumentException("A delta commit must differ from its predecessor.", nameof(id));
            ValidateCloudDeltaSnapshot(previous!);
            if (!string.Equals(previous!.DeviceId, current.DeviceId, StringComparison.Ordinal))
                throw new InvalidDataException("A cloud delta cannot cross device snapshots.");
            baselineHash = Convert.FromHexString(CloudDeltaSnapshotContentHash(previous));
            baselineTicks = previous.CreatedAt.UtcTicks;
        }
        else
        {
            if (!string.Equals(previousId, string.Empty, StringComparison.Ordinal))
                throw new ArgumentException("A checkpoint must have an empty predecessor ID.", nameof(previousId));
            baselineHash = new byte[SHA256.HashSizeInBytes];
            baselineTicks = 0;
        }

        byte[]? compressed = null;
        byte[]? padded = null;
        byte[]? key = null;
        try
        {
            var document = BuildCloudDeltaDocument(previous, current);
            compressed = SerializeCloudDeltaDocument(document);
            var paddedLength = PaddedBlobPayloadLength(compressed.Length);
            if (paddedLength < 0 || paddedLength > int.MaxValue)
                throw new InvalidDataException("Cloud delta payload length is invalid.");
            if (paddedLength > MaxCloudDeltaPayloadBytes - 512)
                throw new InvalidDataException("Cloud delta segment exceeds the size limit.");
            padded = new byte[(int)paddedLength];
            BinaryPrimitives.WriteInt64LittleEndian(padded, compressed.Length);
            compressed.CopyTo(padded, sizeof(long));
            RandomNumberGenerator.Fill(padded.AsSpan(sizeof(long) + compressed.Length));

            var salt = RandomNumberGenerator.GetBytes(EncryptionSaltBytes);
            var nonce = RandomNumberGenerator.GetBytes(EncryptionNonceBytes);
            var associatedData = BuildCloudDeltaAssociatedData(
                isDelta ? 1 : 0,
                scope,
                current.DeviceId,
                previousId,
                id,
                baselineHash,
                baselineTicks,
                padded.Length,
                salt,
                nonce);
            if ((long)associatedData.Length + EncryptionTagBytes + padded.Length > MaxCloudDeltaPayloadBytes)
                throw new InvalidDataException("Cloud delta segment exceeds the size limit.");

            var tag = new byte[EncryptionTagBytes];
            var ciphertext = new byte[padded.Length];
            key = DeriveCloudDeltaKey(
                encryptionKey,
                salt,
                isDelta ? 1 : 0,
                scope,
                current.DeviceId,
                previousId,
                id,
                baselineHash,
                baselineTicks);
            try
            {
                using var aes = new AesGcm(key, EncryptionTagBytes);
                aes.Encrypt(nonce, padded, ciphertext, tag, associatedData);
            }
            catch (CryptographicException exception)
            {
                throw new InvalidDataException("Cloud delta encryption failed.", exception);
            }

            // Context is supplied by the authenticated manifest and local
            // predecessor. Authenticate it, but never send the baseline digest,
            // device, scope or source timestamps in the public framing.
            byte[] payload = [.. PaddedEncryptionMagic, .. CloudDeltaEnvelopeTag,
                .. salt, .. nonce, .. tag, .. ciphertext];
            EnsureCloudDeltaSize(payload.Length);
            return payload;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (padded is not null) CryptographicOperations.ZeroMemory(padded);
            if (compressed is not null) CryptographicOperations.ZeroMemory(compressed);
        }
    }

    internal S3SyncSnapshot DecodeCloudDelta(
        S3SyncSnapshot? previous,
        byte[] payload,
        string encryptionKey,
        string scope,
        string deviceId,
        string previousId,
        string id)
    {
        if (string.IsNullOrEmpty(encryptionKey))
            throw new InvalidDataException("Cloud delta payload requires a sync key.");
        if (payload is null || payload.Length < PaddedEncryptionMagic.Length + CloudDeltaEnvelopeTag.Length + 2)
            throw new InvalidDataException("Cloud delta payload is truncated.");
        EnsureCloudDeltaSize(payload.Length);
        RequireCanonicalCloudDeltaHex(scope, CloudDeltaScopeLength, nameof(scope), invalidData: true);
        RequireCanonicalCloudDeltaHex(deviceId, CloudDeltaDeviceIdLength, nameof(deviceId), invalidData: true);
        RequireCanonicalCloudDeltaHex(id, CloudDeltaCommitIdLength, nameof(id), invalidData: true);

        var prefix = PaddedEncryptionMagic.Length + CloudDeltaEnvelopeTag.Length;
        var headerLength = prefix + EncryptionSaltBytes + EncryptionNonceBytes;
        var ciphertextLength = payload.Length - headerLength - EncryptionTagBytes;
        if (ciphertextLength < PaddedBlobPayloadLength(1)
            || !payload.AsSpan().StartsWith(PaddedEncryptionMagic)
            || !payload.AsSpan(PaddedEncryptionMagic.Length, CloudDeltaEnvelopeTag.Length).SequenceEqual(CloudDeltaEnvelopeTag))
            throw new InvalidDataException("Invalid cloud delta framing.");
        var isDelta = previous is not null;
        if (isDelta)
        {
            RequireCanonicalCloudDeltaHex(previousId, CloudDeltaCommitIdLength, nameof(previousId), invalidData: true);
            if (previousId == id || previous!.DeviceId != deviceId)
                throw new InvalidDataException("Invalid cloud delta predecessor.");
            ValidateCloudDeltaSnapshot(previous);
        }
        else if (previousId != string.Empty) throw new InvalidDataException("Unexpected checkpoint predecessor.");
        var mode = isDelta ? 1 : 0;
        var baselineHash = previous is null ? new byte[SHA256.HashSizeInBytes]
            : Convert.FromHexString(CloudDeltaSnapshotContentHash(previous));
        var baselineTicks = previous?.CreatedAt.UtcTicks ?? 0;
        var salt = payload.AsSpan(prefix, EncryptionSaltBytes).ToArray();
        var nonce = payload.AsSpan(prefix + EncryptionSaltBytes, EncryptionNonceBytes).ToArray();
        var associatedData = BuildCloudDeltaAssociatedData(mode, scope, deviceId, previousId, id,
            baselineHash, baselineTicks, ciphertextLength, salt, nonce);
        var tag = payload.AsSpan(headerLength, EncryptionTagBytes);
        var ciphertext = payload.AsSpan(headerLength + EncryptionTagBytes);

        byte[]? key = null;
        var padded = new byte[ciphertextLength];
        byte[]? compressed = null;
        byte[]? documentBytes = null;
        try
        {
            key = DeriveCloudDeltaKey(
                encryptionKey,
                salt,
                mode,
                scope,
                deviceId,
                previousId,
                id,
                baselineHash,
                baselineTicks);
            try
            {
                using var aes = new AesGcm(key, EncryptionTagBytes);
                aes.Decrypt(nonce, ciphertext, tag, padded, associatedData);
            }
            catch (CryptographicException exception)
            {
                throw new InvalidDataException("Cloud delta key or ciphertext is invalid.", exception);
            }

            compressed = UnwrapCloudDeltaPadding(padded);
            documentBytes = DecompressCloudDeltaDocument(compressed);
            CloudDeltaDocument document;
            try
            {
                document = JsonSerializer.Deserialize<CloudDeltaDocument>(
                    documentBytes, CloudDeltaDocumentJsonOptions)
                    ?? throw new InvalidDataException("Cloud delta document is empty.");
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Cloud delta document is invalid.", exception);
            }
            catch (NotSupportedException exception)
            {
                throw new InvalidDataException("Cloud delta document is invalid.", exception);
            }
            var decoded = ApplyCloudDeltaDocument(previous, document, deviceId, isDelta);
            ValidateSnapshotCompatibility(decoded);
            ReaderReadingDataReset.Validate(decoded.ReadingDataReset);
            return decoded;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (padded is not null) CryptographicOperations.ZeroMemory(padded);
            if (compressed is not null) CryptographicOperations.ZeroMemory(compressed);
            if (documentBytes is not null) CryptographicOperations.ZeroMemory(documentBytes);
        }
    }

    internal static void EnsureCloudDeltaSize(long length, long limit = MaxCloudDeltaPayloadBytes)
    {
        if (length < 0 || length > limit)
            throw new InvalidDataException("Cloud delta segment exceeds the size limit.");
    }

    private static byte[] SerializeCloudDeltaDocument(CloudDeltaDocument document)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(document, CloudDeltaDocumentJsonOptions);
        try
        {
            EnsureCloudDeltaSize(json.Length, MaxCloudDeltaDocumentBytes);
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write(json);
            var compressed = output.ToArray();
            EnsureCloudDeltaSize(compressed.Length, MaxCloudDeltaCompressedBytes);
            return compressed;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    private static byte[] DecompressCloudDeltaDocument(byte[] compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var limited = new SnapshotReadLimitStream(gzip, MaxCloudDeltaDocumentBytes);
            using var output = new MemoryStream();
            limited.CopyTo(output);
            var json = output.ToArray();
            EnsureCloudDeltaSize(json.Length, MaxCloudDeltaDocumentBytes);
            return json;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException)
        {
            throw new InvalidDataException("Cloud delta compression stream is invalid.", exception);
        }
    }

    private static byte[] UnwrapCloudDeltaPadding(byte[] padded)
    {
        if (padded.Length < sizeof(long) + 1)
            throw new InvalidDataException("Cloud delta padded payload is truncated.");
        var compressedLength = BinaryPrimitives.ReadInt64LittleEndian(padded);
        if (compressedLength <= 0
            || compressedLength > MaxCloudDeltaCompressedBytes
            || compressedLength > padded.Length - sizeof(long)
            || PaddedBlobPayloadLength(compressedLength) != padded.Length)
            throw new InvalidDataException("Cloud delta padded payload length is invalid.");
        return padded.AsSpan(sizeof(long), (int)compressedLength).ToArray();
    }

    private static byte[] BuildCloudDeltaAssociatedData(
        int mode,
        string scope,
        string deviceId,
        string previousId,
        string id,
        ReadOnlySpan<byte> baselineHash,
        long baselineTicks,
        int ciphertextLength,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> nonce)
    {
        var length = checked(
            PaddedEncryptionMagic.Length
            + CloudDeltaEnvelopeTag.Length
            + 1
            + 1
            + CloudDeltaScopeLength
            + CloudDeltaDeviceIdLength
            + previousId.Length
            + CloudDeltaCommitIdLength
            + SHA256.HashSizeInBytes
            + sizeof(long)
            + sizeof(uint)
            + EncryptionSaltBytes
            + EncryptionNonceBytes);
        var result = new byte[length];
        var offset = 0;
        PaddedEncryptionMagic.CopyTo(result, offset);
        offset += PaddedEncryptionMagic.Length;
        CloudDeltaEnvelopeTag.CopyTo(result, offset);
        offset += CloudDeltaEnvelopeTag.Length;
        result[offset++] = checked((byte)mode);
        result[offset++] = checked((byte)previousId.Length);
        WriteCloudDeltaAscii(result.AsSpan(offset, CloudDeltaScopeLength), scope);
        offset += CloudDeltaScopeLength;
        WriteCloudDeltaAscii(result.AsSpan(offset, CloudDeltaDeviceIdLength), deviceId);
        offset += CloudDeltaDeviceIdLength;
        if (previousId.Length > 0)
        {
            WriteCloudDeltaAscii(result.AsSpan(offset, previousId.Length), previousId);
            offset += previousId.Length;
        }
        WriteCloudDeltaAscii(result.AsSpan(offset, CloudDeltaCommitIdLength), id);
        offset += CloudDeltaCommitIdLength;
        baselineHash.CopyTo(result.AsSpan(offset, SHA256.HashSizeInBytes));
        offset += SHA256.HashSizeInBytes;
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(offset, sizeof(long)), baselineTicks);
        offset += sizeof(long);
        BinaryPrimitives.WriteUInt32LittleEndian(
            result.AsSpan(offset, sizeof(uint)), checked((uint)ciphertextLength));
        offset += sizeof(uint);
        salt.CopyTo(result.AsSpan(offset, EncryptionSaltBytes));
        offset += EncryptionSaltBytes;
        nonce.CopyTo(result.AsSpan(offset, EncryptionNonceBytes));
        return result;
    }

    private static byte[] DeriveCloudDeltaKey(
        string passphrase,
        byte[] salt,
        int mode,
        string scope,
        string deviceId,
        string previousId,
        string id,
        ReadOnlySpan<byte> baselineHash,
        long baselineTicks)
    {
        var baseKey = DeriveEncryptionKey(passphrase, salt);
        var context = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"LIBZORA-CLOUD-DELTA7|{mode}|{scope}|{deviceId}|{previousId}|{id}|{baselineTicks}|{Convert.ToHexString(baselineHash)}"));
        try
        {
            return HMACSHA256.HashData(baseKey, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(baseKey);
            CryptographicOperations.ZeroMemory(context);
        }
    }

    private static string CloudDeltaSnapshotContentHash(S3SyncSnapshot snapshot)
    {
        var created = snapshot.CreatedAt;
        try
        {
            snapshot.CreatedAt = default;
            return Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions)));
        }
        finally
        {
            snapshot.CreatedAt = created;
        }
    }

    private static void RequireCanonicalCloudDeltaHex(
        string? value,
        int length,
        string name,
        bool invalidData = false)
    {
        if (IsCanonicalCloudDeltaHex(value, length)) return;
        if (invalidData)
            throw new InvalidDataException($"Cloud delta {name} is invalid.");
        throw new ArgumentException(
            $"Cloud delta {name} must be {length} lowercase hexadecimal characters.", name);
    }

    private static bool IsCanonicalCloudDeltaHex(string? value, int length)
    {
        if (value is null || value.Length != length) return false;
        foreach (var character in value)
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        return true;
    }

    private static void WriteCloudDeltaAscii(Span<byte> target, string value)
    {
        if (!IsCanonicalCloudDeltaHex(value, value.Length))
            throw new InvalidDataException("Cloud delta header text is invalid.");
        Encoding.ASCII.GetBytes(value, target);
    }
}
