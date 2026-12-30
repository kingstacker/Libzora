using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Authenticated VPS control plane plus ciphertext-only pinned Worker data plane.
/// Provider composition opts in; the transport uses environment-pinned endpoints and a live grant.</summary>
internal sealed partial class OfficialCloudWorkerUpload : IDisposable
{
    internal const int MinPartBytes = 8 * 1024 * 1024;
    internal const int MediumPartBytes = 16 * 1024 * 1024;
    internal const int PartBytes = 32 * 1024 * 1024;
    internal const long MaxObjectBytes = 1_000_000_000;
    internal const long FastLinkBytesPerSecond = 1_572_864; // 1.5 MiB/s
    internal const int ThroughputSampleMinBytes = 4 * 1024 * 1024;
    internal static readonly TimeSpan DefaultPartIdleTimeout = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan DefaultPartResponseTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan FastLinkWindow = TimeSpan.FromMinutes(5);
    // Stricter than per-account within one process; other processes/devices are bounded at the server.
    // SerialGate orders exclusive slow-link acquisitions so acquiring 2 WorkerSlots can never deadlock.
    private static readonly SemaphoreSlim SerialGate = new(1, 1);
    private static readonly SemaphoreSlim WorkerSlots = new(2, 2);
    private static long _lastFastUploadTicks = long.MinValue;
    private readonly AccountService _accounts;
    private readonly Uri _accountOrigin;
    private readonly Uri _workerRoute;
    private readonly HttpClient _worker;
    private readonly IOfficialCloudBackgroundUploader? _backgroundUploader;
    private readonly string _spool;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _partIdleTimeout;
    private readonly TimeSpan _partResponseTimeout;
    private readonly SemaphoreSlim _capabilityGate = new(1, 1);
    private sealed record Capability(AccountChangeScope Scope, long MaxBytes, DateTimeOffset ExpiresAt);
    private Capability? _capability;
    private readonly long? _syncGeneration;

    internal static bool IsValidPartBytes(int value) => value is MinPartBytes or MediumPartBytes or PartBytes;

    internal static int SelectPreferredPartBytes(long bytes) =>
        bytes <= MinPartBytes ? MinPartBytes : IsFastLinkRecent() ? PartBytes : MinPartBytes;

    internal void UseVerifiedCapability(AccountChangeScope scope, long maxBytes, DateTimeOffset expires)
    {
        if (scope.SessionGeneration is null || maxBytes is not (> 0 and <= MaxObjectBytes) || expires <= _clock.GetUtcNow())
            throw new SyncAuthExpiredException("Official cloud capability expired.");
        Volatile.Write(ref _capability, new(scope, maxBytes, expires));
    }

    internal OfficialCloudWorkerUpload(AccountService accounts, string appPrivateBackupExcludedCache,
        bool explicitEnable = false, bool sandbox = false, HttpMessageHandler? offlineWorker = null,
        OfficialCloudHttpPool? httpPool = null, long? syncGeneration = null,
        TimeSpan? partIdleTimeout = null, TimeSpan? partResponseTimeout = null,
        IOfficialCloudBackgroundUploader? backgroundUploader = null)
    {
        if (!explicitEnable) throw new InvalidOperationException("Official cloud uploads are disabled.");
        if (syncGeneration < 0) throw new InvalidOperationException("Invalid cloud generation.");
        _syncGeneration = syncGeneration;
        _accounts = accounts;
        _clock = accounts.Clock;
        _partIdleTimeout = partIdleTimeout ?? DefaultPartIdleTimeout;
        _partResponseTimeout = partResponseTimeout ?? DefaultPartResponseTimeout;
        _backgroundUploader = backgroundUploader;
        _spool = Path.Combine(Path.GetFullPath(appPrivateBackupExcludedCache), "official-cloud-uploads-v1");
        _accountOrigin = new(OfficialCloudEndpoints.Control(sandbox) + "/");
        _workerRoute = new("https://" + OfficialCloudEndpoints.Worker(sandbox) + "/v1/parts");
        _worker = offlineWorker is null ? (httpPool ?? OfficialCloudHttpPool.For(accounts)).Worker()
            : OfficialCloudHttpPool.Isolated(offlineWorker);
    }

