using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudQaObjectStore
{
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
            if (rangeStart >= remote.Bytes && rangeStart != 0)
                throw new IOException("Official cloud range is outside the published object.");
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
internal sealed record OfficialCloudQaRow(string? Key, long? Bytes, DateTimeOffset? ModifiedAt, string? ETag);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OfficialCloudQaList))]
internal sealed partial class OfficialCloudQaReadJson : JsonSerializerContext;
