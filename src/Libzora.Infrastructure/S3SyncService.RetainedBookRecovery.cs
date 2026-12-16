using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    // An authenticated, fixed-size naming salt per namespace. No device snapshot,
    // file index, book IDs, sync key, notes or progress. Independent first uploads
    // have independent names, never a last-writer-wins recovery singleton.
    private static byte[] RecoveryBinding(S3SyncSettings settings)
    {
        if (settings.Provider != SyncProvider.OfficialCloud || settings.AccountRegion != AccountRegion.International ||
            settings.AccountUserId == Guid.Empty || string.IsNullOrEmpty(settings.AccountServerUrl) ||
            string.IsNullOrWhiteSpace(settings.EncryptionKey))
            throw new InvalidDataException("Invalid official cloud recovery scope.");
        return SHA256.HashData(Encoding.UTF8.GetBytes(
            $"LIBZORA-BOOK-RECOVERY1|international|{settings.AccountServerUrl}|{settings.AccountUserId:N}|{settings.Prefix}"));
    }

    private static string RecoveryPrefix(S3SyncSettings settings) => $"{settings.Prefix}/recovery/v1/";
    private static string RecoveryPath(S3SyncSettings settings, string salt) =>
        RecoveryPrefix(settings) + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("LIBZORA-CUSTOM-OBJECTS3|" + salt))).ToLowerInvariant() + ".bin";

    private async Task PublishRecoveryAsync(ISyncObjectStore store, S3SyncSettings settings, string[] salts,
        CancellationToken token)
    {
        var binding = RecoveryBinding(settings);
        foreach (var salt in salts)
        {
            var path = RecoveryPath(settings, salt);
            if (await store.ExistsAsync(path, token)) continue;
            byte[] bytes = [.. binding, .. Convert.FromHexString(salt)];
            try
            {
                using var stream = new MemoryStream(ProtectPayloadForSync(bytes, settings.EncryptionKey), writable: false);
                await store.PutAsync(path, stream, "application/octet-stream", token);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    private async Task InitializeRetainedBookNamesAsync(ISyncObjectStore store, S3SyncSettings settings,
        S3SyncState state, CancellationToken token)
    {
        var binding = RecoveryBinding(settings);
        if (state.LastUploadedSnapshot?.BlobNamingSalts is { Length: > 0 } || state.PendingBlobNamingSalts is { Length: > 0 })
        {
            InitializeBlobNamingSession(settings, state, [], createIfMissing: false);
            return;
        }
        var prefix = RecoveryPrefix(settings);
        var keys = await store.ListKeysAsync(prefix, token);
        if (keys.Count == 0) throw new InvalidDataException(UiText.Get(
            "缺少单本下载所需的云端索引。未使用导出次数。"));
        if (keys.Count > MaximumBlobNamingSalts) throw new InvalidDataException("Too many recovery envelopes.");
        var salts = new List<string>();
        var size = EncryptionMagic.Length + EncryptionSaltBytes + EncryptionNonceBytes + EncryptionTagBytes + 64;
        foreach (var path in keys)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length != prefix.Length + 68 ||
                !path.EndsWith(".bin", StringComparison.Ordinal) || !IsSha256(path[prefix.Length..^4]))
                throw new InvalidDataException("Invalid recovery envelope name.");
            using var response = await store.OpenReadAsync(path, token);
            if (response.IsPartialResponse || response.ContentLength != size)
                throw new InvalidDataException("Invalid recovery envelope length.");
            var payload = new byte[size];
            await response.ResponseStream.ReadExactlyAsync(payload, token);
            var bytes = UnprotectPayloadWithCache(payload, settings.EncryptionKey);
            try
            {
                if (bytes.Length != 64 || !CryptographicOperations.FixedTimeEquals(binding, bytes.AsSpan(0, 32)))
                    throw new InvalidDataException("Recovery envelope scope mismatch.");
                var salt = Convert.ToHexString(bytes.AsSpan(32)).ToLowerInvariant();
                if (RecoveryPath(settings, salt) != path) throw new InvalidDataException("Recovery envelope name mismatch.");
                salts.Add(salt);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        // No persistence or library merge on a read-only restore.
        InitializeBlobNamingSession(settings, new S3SyncState { PendingBlobNamingSalts = salts.ToArray() }, [],
            createIfMissing: false);
    }
}
