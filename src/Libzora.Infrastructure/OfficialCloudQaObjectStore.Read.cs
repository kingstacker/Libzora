using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudQaObjectStore
{
    public async Task<CloudDeltaPage> ReadDeltaChangesAsync(long after, CancellationToken token)
    {
        if (_exportOnly is not null) throw new InvalidOperationException("Cloud export is read-only.");
        if (after < 0) throw new ArgumentOutOfRangeException(nameof(after));
        var scope = await ScopeAsync(token);
        if (VerifiedDeltaProtocol() != 7)
            throw new InvalidDataException("Official cloud delta protocol is not active.");
        var authorizedCursor = DeltaCursor;
        if (after > authorizedCursor)
            throw new InvalidDataException("Official cloud delta cursor regressed.");
        try
        {
            using var reply = await FetchAsync(scope, HttpMethod.Get,
                "delta/changes?after=" + after.ToString(CultureInfo.InvariantCulture), token);
            OfficialCloudWorkerUpload.RequireStatus(reply);
            if (reply.StatusCode != HttpStatusCode.OK) throw InvalidWire();
            var page = await ReadDeltaChangesPageAsync(reply, after, token);
            if (page.Cursor < authorizedCursor && (page.ResetRequired || page.Changes.Length != MaxDeltaChanges)) throw InvalidWire();
            return page;
        }
        catch (SyncRateLimitedException error) { _backoff.Observe(error); throw; }
    }

    private static async Task<CloudDeltaPage> ReadDeltaChangesPageAsync(HttpResponseMessage reply, long after, CancellationToken token)
    {
        if (reply.Content is not { } content || content.Headers.ContentLength is > MaxDeltaPageBytes)
            throw InvalidWire();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        CloudDeltaPageWire wire;
        try
        {
            await content.LoadIntoBufferAsync(MaxDeltaPageBytes).WaitAsync(deadline.Token);
            await using var stream = await content.ReadAsStreamAsync(deadline.Token);
            wire = await JsonSerializer.DeserializeAsync(stream, OfficialCloudQaReadJson.Default.CloudDeltaPageWire, deadline.Token)
                ?? throw InvalidWire();
        }
        catch (Exception error) when (error is JsonException or NotSupportedException
            or IOException or InvalidDataException or HttpRequestException)
        {
            throw InvalidWire();
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Official cloud delta feed timed out.", ex);
        }
        return ValidateDeltaPage(wire, after);
    }

    private static CloudDeltaPage ValidateDeltaPage(CloudDeltaPageWire wire, long after)
    {
        if (wire is not { Cursor: >= 0, ResetRequired: not null, Changes: { } changes }
            || changes.Length > MaxDeltaChanges)
            throw InvalidWire();
        var cursor = wire.Cursor.Value;
        if (cursor < after) throw InvalidWire();
        if (wire.ResetRequired.Value)
        {
            if (changes.Length != 0) throw InvalidWire();
            return new CloudDeltaPage(cursor, true, []);
        }
        if (cursor - after > MaxDeltaChanges || (long)changes.Length != cursor - after)
            throw InvalidWire();
        var result = new CloudDeltaChange[changes.Length];
        var expected = after;
        for (var index = 0; index < changes.Length; index++)
        {
            var change = changes[index];
            if (change is not { Sequence: >= 0, Key: not null, Deleted: not null }
                || change.Sequence.Value != ++expected)
                throw InvalidWire();
            if (change.Deleted.Value) ValidateKey(change.Key);
            else ValidateSnapshotKey(change.Key);
            if (change.Deleted.Value)
            {
                if (change.CommitId is not null) throw InvalidWire();
                result[index] = new(change.Sequence.Value, change.Key, true, null);
            }
            else
            {
                if (!IsLowerHex32(change.CommitId)) throw InvalidWire();
                result[index] = new(change.Sequence.Value, change.Key, false, change.CommitId);
            }
        }
        if (expected != cursor) throw InvalidWire();
        return new CloudDeltaPage(cursor, false, result);
    }

    public async Task<SyncObjectRead> OpenReadAsync(string key, CancellationToken token, long rangeStart = 0)
    {
        ValidateKey(key);
        if (rangeStart < 0) throw new ArgumentOutOfRangeException(nameof(rangeStart));
        var scope = await ScopeAsync(token);
        if (rangeStart == 0
            && _prefetchedReads.TryRemove(key, out var prefetched)
            && prefetched.ExpiresAt > _accounts.Clock.GetUtcNow())
        {
            var direct = await TryOpenPrefetchedReadAsync(scope, prefetched, token);
            if (direct is not null) return direct;
        }
        var lease = new DownloadLease(_accounts, scope, token);
        try
        {
            using var authorization = await FetchAsync(scope, HttpMethod.Get, ObjectRoute(key), lease.Token);
            if (authorization.StatusCode == HttpStatusCode.NotFound)
                throw new SyncObjectNotFoundException("Official cloud object was not found.");
            if (authorization.StatusCode != HttpStatusCode.Redirect)
            {
                OfficialCloudWorkerUpload.RequireStatus(authorization);
                throw InvalidWire();
            }
            var remote = Metadata(authorization);
            ObserveVersion(key, remote.ETag);
            var url = PinnedDownloadUri(authorization.Headers.Location, _sandbox, _hasOfflineDownload);
            // Cancellation during decryption can leave a complete ciphertext on disk.
            // A full response tells the caller to replace, never append to, that checkpoint.
            if (rangeStart >= remote.Bytes) rangeStart = 0;
            await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _controlOrigin, lease.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (rangeStart > 0) request.Headers.Range = new RangeHeaderValue(rangeStart, null);

            // No auth, cookie or regional header. This client never follows a second redirect.
            var response = await _download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lease.Token);
            lease.Response = response;
            OfficialCloudWorkerUpload.RequireStatus(response);
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            if ((!partial && response.StatusCode != HttpStatusCode.OK)
                || response.Content.Headers.ContentEncoding.Count != 0) throw InvalidWire();
            var expected = partial ? remote.Bytes - rangeStart : remote.Bytes;
            var range = response.Content.Headers.ContentRange;
            if (response.Content.Headers.ContentLength != expected
                || !partial && range is not null
                || partial && (rangeStart == 0 || range is null || range.Unit != "bytes"
                    || range.From != rangeStart || range.To != remote.Bytes - 1 || range.Length != remote.Bytes))
                throw InvalidWire();
            var body = await response.Content.ReadAsStreamAsync(lease.Token);
            return new SyncObjectRead(new CancellableRead(body, lease.Token), expected, lease, partial, remote.Bytes);
        }
        catch (SyncRateLimitedException error) { lease.Dispose(); _backoff.Observe(error); throw; }
        catch (HttpRequestException) { lease.Dispose(); throw new IOException("Official cloud download failed."); }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && !lease.Token.IsCancellationRequested)
        {
            lease.Dispose();
            throw new TimeoutException(UiText.Get("官方云连接超时，请检查网络或代理设置后重试。"), ex);
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<SyncObjectRead?> TryOpenPrefetchedReadAsync(
        AccountChangeScope scope,
        PrefetchedRead prefetched,
        CancellationToken token)
    {
        var lease = new DownloadLease(_accounts, scope, token);
        try
        {
            await _accounts.RequireOfficialCloudUploadScopeAsync(scope, _controlOrigin, lease.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, prefetched.Url);
            var response = await _download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, lease.Token);
            lease.Response = response;
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                // Prefetched read ticket expired or object rotated; fall back cleanly to live GET /object.
                lease.Dispose();
                return null;
            }
            OfficialCloudWorkerUpload.RequireStatus(response);
            if (response.StatusCode != HttpStatusCode.OK
                || response.Content.Headers.ContentEncoding.Count != 0
                || response.Content.Headers.ContentLength != prefetched.Metadata.Bytes
                || response.Content.Headers.ContentRange is not null)
            {
                lease.Dispose();
                return null;
            }
            var body = await response.Content.ReadAsStreamAsync(lease.Token);
            return new SyncObjectRead(new CancellableRead(body, lease.Token), prefetched.Metadata.Bytes, lease, false, prefetched.Metadata.Bytes);
        }
        catch (SyncRateLimitedException error) { lease.Dispose(); _backoff.Observe(error); throw; }
        catch (SyncAuthExpiredException) { lease.Dispose(); throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { lease.Dispose(); throw; }
        catch
        {
            lease.Dispose();
            return null;
        }
    }

    internal static Uri PinnedDownloadUri(Uri? uri, bool sandbox = true, bool offlineFixture = false)
    {
        if (IsMeteredReadUri(uri, sandbox, offlineFixture)) return uri!;
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme != "https" || !OfficialCloudEndpoints.AllowsReadHost(uri.IdnHost, offlineFixture)
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || uri.Query.Length is < 2 or > 4096
            || !OfficialCloudEndpoints.AllowsReadPath(uri.AbsolutePath, sandbox, offlineFixture)
            || !uri.OriginalString.StartsWith("https://" + uri.IdnHost + uri.AbsolutePath + "?", StringComparison.Ordinal))
            throw InvalidWire();

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in uri.Query[1..].Split('&'))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0) throw InvalidWire();
            var name = pair[..separator];
            if (name is not ("X-Amz-Algorithm" or "X-Amz-Credential" or "X-Amz-Date" or "X-Amz-Expires"
                or "X-Amz-SignedHeaders" or "X-Amz-Signature" or "X-Amz-Security-Token" or "x-id")
                || !query.TryAdd(name, pair[(separator + 1)..])) throw InvalidWire();
        }
        if (query.GetValueOrDefault("X-Amz-Algorithm") != "AWS4-HMAC-SHA256"
            || query.GetValueOrDefault("X-Amz-Signature") is not { Length: 64 } signature || !signature.All(Uri.IsHexDigit)
            || query.GetValueOrDefault("X-Amz-SignedHeaders") != "host"
            || !query.ContainsKey("X-Amz-Credential") || !query.ContainsKey("X-Amz-Date")
            || !int.TryParse(query.GetValueOrDefault("X-Amz-Expires"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 600)
            throw InvalidWire();
        return uri;
    }

    private static bool IsMeteredReadUri(Uri? uri, bool sandbox, bool offlineFixture)
    {
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme != "https"
            || !(uri.IdnHost == OfficialCloudEndpoints.Worker(sandbox)
                || offlineFixture && sandbox && uri.IdnHost == "uploads-qa.example.invalid")
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || uri.AbsolutePath != "/v1/objects" || !uri.Query.StartsWith("?ticket=", StringComparison.Ordinal)) return false;
        var ticket = uri.Query[8..];
        var dot = ticket.IndexOf('.');
        return ticket.Length <= 256 && dot > 0 && ticket.Length - dot == 44
            && ticket[..dot].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && ticket[(dot + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && uri.OriginalString == "https://" + uri.IdnHost + "/v1/objects?ticket=" + ticket;
    }

    private sealed record RemoteObject(long Bytes, string ETag);
    private static RemoteObject Metadata(HttpResponseMessage reply)
    {
        if (!reply.Headers.TryGetValues("X-Libzora-Object-Length", out var values)
            || values.ToArray() is not [var length]
            || !long.TryParse(length, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var bytes))
            throw InvalidWire();
        return ValidateRemoteObject(bytes, reply.Headers.ETag?.ToString());
    }

    private static RemoteObject ValidateRemoteObject(long? bytes, string? tag)
    {
        if (bytes is not (> 0 and <= OfficialCloudWorkerUpload.MaxObjectBytes) || !OfficialCloudWorkerUpload.IsStrongObjectETag(tag))
            throw InvalidWire();
        return new(bytes.Value, tag!);
    }

    private static async Task<OfficialCloudQaList> ReadListingAsync(HttpResponseMessage reply, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await reply.Content.LoadIntoBufferAsync(512 * 1024).WaitAsync(deadline.Token);
        await using var stream = await reply.Content.ReadAsStreamAsync(deadline.Token);
        return await JsonSerializer.DeserializeAsync(stream, OfficialCloudQaReadJson.Default.OfficialCloudQaList, deadline.Token)
            ?? throw InvalidWire();
    }

    private sealed class DownloadLease : IDisposable
    {
        private readonly AccountService _accounts;
        private readonly AccountChangeScope _scope;
        private readonly CancellationTokenSource _lifetime;

        internal DownloadLease(AccountService accounts, AccountChangeScope scope, CancellationToken token)
        {
            _accounts = accounts;
            _scope = scope;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            accounts.StatusChanged += Changed;
        }

        internal CancellationToken Token => _lifetime.Token;
        internal HttpResponseMessage? Response { get; set; }

        private void Changed(object? sender, AccountStatus status)
        {
            if (status.SessionGeneration != _scope.SessionGeneration || status.Region != _scope.Region
                || status.User?.Id != _scope.AccountId || status.ServerUrl != _scope.ServerUrl || status.RequiresDataRestart)
                try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _accounts.StatusChanged -= Changed;
            Response?.Dispose();
            _lifetime.Dispose();
        }
    }

    private sealed class CancellableRead(Stream body, CancellationToken lifetime) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), lifetime).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            return await body.ReadAsync(buffer, ct.Token).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) body.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal sealed record OfficialCloudQaList(OfficialCloudQaRow[]? Objects, string? NextCursor);
internal sealed record OfficialCloudQaRow(string? Key, long? Bytes, DateTimeOffset? ModifiedAt, string? ETag, bool Protected = false);
internal sealed record CloudDeltaPageWire(long? Cursor, bool? ResetRequired, CloudDeltaChangeWire[]? Changes);
internal sealed record CloudDeltaChangeWire(long? Sequence, string? Key, bool? Deleted, string? CommitId = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OfficialCloudQaList))]
[JsonSerializable(typeof(CloudDeltaPageWire))]
internal sealed partial class OfficialCloudQaReadJson : JsonSerializerContext;