    /// <summary>Resume the exact ciphertext staged by the engine, not a newly encrypted copy of the source.</summary>
    internal async Task CommitAsync(AccountChangeScope scope, Guid operationId, string key, bool createOnly, string? ifMatch,
        CancellationToken cancellationToken, Func<Guid, CancellationToken, Task>? beforeUpload = null, string? deltaCommit = null)
    {
        ValidateArguments(operationId, key, createOnly, ifMatch);
        using var lifetime = new ScopeWatch(_accounts, scope, cancellationToken);
        var token = lifetime.Token;
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, token);
        var directory = OperationDirectory(operationId);
        using var lease = OpenLease(directory);
        var manifest = await ReadManifestAsync(directory, scope, operationId, key, createOnly, ifMatch, token);
        CheckPartLease(manifest);
        // Payload lives in the app-private cache, outside backups; no supplied
        // file path, account ID, raw key, conditional ETag or ticket is persisted.
        try
        {
            using (var file = OpenCiphertext(directory))
            {
                var preferredPartBytes = SelectPreferredPartBytes(manifest.Bytes);
                var hashes = await HashCiphertextAsync(file, manifest.Bytes, preferredPartBytes, token);
                if (!CryptographicOperations.FixedTimeEquals(hashes.Digest, Convert.FromHexString(manifest.CipherSha256)))
                    throw new DamagedCiphertextException();

                var ready = await ReadCapabilityAsync(scope, token);
                if (manifest.Bytes > ready)
                    throw new SyncObjectTooLargeException("Official cloud ciphertext is larger than the server limit.", manifest.Bytes, ready);

                CloudWorkerStatus state;
                if (manifest.UploadId is { } uploadId)
                {
                    state = await StatusAsync(scope, uploadId, manifest.Bytes, token);
                    if (state.State == "pending" && state.CompletedParts!.Length == 0 && state.PartBytes > preferredPartBytes)
                    {
                        using var downgradeAbort = await ControlAsync(scope, HttpMethod.Post, "uploads/abort",
                            EncodeControl(new CloudWorkerId(state.UploadId), CloudWorkerJson.Default.CloudWorkerId), token);
                        if (downgradeAbort.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
                            throw new CloudUploadTerminatedException();
                    }
                }
                else
                {
                    // Persist the binding with the upload ID before references can
                    // reach the server, including when their acknowledgement is lost.
                    if (deltaCommit is not null)
                        manifest = manifest with { DeltaCommitFingerprint = CloudWorkerResume.CommitFingerprint(deltaCommit) };
                    state = await RecoverInitializationAsync(scope, directory, manifest, key, createOnly, ifMatch, preferredPartBytes, token);
                    manifest = manifest with { UploadId = state.UploadId };
                }
                // Snapshot references belong to the server upload row, not the client operation ID.
                // Register only while the upload is still pending and before publishing it.
                if (state.State == "pending" && beforeUpload is not null)
                    await beforeUpload(state.UploadId, token);
                if (state.State != "ready")
                {
                    var activePartBytes = state.PartBytes;
                    if (activePartBytes != preferredPartBytes)
                    {
                        hashes = await HashCiphertextAsync(file, manifest.Bytes, activePartBytes, token);
                        if (!CryptographicOperations.FixedTimeEquals(hashes.Digest, Convert.FromHexString(manifest.CipherSha256)))
                            throw new DamagedCiphertextException();
                    }
                    var missing = Enumerable.Range(1, state.PartCount).Except(state.CompletedParts!).ToArray();
                    if (state.State == "completing" && missing.Length > 0)
                        throw InvalidWire();
                    var partProgress = new long[state.PartCount];
                    foreach (var donePart in state.CompletedParts!)
                    {
                        var partOffset = checked((long)(donePart - 1) * activePartBytes);
                        partProgress[donePart - 1] = Math.Min(activePartBytes, manifest.Bytes - partOffset);
                    }
                    void ReportPartProgress(int partNumber, long partSent)
                    {
                        Volatile.Write(ref partProgress[partNumber - 1], partSent);
                        long totalSent = 0;
                        for (var i = 0; i < partProgress.Length; i++)
                            totalSent += Volatile.Read(ref partProgress[i]);
                        SyncByteProgressScope.Report(Math.Min(totalSent, manifest.Bytes), manifest.Bytes);
                    }
                    ReportPartProgress(1, Volatile.Read(ref partProgress[0]));
                    var remaining = missing.AsMemory();
                    var inlineFirstPart = state.PartCount == 1 ? state.FirstPart : null;
                    // On cold-start or slow links, send the lowest missing part sequentially first
                    // so slow networks commit full-bandwidth checkpoints instead of stalling two parts.
                    while (!remaining.IsEmpty && ShouldUseExclusiveSlot(manifest.Bytes, activePartBytes))
                    {
                        var next = remaining.Span[0];
                        await UploadPartAsync(scope, state.UploadId, directory, manifest.Bytes, activePartBytes, file,
                            next, hashes.Parts[next - 1], sent => ReportPartProgress(next, sent),
                            next == 1 ? inlineFirstPart : null, token);
                        remaining = remaining[1..];
                    }
                    if (!remaining.IsEmpty)
                    {
                        await Parallel.ForEachAsync(remaining.ToArray(), new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 2 },
                            (number, partToken) => UploadPartAsync(scope, state.UploadId, directory, manifest.Bytes, activePartBytes, file,
                                number, hashes.Parts[number - 1], sent => ReportPartProgress(number, sent),
                                number == 1 ? inlineFirstPart : null, partToken));
                    }

                    // Every missing part has an authenticated 204 receipt. The control
                    // plane still verifies completeness and the published strong ETag.
                    await CompleteAsync(scope, state.UploadId, manifest.Bytes, token);
                }
            }
            DiscardContents(directory);
        }
        catch (CloudPartLeaseException busy)
        {
            // This lease is upload-local, not an account quota. A new sync (even
            // after relaunch) must not issue another ticket or abort it too soon.
            var until = _clock.GetUtcNow() + busy.RetryAfter;
            await SaveManifestAsync(directory, manifest with { PartRetryAt = until }, token);
            throw;
        }
        catch (DamagedCiphertextException) when (createOnly && OfficialCloudQaObjectStore.IsImmutableBlob(key))
        {
            // Keep the lease across verification and retirement. Never interpret
            // a malformed server response or a local sharing error as corruption.
            var published = await AbortLockedAsync(scope, directory, manifest, key, createOnly, ifMatch, token);
            if (published is null) throw new CloudUploadTerminatedException();
        }
        catch (CloudObjectAlreadyExistsException) when (createOnly && OfficialCloudQaObjectStore.IsImmutableBlob(key))
        {
            // A concurrent creator published the same immutable content-addressed blob.
            // This must never authorize skipping a mutable snapshot overwrite.
            DiscardContents(directory);
        }
        catch (CloudUploadTerminatedException)
        {
            // A definite terminal state is not a resumable transport failure.
            // Discard only our locked local spool; the server retains physical debt.
            DiscardContents(directory);
            throw;
        }
    }

    private async ValueTask UploadPartAsync(AccountChangeScope scope, Guid uploadId, string directory, long bytes, int partBytes, FileStream file,
        int number, byte[] expectedPartHash, Action<long> onPartBytesSent, CloudWorkerGrant? inlineGrant, CancellationToken token)
    {
        var offset = checked((long)(number - 1) * partBytes);
        var count = (int)Math.Min(partBytes, bytes - offset);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(count);
        try
        {
            // Buffer only this exact ciphertext slice. Check it against the
            // original verified spool hash before requesting a short-lived ticket.
            await FillSliceAsync(file, buffer.AsMemory(0, count), offset, token);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer.AsSpan(0, count)), expectedPartHash))
                throw new DamagedCiphertextException();

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var slot = await AcquireWorkerSlotAsync(bytes, partBytes, token);
                    onPartBytesSent(0);
                    await TransferPartAsync(scope, uploadId, directory, number, offset, buffer, count, expectedPartHash, onPartBytesSent,
                        attempt == 0 ? inlineGrant : null, token);
                    return;
                }
                catch (CloudPartLeaseException busy) when (attempt < 2 && busy.RetryAfter <= TimeSpan.FromSeconds(5))
                {
                    await Task.Delay(busy.RetryAfter, _clock, token);
                }
                catch (TransientUploadException error) when (attempt < 2 && !token.IsCancellationRequested)
                {
                    if (error.RetryAfter is { } delay)
                    {
                        if (delay > MaxRecoveryWait) throw;
                        await Task.Delay(delay, _clock, token);
                    }
                    else MarkLinkSlow();
                }
                var progress = await StatusAsync(scope, uploadId, bytes, token);
                if (progress.CompletedParts!.Contains(number))
                {
                    onPartBytesSent(count);
                    return;
                }
                if (progress.State != "pending") throw InvalidWire();
                await Task.Delay(TimeSpan.FromMilliseconds(attempt == 0 ? 300 : 1500), token);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count));
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task TransferPartAsync(AccountChangeScope scope, Guid uploadId, string directory, int number, long offset, byte[] buffer, int count,
        byte[] expectedPartHash, Action<long> onPartBytesSent, CloudWorkerGrant? inlineGrant, CancellationToken token)
    {
        CloudWorkerGrant grant;
        if (inlineGrant is not null)
        {
            grant = inlineGrant;
        }
        else
        {
            using var ticketReply = await ControlAsync(scope, HttpMethod.Post, "uploads/part",
                EncodeControl(new CloudWorkerPartRequest(uploadId, number), CloudWorkerJson.Default.CloudWorkerPartRequest), token);
            RequireStatus(ticketReply, uploadingPart: true);
            if (ticketReply.StatusCode != HttpStatusCode.OK) throw InvalidWire();
            grant = await AccountService.ReadOfficialCloudUploadControlAsync(ticketReply, CloudWorkerJson.Default.CloudWorkerGrant, token);
        }
        var ticket = ValidateGrant(grant, number, offset, count);
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, token);

        var partShaHex = Convert.ToHexString(expectedPartHash).ToLowerInvariant();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_backgroundUploader is { } backgroundUploader)
        {
            var slicePath = Path.Combine(directory, $"part-{number:D3}-{Guid.NewGuid():N}.bin");
            try
            {
                await WriteCiphertextSliceAsync(slicePath, buffer, count, token);
                var uploadRequest = new OfficialCloudBackgroundUploadRequest(
                    _workerRoute, slicePath, count, ticket, partShaHex, _partIdleTimeout, _partResponseTimeout);
                var result = await backgroundUploader.UploadSliceAsync(uploadRequest, onPartBytesSent, token);
                using var synthetic = new HttpResponseMessage((HttpStatusCode)result.StatusCode);
                if (!string.IsNullOrEmpty(result.ErrorCode))
                    synthetic.Headers.TryAddWithoutValidation("X-Libzora-Error", result.ErrorCode);
                if (result.RetryAfter is { } retryAfter && retryAfter >= TimeSpan.Zero)
                    synthetic.Headers.RetryAfter = new(retryAfter);
                RequireStatus(synthetic, uploadingPart: true);
                if (synthetic.StatusCode != HttpStatusCode.NoContent) throw InvalidWire();
                RecordTransferThroughput(count, System.Diagnostics.Stopwatch.GetElapsedTime(started));
                return;
            }
            catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
            {
                MarkLinkSlow();
                throw TransportFailure(error, "worker");
            }
            finally
            {
                TryDeleteOwnFile(slicePath);
            }
        }

        // Reconstruct the only legal outbound headers; never forward arbitrary
        // VPS headers, redirect Location, account auth, cookies or regional metadata.
        using var partTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var idleWindow = _partIdleTimeout;
        var responseWindow = _partResponseTimeout;
        partTimeout.CancelAfter(idleWindow);
        void TouchIdle()
        {
            try { partTimeout.CancelAfter(idleWindow); }
            catch (ObjectDisposedException) { }
        }
        void EnterResponseWait()
        {
            try { partTimeout.CancelAfter(responseWindow); }
            catch (ObjectDisposedException) { }
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, _workerRoute)
        {
            Content = new ProgressByteSliceContent(buffer, count, onPartBytesSent, TouchIdle, EnterResponseWait)
        };
        request.Content.Headers.ContentLength = count;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Libzora-Upload-Ticket", ticket);
        // Digest of ciphertext only. R2 verifies it on creation; a new scoped ticket
        // can recover an exact immutable single-part write whose receipt was lost.
        request.Headers.Add("X-Libzora-Part-SHA256", partShaHex);
        try
        {
            using var response = await _worker.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, partTimeout.Token);
            RequireStatus(response, uploadingPart: true);
            if (response.StatusCode != HttpStatusCode.NoContent) throw InvalidWire();
            RecordTransferThroughput(count, System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
        catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            MarkLinkSlow();
            throw TransportFailure(error, "worker");
        }
    }

    private static async Task WriteCiphertextSliceAsync(string slicePath, byte[] buffer, int count, CancellationToken token)
    {
        TryDeleteOwnFile(slicePath);
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.CreateNew,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
        await using var stream = new FileStream(slicePath, options);
        await stream.WriteAsync(buffer.AsMemory(0, count), token);
        await stream.FlushAsync(token);
    }

    internal static bool IsFastLinkRecent()
    {
        var last = Volatile.Read(ref _lastFastUploadTicks);
        return last != long.MinValue && Environment.TickCount64 - last <= (long)FastLinkWindow.TotalMilliseconds;
    }

    internal static void ResetAdaptiveConcurrencyForTests() =>
        Volatile.Write(ref _lastFastUploadTicks, long.MinValue);

    private static bool ShouldUseExclusiveSlot(long fileBytes, int partBytes) =>
        fileBytes > partBytes && !IsFastLinkRecent();

    private static void MarkLinkSlow() =>
        Volatile.Write(ref _lastFastUploadTicks, long.MinValue);

    private static void RecordTransferThroughput(int bytes, TimeSpan elapsed)
    {
        if (bytes < ThroughputSampleMinBytes) return;
        var seconds = Math.Max(elapsed.TotalSeconds, 0.001);
        if (bytes / seconds >= FastLinkBytesPerSecond)
            Volatile.Write(ref _lastFastUploadTicks, Environment.TickCount64);
        else
            MarkLinkSlow();
    }

    private static async Task<WorkerSlotLease> AcquireWorkerSlotAsync(long fileBytes, int partBytes, CancellationToken token)
    {
        if (!ShouldUseExclusiveSlot(fileBytes, partBytes))
        {
            await WorkerSlots.WaitAsync(token);
            return new WorkerSlotLease(exclusive: false);
        }

        await SerialGate.WaitAsync(token);
        var holdsSerial = true;
        var acquiredSlots = 0;
        try
        {
            // Re-check after waiting: an earlier part may have confirmed a fast link.
            if (!ShouldUseExclusiveSlot(fileBytes, partBytes))
            {
                holdsSerial = false;
                SerialGate.Release();
                await WorkerSlots.WaitAsync(token);
                return new WorkerSlotLease(exclusive: false);
            }
            await WorkerSlots.WaitAsync(token);
            acquiredSlots = 1;
            await WorkerSlots.WaitAsync(token);
            acquiredSlots = 2;
            return new WorkerSlotLease(exclusive: true);
        }
        catch
        {
            if (acquiredSlots > 0) WorkerSlots.Release(acquiredSlots);
            if (holdsSerial) SerialGate.Release();
            throw;
        }
    }

    private readonly struct WorkerSlotLease(bool exclusive) : IDisposable
    {
        public void Dispose()
        {
            if (exclusive)
            {
                WorkerSlots.Release(2);
                SerialGate.Release();
            }
            else
            {
                WorkerSlots.Release();
            }
        }
    }

    private string ValidateGrant(CloudWorkerGrant grant, int number, long offset, int bytes)
    {
        if (grant.Url != _workerRoute.AbsoluteUri || grant.PartNumber != number || grant.Offset != offset || grant.Bytes != bytes
            || grant.ExpiresAt is not { } expires || expires <= _clock.GetUtcNow() || expires > _clock.GetUtcNow().AddMinutes(15)
            || grant.Headers is not { Count: 3 } headers
            || !headers.TryGetValue("Content-Length", out var contentLength) || contentLength != bytes.ToString(CultureInfo.InvariantCulture)
            || !headers.TryGetValue("Content-Type", out var contentType) || contentType != "application/octet-stream"
            || !headers.TryGetValue("X-Libzora-Upload-Ticket", out var ticket) || ticket is not { Length: > 0 and <= 4096 }
            || ticket.Any(ch => ch is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.')))
            throw InvalidWire();
        return ticket;
    }

    private sealed class ScopeWatch : IDisposable
    {
        private readonly AccountService _accounts;
        private readonly AccountChangeScope _scope;
        private readonly CancellationTokenSource _lifetime;

        internal ScopeWatch(AccountService accounts, AccountChangeScope scope, CancellationToken token)
        {
            _accounts = accounts;
            _scope = scope;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            accounts.StatusChanged += Changed;
        }

        internal CancellationToken Token => _lifetime.Token;

        private void Changed(object? sender, AccountStatus status)
        {
            if (status.SessionGeneration != _scope.SessionGeneration || status.Region != _scope.Region
                || status.User?.Id != _scope.AccountId || status.ServerUrl != _scope.ServerUrl || status.RequiresDataRestart)
                try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _accounts.StatusChanged -= Changed;
            _lifetime.Dispose();
        }
    }

    public void Dispose() => _worker.Dispose();

    private void CheckPartLease(CloudWorkerResume manifest)
    {
        if (manifest.PartRetryAt is not { } until) return;
        var remaining = until - _clock.GetUtcNow();
        if (remaining > TimeSpan.Zero) throw new CloudPartLeaseException(remaining);
    }

    private sealed class DamagedCiphertextException() : IOException("Official cloud ciphertext no longer matches its local checkpoint.");
    private static InvalidDataException InvalidWire() => new("Invalid official cloud upload response.");
    private static InvalidDataException InvalidPayload() => new("Official cloud ciphertext no longer matches its local checkpoint.");
    internal static bool IsTransientServiceError(IOException error) => error is TransientUploadException;
    private sealed class TransientUploadException(string message, TimeSpan? retryAfter = null) : IOException(message)
    {
        internal TimeSpan? RetryAfter { get; } = retryAfter;
    }
}

internal sealed class CloudPartLeaseException(TimeSpan retryAfter)
    : IOException(UiText.Get("官方云同步暂时繁忙，请在 {0} 秒后重试。", Math.Max(1, Math.Ceiling(retryAfter.TotalSeconds))))
{
    internal TimeSpan RetryAfter { get; } = retryAfter;
}

internal sealed class CloudUploadTerminatedException() : IOException("Official cloud upload checkpoint expired.");
internal sealed class CloudObjectAlreadyExistsException() : IOException("Official cloud object already exists or changed.");
