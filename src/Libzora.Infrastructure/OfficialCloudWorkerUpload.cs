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
    internal const int PartBytes = 32 * 1024 * 1024;
    internal const long MaxObjectBytes = 1_000_000_000;
    // Stricter than per-account within one process; other processes/devices are bounded at the server.
    private static readonly SemaphoreSlim WorkerSlots = new(2, 2);
    private readonly AccountService _accounts;
    private readonly Uri _accountOrigin;
    private readonly Uri _workerRoute;
    private readonly HttpClient _worker;
    private readonly string _spool;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _capabilityGate = new(1, 1);
    private sealed record Capability(AccountChangeScope Scope, long MaxBytes, DateTimeOffset ExpiresAt);
    private Capability? _capability;
    private readonly long? _syncGeneration;

    internal void UseVerifiedCapability(AccountChangeScope scope, long maxBytes, DateTimeOffset expires)
    {
        if (scope.SessionGeneration is null || maxBytes is not (> 0 and <= MaxObjectBytes) || expires <= _clock.GetUtcNow())
            throw new SyncAuthExpiredException("Official cloud capability expired.");
        Volatile.Write(ref _capability, new(scope, maxBytes, expires));
    }

    internal OfficialCloudWorkerUpload(AccountService accounts, string appPrivateBackupExcludedCache,
        bool explicitEnable = false, bool sandbox = false, HttpMessageHandler? offlineWorker = null,
        OfficialCloudHttpPool? httpPool = null, long? syncGeneration = null)
    {
        if (!explicitEnable) throw new InvalidOperationException("Official cloud uploads are disabled.");
        if (syncGeneration < 0) throw new InvalidOperationException("Invalid cloud generation.");
        _syncGeneration = syncGeneration;
        _accounts = accounts;
        _clock = accounts.Clock;
        _spool = Path.Combine(Path.GetFullPath(appPrivateBackupExcludedCache), "official-cloud-uploads-v1");
        _accountOrigin = new(OfficialCloudEndpoints.Control(sandbox) + "/");
        _workerRoute = new("https://" + OfficialCloudEndpoints.Worker(sandbox) + "/v1/parts");
        _worker = offlineWorker is null ? (httpPool ?? OfficialCloudHttpPool.For(accounts)).Worker()
            : OfficialCloudHttpPool.Isolated(offlineWorker);
    }

    /// <summary>Resume the exact ciphertext staged by the engine, not a newly encrypted copy of the source.</summary>
    internal async Task CommitAsync(AccountChangeScope scope, Guid operationId, string key, bool createOnly, string? ifMatch,
        CancellationToken cancellationToken)
    {
        ValidateArguments(operationId, key, createOnly, ifMatch);
        using var lifetime = new ScopeWatch(_accounts, scope, cancellationToken);
        var token = lifetime.Token;
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, token);
        var directory = OperationDirectory(operationId);
        using var lease = OpenLease(directory);
        var manifest = await ReadManifestAsync(directory, scope, operationId, key, createOnly, ifMatch, token);
        // Payload lives in the app-private cache, outside backups; no supplied
        // file path, account ID, raw key, conditional ETag or ticket is persisted.
        try
        {
            using (var file = OpenCiphertext(directory))
            {
                var hashes = await HashCiphertextAsync(file, manifest.Bytes, token);
                if (!CryptographicOperations.FixedTimeEquals(hashes.Digest, Convert.FromHexString(manifest.CipherSha256)))
                    throw InvalidPayload();

                var ready = await ReadCapabilityAsync(scope, token);
                if (manifest.Bytes > ready)
                    throw new SyncObjectTooLargeException("Official cloud ciphertext is larger than the server limit.", manifest.Bytes, ready);

                CloudWorkerStatus state;
                if (manifest.UploadId is { } uploadId)
                    state = await StatusAsync(scope, uploadId, manifest.Bytes, token);
                else
                {
                    using var init = await ControlAsync(scope, HttpMethod.Post, "uploads/init",
                        EncodeControl(new CloudWorkerInit(operationId, key, manifest.Bytes, createOnly, ifMatch),
                            CloudWorkerJson.Default.CloudWorkerInit), token);
                    state = await ReadStatusAsync(init, manifest.Bytes, expectedId: null, token);
                    await SaveManifestAsync(directory, manifest with { UploadId = state.UploadId }, token);
                }
                if (state.State != "ready")
                {
                    var missing = Enumerable.Range(1, state.PartCount).Except(state.CompletedParts!).ToArray();
                    if (state.State == "completing" && missing.Length > 0)
                        throw InvalidWire();
                    var partProgress = new long[state.PartCount];
                    foreach (var donePart in state.CompletedParts!)
                    {
                        var partOffset = checked((long)(donePart - 1) * PartBytes);
                        partProgress[donePart - 1] = Math.Min(PartBytes, manifest.Bytes - partOffset);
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
                    await Parallel.ForEachAsync(missing, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 2 },
                        (number, partToken) => UploadPartAsync(scope, state.UploadId, manifest.Bytes, file,
                            number, hashes.Parts[number - 1], sent => ReportPartProgress(number, sent), partToken));

                    // Every missing part has an authenticated 204 receipt. The control
                    // plane still verifies completeness and the published strong ETag.
                    await CompleteAsync(scope, state.UploadId, manifest.Bytes, token);
                }
            }
            DiscardContents(directory);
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

    private async ValueTask UploadPartAsync(AccountChangeScope scope, Guid uploadId, long bytes, FileStream file,
        int number, byte[] expectedPartHash, Action<long> onPartBytesSent, CancellationToken token)
    {
        var offset = checked((long)(number - 1) * PartBytes);
        var count = (int)Math.Min(PartBytes, bytes - offset);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(count);
        try
        {
            // Buffer only this exact ciphertext slice. Check it against the
            // original verified spool hash before requesting a short-lived ticket.
            await FillSliceAsync(file, buffer.AsMemory(0, count), offset, token);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer.AsSpan(0, count)), expectedPartHash))
                throw InvalidPayload();

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await WorkerSlots.WaitAsync(token);
                    try
                    {
                        onPartBytesSent(0);
                        await TransferPartAsync(scope, uploadId, number, offset, buffer, count, expectedPartHash, onPartBytesSent, token);
                    }
                    finally { WorkerSlots.Release(); }
                    return;
                }
                catch (TransientUploadException) when (attempt == 0 && !token.IsCancellationRequested)
                {
                    var progress = await StatusAsync(scope, uploadId, bytes, token);
                    if (progress.CompletedParts!.Contains(number))
                    {
                        onPartBytesSent(count);
                        return;
                    }
                    if (progress.State != "pending") throw InvalidWire();
                    await Task.Delay(TimeSpan.FromMilliseconds(300), token);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count));
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task TransferPartAsync(AccountChangeScope scope, Guid uploadId, int number, long offset, byte[] buffer, int count,
        byte[] expectedPartHash, Action<long> onPartBytesSent, CancellationToken token)
    {
        using var ticketReply = await ControlAsync(scope, HttpMethod.Post, "uploads/part",
            EncodeControl(new CloudWorkerPartRequest(uploadId, number), CloudWorkerJson.Default.CloudWorkerPartRequest), token);
        RequireStatus(ticketReply);
        if (ticketReply.StatusCode != HttpStatusCode.OK) throw InvalidWire();
        var grant = await AccountService.ReadOfficialCloudUploadControlAsync(ticketReply, CloudWorkerJson.Default.CloudWorkerGrant, token);
        var ticket = ValidateGrant(grant, number, offset, count);
        await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _accountOrigin, token);

        // Reconstruct the only legal outbound headers; never forward arbitrary
        // VPS headers, redirect Location, account auth, cookies or regional metadata.
        using var request = new HttpRequestMessage(HttpMethod.Put, _workerRoute)
        {
            Content = new ProgressByteSliceContent(buffer, count, onPartBytesSent)
        };
        request.Content.Headers.ContentLength = count;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Libzora-Upload-Ticket", ticket);
        // Digest of ciphertext only. R2 verifies it on creation; a new scoped ticket
        // can recover an exact immutable single-part write whose receipt was lost.
        request.Headers.Add("X-Libzora-Part-SHA256", Convert.ToHexString(expectedPartHash).ToLowerInvariant());
        try
        {
            using var response = await _worker.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            RequireStatus(response);
            if (response.StatusCode != HttpStatusCode.NoContent) throw InvalidWire();
        }
        catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException && !token.IsCancellationRequested)
        { throw new TransientUploadException(); }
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

    private static InvalidDataException InvalidWire() => new("Invalid official cloud upload response.");
    private static InvalidDataException InvalidPayload() => new("Official cloud ciphertext no longer matches its local checkpoint.");
    private sealed class TransientUploadException() : IOException("Official cloud transport temporarily unavailable.");
}

internal sealed class CloudUploadTerminatedException() : IOException("Official cloud upload checkpoint expired.");
internal sealed class CloudObjectAlreadyExistsException() : IOException("Official cloud object already exists or changed.");
