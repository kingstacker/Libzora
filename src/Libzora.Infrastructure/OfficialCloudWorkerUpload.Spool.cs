using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudWorkerUpload
{
    private const string PayloadFile = "ciphertext.bin";
    private const string ManifestFile = "resume.json";
    private const string TemporaryManifest = "resume.tmp";
    private const string LeaseFile = "operation.lock";
    private static readonly TimeSpan LocalRetention = TimeSpan.FromDays(2);
    private static readonly UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // The engine owns the encryption function. Neither a cleartext staging API nor
    // a route accepting read/write credentials exists in the upload transport.
    internal async Task<Guid> StageAsync(AccountChangeScope scope, string key, bool createOnly, string? ifMatch,
        Func<string, CancellationToken, Task> encryptEnvelope, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        ValidateArguments(id, key, createOnly, ifMatch);
        using var lifetime = new ScopeWatch(_accounts, scope, cancellationToken);
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, lifetime.Token);
        var directory = OperationDirectory(id);
        try
        {
            CreatePrivateDirectory(_spool);
            PruneExpiredSpools();
            CreatePrivateDirectory(directory);
            using var lease = OpenLease(directory);
            await encryptEnvelope(Path.Combine(directory, PayloadFile), lifetime.Token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(directory, PayloadFile), PrivateFile);
            using var file = OpenCiphertext(directory);
            var hashes = await HashCiphertextAsync(file, file.Length, PartBytes, lifetime.Token);
            var entry = new CloudWorkerResume(1, id, Fingerprint(scope, key, createOnly, ifMatch),
                Convert.ToHexString(hashes.Digest), file.Length, _clock.GetUtcNow(), null);
            await SaveManifestAsync(directory, entry, lifetime.Token);
            return id;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            DiscardContents(directory);
            if (error is OperationCanceledException or SyncObjectTooLargeException or InvalidDataException) throw;
            throw new IOException("Could not stage official cloud ciphertext.");
        }
    }

    // Immutable encrypted blob names are HMAC-bound to their source hash.
    // A new encryption nonce must not prevent resuming that exact old envelope.
    internal async Task<Guid?> FindCheckpointAsync(AccountChangeScope scope, string key, bool createOnly, string? ifMatch, CancellationToken token) =>
        (await FindCheckpointInfoAsync(scope, key, createOnly, ifMatch, token))?.OperationId;

    internal async Task<CloudWorkerResume?> FindCheckpointInfoAsync(AccountChangeScope scope, string key, bool createOnly, string? ifMatch, CancellationToken token)
    {
        if (!Directory.Exists(_spool)) return null;
        RejectLink(_spool);
        foreach (var directory in Directory.EnumerateDirectories(_spool)
            .Where(candidate => File.Exists(Path.Combine(candidate, ManifestFile))))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id)
                || !File.Exists(Path.Combine(directory, ManifestFile))) continue;
            // An operation being staged has no published manifest yet. Do not
            // briefly steal its lease between directory creation and OpenLease.
            try
            {
                using var lease = OpenLease(directory);
                return await ReadManifestAsync(directory, scope, id, key, createOnly, ifMatch, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException) { }
        }
        return null;
    }

    internal async Task<Guid?> AbortAsync(AccountChangeScope scope, Guid id, string key, bool createOnly, string? ifMatch,
        CancellationToken token)
    {
        ValidateArguments(id, key, createOnly, ifMatch);
        using var lifetime = new ScopeWatch(_accounts, scope, token);
        token = lifetime.Token;
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, token);
        var directory = OperationDirectory(id);
        using var lease = OpenLease(directory);
        var state = await ReadManifestAsync(directory, scope, id, key, createOnly, ifMatch, token);
        CheckPartLease(state);
        return await AbortLockedAsync(scope, directory, state, key, createOnly, ifMatch, token);
    }

    private async Task<Guid?> AbortLockedAsync(AccountChangeScope scope, string directory, CloudWorkerResume state,
        string key, bool createOnly, string? ifMatch, CancellationToken token)
    {
        if (state.UploadId is null)
        {
            // Init may already have reserved the mutable key even if its response
            // or the local ID publication was lost. Recover the same operation;
            // an unverified response must never discard the only recovery handle.
            try
            {
                var recovered = await RecoverInitializationAsync(scope, directory, state, key, createOnly, ifMatch, null, token);
                state = state with { UploadId = recovered.UploadId };
                if (recovered.State == "ready")
                {
                    DiscardContents(directory);
                    return recovered.UploadId;
                }
            }
            catch (CloudUploadTerminatedException)
            {
                DiscardContents(directory);
                return null;
            }
        }
        if (state.UploadId is { } uploadId)
        {
            // A frozen completion can keep rejecting abort after its deadline.
            // Verify the account-bound terminal state before discarding only our
            // local checkpoint; the server retains the object and cleanup debt.
            Guid? published = null;
            var terminal = false;
            try
            {
                var status = await StatusAsync(scope, uploadId, state.Bytes, token, useServerTime: true);
                // A damaged immutable payload is no reason to interrupt a live
                // publication. Reconcile again later without staging a rival.
                if (status.State == "completing" && createOnly && OfficialCloudQaObjectStore.IsImmutableBlob(key))
                    throw new IOException(UiText.Get("云端对象正在处理，请稍后重试。"));
                terminal = status.State == "ready";
                if (terminal) published = uploadId;
            }
            catch (CloudUploadTerminatedException) { terminal = true; }
            if (terminal)
            {
                DiscardContents(directory);
                return published;
            }
            using var response = await ControlAsync(scope, HttpMethod.Post, "uploads/abort",
                EncodeControl(new CloudWorkerId(uploadId), CloudWorkerJson.Default.CloudWorkerId), token);
            var code = response.Headers.TryGetValues("X-Libzora-Error", out var errors) ? errors.FirstOrDefault() : null;
            if (response.StatusCode is not System.Net.HttpStatusCode.NotFound
                && !(response.StatusCode == System.Net.HttpStatusCode.Conflict && code == "cloud_upload_completed"))
            {
                RequireStatus(response);
                if (response.StatusCode != System.Net.HttpStatusCode.NoContent) throw InvalidWire();
            }
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict && code == "cloud_upload_completed")
            {
                DiscardContents(directory);
                return uploadId;
            }
        }
        DiscardContents(directory);
        return null;
    }

    private async Task<CloudWorkerStatus> RecoverInitializationAsync(AccountChangeScope scope, string directory,
        CloudWorkerResume manifest, string key, bool createOnly, string? ifMatch, int? preferredPartBytes, CancellationToken token)
    {
        bool? includeFirstPart = preferredPartBytes is > 0 && manifest.Bytes <= preferredPartBytes ? true : null;
        var request = new CloudWorkerInit(manifest.OperationId, key, manifest.Bytes, createOnly, ifMatch, preferredPartBytes, includeFirstPart);
        var remainingWait = MaxRecoveryWait;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var init = await ControlAsync(scope, HttpMethod.Post, "uploads/init",
                    EncodeControl(request, CloudWorkerJson.Default.CloudWorkerInit), token);
                var status = await ReadStatusAsync(init, manifest.Bytes, expectedId: null, token);
                await SaveManifestAsync(directory, manifest with { UploadId = status.UploadId }, token);
                return status;
            }
            catch (MultipartRecoveryPendingException error) when (attempt < 5)
            {
                // Cover the server's 45s observation window without creating a
                // second operation. Only a verified terminal view permits that.
                var wait = RecoveryWait(error.RetryAfter, attempt);
                if (wait > remainingWait) throw;
                await Task.Delay(wait, _clock, token);
                remainingWait -= wait;
            }
        }
    }

    private string OperationDirectory(Guid id) => Path.Combine(_spool, id.ToString("N"));

    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, PrivateDirectory);
        RejectLink(directory);
    }

    private static FileStream OpenLease(string directory)
    {
        try
        {
            RejectLink(Path.GetDirectoryName(directory)!);
            RejectLink(directory);
            var path = Path.Combine(directory, LeaseFile);
            if (File.Exists(path)) RejectLink(path);
            var options = new FileStreamOptions { Access = FileAccess.ReadWrite, Mode = FileMode.OpenOrCreate, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            return new(path, options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new IOException("Official cloud checkpoint is missing or in use."); }
    }

    private static FileStream OpenCiphertext(string directory)
    {
        try
        {
            var path = Path.Combine(directory, PayloadFile);
            RejectLink(path);
            return new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, useAsync: true);
        }
        catch (FileNotFoundException) { throw new DamagedCiphertextException(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new IOException("Could not read official cloud ciphertext."); }
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw InvalidPayload();
    }

    private async Task<CloudWorkerResume> ReadManifestAsync(string directory, AccountChangeScope scope, Guid id,
        string key, bool createOnly, string? ifMatch, CancellationToken token)
    {
        try
        {
            var path = Path.Combine(directory, ManifestFile);
            RejectLink(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (file.Length > 4096) throw InvalidPayload();
            var entry = await JsonSerializer.DeserializeAsync(file, CloudWorkerJson.Default.CloudWorkerResume, token);
            var now = _clock.GetUtcNow();
            if (entry is not { Version: 1, BoundOperation.Length: 64, CipherSha256.Length: 64, Bytes: > 0 and <= MaxObjectBytes }
                || entry.OperationId != id || entry.BoundOperation != Fingerprint(scope, key, createOnly, ifMatch)
                || entry.CipherSha256.Any(ch => !Uri.IsHexDigit(ch)) || entry.UploadId == Guid.Empty
                || entry.CreatedAt <= now - LocalRetention || entry.CreatedAt > now + TimeSpan.FromMinutes(5))
                throw InvalidPayload();
            return entry;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { throw InvalidPayload(); }
    }

    private static async Task SaveManifestAsync(string directory, CloudWorkerResume record, CancellationToken token)
    {
        try
        {
            var path = Path.Combine(directory, TemporaryManifest);
            TryDeleteOwnFile(path);
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            using (var temporary = new FileStream(path, options))
            {
                await JsonSerializer.SerializeAsync(temporary, record, CloudWorkerJson.Default.CloudWorkerResume, token);
                temporary.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(path, Path.Combine(directory, ManifestFile), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new IOException("Could not persist official cloud checkpoint."); }
    }

    private static string Fingerprint(AccountChangeScope scope, string objectKey, bool createOnly, string? ifMatch) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"libzora-official-cloud-upload-v1\n{scope.AccountId:N}\n{(int)scope.Region}\n{scope.ServerUrl.TrimEnd('/')}\n{objectKey}\n{createOnly}\n{ifMatch}")));

    private sealed record CipherHashes(byte[] Digest, List<byte[]> Parts);

    private static async Task<CipherHashes> HashCiphertextAsync(FileStream file, long expectedBytes, int partBytes, CancellationToken token)
    {
        if (expectedBytes > MaxObjectBytes) throw new SyncObjectTooLargeException("Official cloud ciphertext exceeds the upload limit.", expectedBytes, MaxObjectBytes);
        if (expectedBytes < 48 || !IsValidPartBytes(partBytes)) throw InvalidPayload();
        if (file.Length != expectedBytes) throw new DamagedCiphertextException();
        var header = new byte[13];
        await FillSliceAsync(file, header, 0, token);
        if (!header.AsSpan().SequenceEqual("LIBZORA-SYNC1"u8) && !header.AsSpan().SequenceEqual("LIBZORA-SYNC3"u8))
            throw new DamagedCiphertextException();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var parts = new List<byte[]>();
        var scratch = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            var offset = 0L;
            while (offset < expectedBytes)
            {
                var size = (int)Math.Min(scratch.Length, Math.Min(expectedBytes - offset, partBytes - offset % partBytes));
                await FillSliceAsync(file, scratch.AsMemory(0, size), offset, token);
                hash.AppendData(scratch, 0, size);
                part.AppendData(scratch, 0, size);
                offset += size;
                if (offset % partBytes == 0 || offset == expectedBytes) parts.Add(part.GetHashAndReset());
            }
            return new(hash.GetHashAndReset(), parts);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }

    private static async Task FillSliceAsync(FileStream file, Memory<byte> content, long offset, CancellationToken token)
    {
        try
        {
            while (!content.IsEmpty)
            {
                var read = await RandomAccess.ReadAsync(file.SafeFileHandle, content, offset, token);
                if (read == 0) throw new DamagedCiphertextException();
                offset += read;
                content = content[read..];
            }
        }
        catch (IOException error) when (error is not DamagedCiphertextException)
        { throw new IOException("Could not read official cloud ciphertext."); }
    }

    private void PruneExpiredSpools()
    {
        var cutoff = (_clock.GetUtcNow() - LocalRetention).UtcDateTime;
        foreach (var directory in Directory.EnumerateDirectories(_spool))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
                RejectLink(directory);
                if (Directory.GetLastWriteTimeUtc(directory) >= cutoff) continue;
                // Never remove another active instance's verified payload.
                using (OpenLease(directory)) DiscardContents(directory);
                TryDeleteOwnFile(Path.Combine(directory, LeaseFile));
                Directory.Delete(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    }

    private static void DiscardContents(string directory)
    {
        try { RejectLink(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
        TryDeleteOwnFile(Path.Combine(directory, ManifestFile));
        TryDeleteOwnFile(Path.Combine(directory, TemporaryManifest));
        TryDeleteOwnFile(Path.Combine(directory, PayloadFile));
    }

    private static void TryDeleteOwnFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed record CloudWorkerResume(int Version, Guid OperationId, string BoundOperation, string CipherSha256,
    long Bytes, DateTimeOffset CreatedAt, Guid? UploadId, string? DeltaCommitFingerprint = null, DateTimeOffset? PartRetryAt = null)
{
    internal static string CommitFingerprint(string commit) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(commit)));
}
