using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudQaObjectStore :
    ISyncObjectStore, ISyncRevisionedCleanupStore, ISyncSnapshotReferencesStore, IOfficialCloudDeltaStore
{
    private volatile bool _safeReclamation;
    private int _deltaProtocol;
    private long _deltaCursor;
    private readonly object _deltaStatusGate = new();
    private readonly ConcurrentDictionary<string, string> _deltaCommits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _confirmedBlobKeys = new(StringComparer.Ordinal);
    private const int MaxDeltaChanges = 500;
    private const int MaxDeltaPageBytes = 8 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, (string[] References, bool Compatible)> _snapshotReferences = new(StringComparer.Ordinal);
    public bool SupportsRevisionedCleanup => _safeReclamation && _exportOnly is null;
    private readonly Uri _controlOrigin;
    private readonly bool _sandbox;
    private readonly bool _product;
    private readonly string _display;
    private const string ObjectNamespace = "regions/international/libzora/";
    private readonly AccountService _accounts;
    private readonly S3SyncSettings _settings;
    private readonly OfficialCloudQaBackoff _backoff;
    private readonly OfficialCloudWorkerUpload _upload;
    private readonly HttpClient _download;
    private readonly bool _hasOfflineDownload;
    private readonly ConcurrentDictionary<string, string> _observedVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteObject> _observedObjects = new(StringComparer.Ordinal);
    private IReadOnlyList<OfficialCloudPrefetchedSnapshot>? _prefetchedDeviceSnapshots;
    private readonly ConcurrentDictionary<string, PrefetchedRead> _prefetchedReads = new(StringComparer.Ordinal);
    private sealed record PrefetchedRead(Uri Url, RemoteObject Metadata, DateTimeOffset ExpiresAt);
    private AccountChangeScope? _scope;
    private long _productDeadline;
    private readonly SemaphoreSlim _productGate = new(1, 1);
    private readonly ConcurrentDictionary<string, (long Epoch, IReadOnlySet<string> Keys)> _completeBlobListings = new(StringComparer.Ordinal);
    private long _completeBlobListingEpoch;
    private readonly AccountChangeScope? _exportOnly;
    private readonly RetainedCloudExportLease? _exportLease;

    internal OfficialCloudQaObjectStore(AccountService accounts, S3SyncSettings settings, string cache,
        OfficialCloudQaBackoff backoff, HttpMessageHandler? downloadHandler = null, HttpMessageHandler? workerHandler = null,
        bool sandbox = true, bool product = false, AccountChangeScope? exportOnly = null,
        RetainedCloudExportLease? exportLease = null, OfficialCloudStorageStatus? verifiedCloud = null,
        OfficialCloudHttpPool? httpPool = null, IOfficialCloudBackgroundUploader? backgroundUploader = null)
    {
        if (exportLease is not null && exportOnly is null)
            throw new InvalidOperationException("Cloud export authorization is read-only.");
        if (exportOnly is not null && (!product || !(sandbox
                ? AccountServerEndpoints.IsFullBetaBuild : AccountServerEndpoints.IsProductionBuild)))
            throw new InvalidOperationException("Export requires the official cloud service.");
        _exportOnly = exportOnly;
        _exportLease = exportLease;
        _accounts = accounts;
        if (!product && !sandbox || product && (!accounts.OfficialCloudProductConfigured
                || accounts.OfficialCloudUsesSandbox != sandbox))
            throw new InvalidOperationException("Invalid official cloud environment.");
        _sandbox = sandbox;
        _product = product;
        _controlOrigin = new(OfficialCloudEndpoints.Control(sandbox) + "/");
        _display = product ? "Official cloud" : "Official cloud QA";
        _settings = settings;
        _safeReclamation = verifiedCloud?.SafeReclamationSupported == true;
        _backoff = backoff;
        AccountChangeScope? owner = null;
        long max = 0;
        DateTimeOffset end = default;
        if (verifiedCloud is not null)
        {
            if (product && verifiedCloud.SyncGeneration != settings.OfficialCloudGeneration)
                throw new InvalidOperationException(UiText.Get("云端同步已重置，请设置新密钥并重新确认同步。"));
            if (!product || exportOnly is not null || !verifiedCloud.SyncAvailable
                || !accounts.TryGetCloudTransportProof(verifiedCloud, out owner, out max, out end)
                || owner.AccountId != settings.AccountUserId || owner.Region != settings.AccountRegion
                || owner.ServerUrl != settings.AccountServerUrl || owner.ServerUrl != _controlOrigin.AbsoluteUri.TrimEnd('/')
                || end <= accounts.Clock.GetUtcNow())
                throw new SyncAuthExpiredException("Official cloud capability is not verified for this connection.");
        }
        var uploadCache = product && settings.OfficialCloudGeneration > 0
            ? Path.Combine(cache, "generation-" + settings.OfficialCloudGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture)) : cache;
        _upload = new(accounts, uploadCache, explicitEnable: true, sandbox: sandbox, offlineWorker: workerHandler,
            httpPool: httpPool, syncGeneration: product ? settings.OfficialCloudGeneration : null,
            backgroundUploader: workerHandler is null ? backgroundUploader : null);
        _hasOfflineDownload = downloadHandler is not null;
        _download = downloadHandler is null ? (httpPool ?? OfficialCloudHttpPool.For(accounts)).Download()
            : OfficialCloudHttpPool.Isolated(downloadHandler);
        if (owner is not null)
        {
            ApplyVerifiedDeltaStatus(verifiedCloud!, requireSyncAuthorization: true);
            _upload.UseVerifiedCapability(owner, max, end);
            _scope = owner;
            _productDeadline = end.UtcTicks;
            if (verifiedCloud is not null
                && accounts.TryGetCloudPrefetchedSnapshots(verifiedCloud, out var prefetched))
            {
                _prefetchedDeviceSnapshots = prefetched;
            }
        }
    }

    internal static AccountChangeScope ValidateAccount(AccountStatus status, S3SyncSettings settings,
        string? expectedServer = null, DateTimeOffset? now = null)
    {
        if (status.User is not { } user || user.Id == Guid.Empty || status.RequiresDataRestart
            || status.Region != AccountRegion.International || settings.AccountRegion != AccountRegion.International
            || status.ServerUrl != (expectedServer ?? OfficialCloudQaProviderFactory.SandboxEndpoint)
            || status.ExpiresAt is not { } expiration || expiration <= (now ?? DateTimeOffset.UtcNow)
            || settings.AccountUserId != Guid.Empty && (settings.AccountUserId != user.Id || settings.AccountServerUrl != status.ServerUrl))
            throw new SyncAuthExpiredException("Sign in to the same international official cloud account.");
        return new(user.Id, status.Region, status.ServerUrl, status.SessionGeneration);
    }

    private async Task<AccountChangeScope> ScopeAsync(CancellationToken token, bool mutation = false)
    {
        _backoff.ThrowIfLimited();
        if (_exportOnly is not null && mutation)
            throw new InvalidOperationException("Cloud export is read-only.");
        if (mutation && (!_settings.Enabled || !_settings.ProviderChosenByUser || _settings.AccountUserId == Guid.Empty
            || string.IsNullOrWhiteSpace(_settings.EncryptionKey)))
            throw new InvalidOperationException("Enable the official cloud connection explicitly before writing.");
        var now = _accounts.Clock.GetUtcNow();
        var status = await _accounts.GetStatusAsync(cancellationToken: token);
        var live = ValidateAccount(status, _settings,
            _controlOrigin.AbsoluteUri.TrimEnd('/'), now);
        var saved = Interlocked.CompareExchange(ref _scope, live, null);
        if (saved is not null && saved != live) throw new SyncAuthExpiredException("Official cloud session changed during sync.");
        if (_exportOnly is not null)
        {
            if (_exportOnly != live) throw new SyncAuthExpiredException("Export account changed.");
            if (Volatile.Read(ref _productDeadline) == 0)
            {
                var (window, storage) = await _accounts.ReadCloudExportWindowWithStatusAsync(live, token);
                if (_exportLease is not null && !window.RetentionOnly)
                    throw new SyncAuthExpiredException("Cloud export window changed.");
                var end = _exportLease is { } lease && lease.AccessUntil < window.EndsAt
                    ? lease.AccessUntil : window.EndsAt;
                ApplyVerifiedDeltaStatus(storage, requireSyncAuthorization: false);
                Volatile.Write(ref _productDeadline, end.UtcTicks);
            }
            if (Volatile.Read(ref _productDeadline) <= _accounts.Clock.GetUtcNow().UtcTicks)
                throw new SyncAuthExpiredException("Beta export expired.");
            return live;
        }
        if (_product && Volatile.Read(ref _productDeadline) <= now.UtcTicks)
        {
            await _productGate.WaitAsync(token);
            try
            {
                var deadline = Volatile.Read(ref _productDeadline);
                if (deadline != 0 && deadline <= _accounts.Clock.GetUtcNow().UtcTicks)
                    throw new SyncAuthExpiredException("Official cloud capability expired.");
                if (deadline == 0)
                {
                    // Runtime defense, scoped to this run; no UI DTO can seed it.
                    var storage = await _accounts.GetOfficialCloudStorageAsync(live, token);
                    if (storage.SyncGeneration != _settings.OfficialCloudGeneration)
                        throw new InvalidOperationException(UiText.Get("云端同步已重置，请设置新密钥并重新确认同步。"));
                    if (!storage.SyncAvailable || !_accounts.TryGetCloudTransportProof(storage, out var owner, out var max, out var expires)
                        || owner != live || expires <= _accounts.Clock.GetUtcNow())
                        throw new SyncQuotaExceededException("No active official cloud storage entitlement.");
                    ApplyVerifiedDeltaStatus(storage, requireSyncAuthorization: true);
                    _safeReclamation = storage.SafeReclamationSupported;
                    _upload.UseVerifiedCapability(live, max, expires);
                    Volatile.Write(ref _productDeadline, expires.UtcTicks);
                }
            }
            finally { _productGate.Release(); }
        }
        return live;
    }

    private async Task<HttpResponseMessage> FetchAsync(AccountChangeScope scope, HttpMethod method, string route,
        CancellationToken token) =>
        await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin, method, route, null, token,
            retentionExport: _exportOnly is not null, retainedExportId: _exportLease?.ExportId,
            syncGeneration: _product ? _settings.OfficialCloudGeneration : null);

    internal async Task VerifyReadyAsync(CancellationToken token)
    {
        if (_exportOnly is not null) throw new InvalidOperationException("Cloud export is read-only.");
        try { _ = await _upload.ReadCapabilityAsync(await ScopeAsync(token), token); }
        catch (SyncRateLimitedException error) { _backoff.Observe(error); throw; }
    }

    public Task TestWriteAsync(string prefix, CancellationToken token) => VerifyReadyAsync(token);

    public int DeltaProtocol
    {
        get
        {
            lock (_deltaStatusGate)
                return _deltaProtocol == 7 && _product && _safeReclamation ? 7 : 0;
        }
    }

    public long DeltaCursor
    {
        get
        {
            lock (_deltaStatusGate)
                return _deltaProtocol == 7 && _product && _safeReclamation ? _deltaCursor : 0;
        }
    }

    private readonly ConcurrentDictionary<string, byte> _missingHeads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _publishedTags = new(StringComparer.Ordinal);
    public string? SnapshotVersionTag(string key) => _publishedTags.GetValueOrDefault(key) ?? _observedVersions.GetValueOrDefault(key);

    public void SetDeltaCommit(string key, string commitId)
    {
        if (_exportOnly is not null) throw new InvalidOperationException("Cloud export is read-only.");
        if (VerifiedDeltaProtocol() != 7)
            throw new InvalidDataException("Official cloud delta protocol is not active.");
        ValidateSnapshotKey(key);
        if (!IsLowerHex32(commitId))
            throw new InvalidDataException("Invalid official cloud delta commit.");
        _deltaCommits[key] = commitId;
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken token) =>
        (await ListObjectsAsync(prefix, token)).Select(row => row.Key).ToArray();

    public async Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(string prefix, CancellationToken token)
    {
        ValidateKey(prefix, prefixMode: true);
        var scope = await ScopeAsync(token);
        if (string.Equals(prefix, ObjectNamespace + "devices/", StringComparison.Ordinal)
            && Interlocked.Exchange(ref _prefetchedDeviceSnapshots, null) is { } prefetched
            && TryConsumePrefetchedDeviceSnapshots(prefix, prefetched, out var prefetchedRows))
        {
            return prefetchedRows;
        }
        try
        {
            var rows = new List<SyncObjectMetadata>();
            string? cursor = null;
            for (var page = 0; page < 200; page++)
            {
                using var reply = await FetchAsync(scope, HttpMethod.Get, "objects?prefix=" + Uri.EscapeDataString(prefix)
                    + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), token);
                OfficialCloudWorkerUpload.RequireStatus(reply);
                if (reply.StatusCode != HttpStatusCode.OK) throw InvalidWire();
                var payload = await ReadListingAsync(reply, token);
                if (payload.Objects is not { Length: <= 500 } objects) throw InvalidWire();
                foreach (var item in objects)
                {
                    if (item is not { Key: { } key, ModifiedAt: { } modified }
                        || !key.StartsWith(prefix, StringComparison.Ordinal)
                        || cursor is not null && string.CompareOrdinal(key, cursor) <= 0)
                        throw InvalidWire();
                    ValidateKey(key);
                    var metadata = ValidateRemoteObject(item.Bytes, item.ETag);
                    ObserveVersion(key, metadata.ETag);
                    _observedObjects[key] = metadata;
                    rows.Add(new(key, modified, metadata.Bytes) { ETag = metadata.ETag, Protected = item.Protected });
                    cursor = key;
                }
                if (payload.NextCursor is null)
                {
                    if (prefix.StartsWith(ObjectNamespace + "objects/", StringComparison.Ordinal))
                    {
                        var epoch = Interlocked.Increment(ref _completeBlobListingEpoch);
                        _completeBlobListings[prefix] =
                            (epoch, rows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal));
                    }
                    return rows;
                }
                if (payload.NextCursor != cursor || objects.Length != 500) throw InvalidWire();
            }
            throw InvalidWire();
        }
        catch (SyncRateLimitedException error) { _backoff.Observe(error); throw; }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException or ArgumentException or InvalidDataException)
        { throw new SyncListingUnavailableException($"{_display} listing is incomplete.", new IOException("Invalid or unavailable listing.")); }
    }

    private bool TryConsumePrefetchedDeviceSnapshots(
        string prefix,
        IReadOnlyList<OfficialCloudPrefetchedSnapshot> prefetched,
        out List<SyncObjectMetadata> rows)
    {
        rows = new List<SyncObjectMetadata>(prefetched.Count);
        var stagedObjects = new List<(string Key, RemoteObject Metadata, Uri? ReadUrl)>(prefetched.Count);
        try
        {
            foreach (var item in prefetched)
            {
                if (!item.Key.StartsWith(prefix, StringComparison.Ordinal)) return false;
                ValidateKey(item.Key);
                var metadata = ValidateRemoteObject(item.Bytes, item.ETag);
                Uri? validatedReadUrl = null;
                if (!string.IsNullOrEmpty(item.ReadUrl))
                {
                    if (!Uri.TryCreate(item.ReadUrl, UriKind.Absolute, out var parsed)) return false;
                    validatedReadUrl = PinnedDownloadUri(parsed, _sandbox, _hasOfflineDownload);
                }
                stagedObjects.Add((item.Key, metadata, validatedReadUrl));
                rows.Add(new(item.Key, item.ModifiedAt, metadata.Bytes) { ETag = metadata.ETag });
            }
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            rows.Clear();
            return false;
        }

        var readDeadline = _accounts.Clock.GetUtcNow().AddSeconds(75);
        foreach (var (key, metadata, readUrl) in stagedObjects)
        {
            ObserveVersion(key, metadata.ETag);
            _observedObjects[key] = metadata;
            if (readUrl is not null)
                _prefetchedReads[key] = new(readUrl, metadata, readDeadline);
        }
        return true;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken token)
    {
        try { return await HeadAsync(await ScopeAsync(token), key, token) is not null; }
        catch (SyncRateLimitedException error) { _backoff.Observe(error); throw; }
    }

    private async Task<RemoteObject?> HeadAsync(AccountChangeScope scope, string key, CancellationToken token,
        bool refreshAfterOwnAbort = false, string? priorVersion = null, Guid? publishedUpload = null)
    {
        ValidateKey(key);
        using var reply = await FetchAsync(scope, HttpMethod.Head, ObjectRoute(key), token);
        if (reply.StatusCode == HttpStatusCode.NotFound)
        {
            if (IsSnapshotKey(key) && !refreshAfterOwnAbort) _missingHeads[key] = 0;
            if (refreshAfterOwnAbort && priorVersion is not null)
                throw new IOException("An official cloud object version changed. Refresh and retry sync.");
            return null;
        }
        OfficialCloudWorkerUpload.RequireStatus(reply);
        if (reply.StatusCode != HttpStatusCode.OK) throw InvalidWire();
        var info = Metadata(reply);
        if (reply.Content.Headers.ContentLength != info.Bytes) throw InvalidWire();
        if (refreshAfterOwnAbort)
        {
            // Accept only the original version or the exact old upload we proved
            // was published. A different writer's version needs a new merge run.
            if (info.ETag != priorVersion && (publishedUpload is not { } own || info.ETag != $"\"{own:N}\""))
                throw new IOException("An official cloud object version changed. Refresh and retry sync.");
            _observedVersions[key] = info.ETag;
            _observedObjects[key] = info;
        }
        else
        {
            ObserveVersion(key, info.ETag);
            _observedObjects[key] = info;
        }
        return info;
    }

    public async Task PutAsync(string key, Stream input, string contentType, CancellationToken token, string? knownSha256 = null)
    {
        ValidateKey(key);
        if (knownSha256 is not null || !input.CanRead || !input.CanSeek || input.Position != 0)
            throw new InvalidOperationException($"{_display} accepts only complete encrypted sync objects.");
        var scope = await ScopeAsync(token, mutation: true);
        var blob = IsImmutableBlob(key);
        // Reuse a strong ETag already observed during this store's listing
        // (uploads/init and uploads/complete still enforce If-Match atomically
        // on the server, avoiding a redundant HEAD RTT on every snapshot save).
        try
        {
            var listedMissing = blob
                && LatestCompleteBlobListing(key) is { } listed
                && !listed.Contains(key);
            // A head absent at preflight must stay create-only. Rechecking here
            // could adopt a concurrent writer's new ETag without reading its data.
            var remote = listedMissing || _missingHeads.ContainsKey(key)
                ? null
                : _observedObjects.TryGetValue(key, out var observed)
                    ? observed
                    : await HeadAsync(scope, key, token);
            if (blob && remote is not null)
            {
                _confirmedBlobKeys[key] = 0;
                return;
            }
            var checkpoint = await _upload.FindCheckpointInfoAsync(scope, key, remote is null, remote?.ETag, token);
            var operation = checkpoint?.OperationId;
            var deltaCommit = _deltaCommits.GetValueOrDefault(key);
            // Blob keys name immutable content. A newer snapshot shares a
            // device key even when its contents differ; never resume stale
            // snapshot ciphertext or advance a new baseline on an old upload.
            if (!blob && operation is { } old)
            {
                var published = await _upload.AbortAsync(scope, old, key, remote is null, remote?.ETag, token);
                // The old upload may have published after the first HEAD.
                // Re-read its strong version before staging the current snapshot;
                // only this reconciled mutable retry may replace the observation.
                remote = await HeadAsync(scope, key, token, refreshAfterOwnAbort: true, priorVersion: remote?.ETag,
                    publishedUpload: published);
                if (deltaCommit is not null && checkpoint?.DeltaCommitFingerprint == CloudWorkerResume.CommitFingerprint(deltaCommit))
                {
                    // The old upload may already own this ID, even if registration's
                    // response was lost. A published head needs a fresh merge pass.
                    if (published is not null)
                        throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
                    throw DeltaCommitConflict();
                }
                operation = null;
            }
            if (operation is null)
            {
                operation = await _upload.StageAsync(scope, key, remote is null, remote?.ETag, async (path, ct) =>
                {
                    if (input.Length > OfficialCloudWorkerUpload.MaxObjectBytes) throw new SyncObjectTooLargeException(
                        $"{_display} ciphertext exceeds the object limit.", input.Length, OfficialCloudWorkerUpload.MaxObjectBytes);
                    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
                    await input.CopyToAsync(file, ct);
                    await file.FlushAsync(ct);
                }, token);
            }
            Guid? registeredUpload = null;
            Func<Guid, CancellationToken, Task>? registerReferences = !blob && _safeReclamation
                ? async (uploadId, ct) =>
                {
                    await RegisterSnapshotReferencesAsync(scope, key, uploadId, deltaCommit, ct);
                    registeredUpload = uploadId;
                }
                : null;
            try { await _upload.CommitAsync(scope, operation.Value, key, remote is null, remote?.ETag, token, registerReferences, deltaCommit); }
            catch (CloudUploadTerminatedException)
            {
                if (registeredUpload is not null && deltaCommit is not null) throw DeltaCommitConflict();
                // Commit removed only the terminal spool. Re-stage this caller's current
                // ciphertext under a fresh operation; never loop on the old upload ID.
                var replacement = await _upload.StageAsync(scope, key, remote is null, remote?.ETag, async (path, ct) =>
                {
                    input.Position = 0;
                    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        128 * 1024, useAsync: true);
                    await input.CopyToAsync(file, ct);
                    await file.FlushAsync(ct);
                }, token);
                await _upload.CommitAsync(scope, replacement, key, remote is null, remote?.ETag, token, registerReferences, deltaCommit);
            }
            _observedVersions.TryRemove(key, out _);
            _observedObjects.TryRemove(key, out _);
            if (blob) _confirmedBlobKeys[key] = 0;
            else if (IsSnapshotKey(key))
            {
                _missingHeads.TryRemove(key, out _);
                _deltaCommits.TryRemove(key, out _);
                // The server upload UUID, not the client operation ID, is the
                // published ETag. Never infer it from a later, racing HEAD.
                if (registeredUpload is { } id) _publishedTags[key] = $"\"{id:N}\"";
                else _publishedTags.TryRemove(key, out _);
            }
        }
        catch (CloudPartLeaseException busy)
        {
            // Let the scheduler honor the delay without throttling unrelated
            // reads or writes through the account-wide quota backoff.
            throw new SyncRateLimitedException(busy.Message, busy.RetryAfter);
        }
        catch (SyncRateLimitedException error) { _backoff.Observe(error); throw; }
        catch (InvalidDataException) when (blob)
        {
            // The source was already verified before PutAsync. A malformed
            // reply must fail the sync, not be skipped as a bad local file.
            throw new IOException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
        }
    }

    public async Task DeleteAsync(string key, CancellationToken token)
    {
        var scope = await ScopeAsync(token, mutation: true);
        try
        {
            var known = await HeadAsync(scope, key, token);
            if (known is null) return;
            using var response = await _accounts.SendOfficialCloudUploadControlAsync(
                scope, _controlOrigin, HttpMethod.Delete, ObjectRoute(key), null, token, ifMatch: known.ETag,
                syncGeneration: _product ? _settings.OfficialCloudGeneration : null);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            {
                _observedVersions.TryRemove(key, out _);
                _observedObjects.TryRemove(key, out _);
                _confirmedBlobKeys.TryRemove(key, out _);
                _deltaCommits.TryRemove(key, out _);
                _completeBlobListings.Clear();
                return;
            }
            OfficialCloudWorkerUpload.RequireStatus(response);
            throw InvalidWire();
        }
        catch (SyncRateLimitedException error) { _backoff.Observe(error); throw; }
    }

    public void Dispose() { _upload.Dispose(); _download.Dispose(); }

    private void ObserveVersion(string key, string eTag)
    {
        // A delete/replace decision made using a previous listing cannot
        // authorize replacing a newer version discovered during HEAD.
        if (_observedVersions.GetOrAdd(key, eTag) != eTag)
            throw new IOException("An official cloud object version changed. Refresh and retry sync.");
    }

    private int VerifiedDeltaProtocol()
    {
        lock (_deltaStatusGate)
        {
            if (_deltaProtocol == 0) return 0;
            if (_deltaProtocol != 7 || !_product || !_safeReclamation)
                throw new InvalidDataException("Official cloud delta protocol is unavailable.");
            return 7;
        }
    }

    private void ApplyVerifiedDeltaStatus(OfficialCloudStorageStatus status, bool requireSyncAuthorization)
    {
        lock (_deltaStatusGate)
        {
            if (status.DeltaCursor < 0)
                throw new InvalidDataException("Invalid official cloud delta cursor.");
            if (status.DeltaProtocol != 7)
                throw new InvalidDataException(UiText.Get("官方云服务未提供同步协议 v7，已停止同步。"));
            if (!_product || !status.SafeReclamationSupported)
                throw new InvalidDataException("Official cloud delta requires a product account and safe reclamation.");
            if (status.SyncGeneration != _settings.OfficialCloudGeneration)
                throw new InvalidOperationException(UiText.Get("云端同步已重置，请设置新密钥并重新确认同步。"));
            if (requireSyncAuthorization && !status.SyncAvailable)
                throw new SyncQuotaExceededException("No active official cloud storage entitlement.");
            if (_deltaProtocol == 7 && status.DeltaCursor < _deltaCursor)
                throw new InvalidDataException("Official cloud delta cursor regressed.");
            _safeReclamation = true;
            if (_deltaProtocol == 7 && RestoreEpoch != status.RestoreEpoch) throw InvalidWire();
            RestoreEpoch = status.RestoreEpoch;
            _deltaCursor = status.DeltaCursor;
            _deltaProtocol = 7;
        }
    }

    private IReadOnlySet<string>? LatestCompleteBlobListing(string key)
    {
        (long Epoch, IReadOnlySet<string> Keys)? latest = null;
        foreach (var (prefix, listing) in _completeBlobListings)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)
                || latest is not null && listing.Epoch <= latest.Value.Epoch)
                continue;
            latest = listing;
        }
        return latest?.Keys;
    }

    private static void ValidateSnapshotKey(string key)
    {
        ValidateKey(key);
        const string prefix = ObjectNamespace + "devices/";
        const string suffix = "/snapshot.bin";
        if (!key.StartsWith(prefix, StringComparison.Ordinal) || !key.EndsWith(suffix, StringComparison.Ordinal)
            || key.Length <= prefix.Length + suffix.Length)
            throw new InvalidDataException("Official cloud snapshot key is outside the account scope.");
        var device = key[prefix.Length..^suffix.Length];
        if (device.Length > 128 || device.Contains('/'))
            throw new InvalidDataException("Official cloud snapshot key is outside the account scope.");
    }

    private static bool IsLowerHex32(string? value) =>
        value is { Length: 32 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsSnapshotKey(string key) =>
        key.StartsWith(ObjectNamespace + "devices/", StringComparison.Ordinal)
        && key.EndsWith("/snapshot.bin", StringComparison.Ordinal);

    private static string ObjectRoute(string key) => "object?key=" + Uri.EscapeDataString(key);

    private static void ValidateKey(string value, bool prefixMode = false)
    {
        if (value.Length > 480 || !value.StartsWith(ObjectNamespace, StringComparison.Ordinal)
            || value.Any(ch => ch is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '-' or '/'))
            || (prefixMode ? value.TrimEnd('/') : value).Split('/').Any(segment => segment is "" or "." or ".."))
            throw new InvalidDataException("Official cloud key is outside the international encrypted namespace.");
    }

    internal static bool IsImmutableBlob(string key)
    {
        if (!key.StartsWith(ObjectNamespace, StringComparison.Ordinal)) return false;
        var parts = key[ObjectNamespace.Length..].Split('/');
        return parts is ["objects", "encrypted", { Length: 64 } ns, { Length: 64 } digest]
            && ns.All(Uri.IsHexDigit) && digest.All(Uri.IsHexDigit);
    }

    private static InvalidDataException InvalidWire() => new("Invalid official cloud response.");
}
