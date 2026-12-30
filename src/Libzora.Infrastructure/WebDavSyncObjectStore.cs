using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// WebDAV object storage using Depth: 1 listings (no Depth: infinity), MKCOL,
/// streamed transfers and MOVE publication. A failed upload never replaces a
/// previously published snapshot. Credentials are never sent to redirects or
/// to URLs supplied by an untrusted directory listing.
/// </summary>
internal sealed class WebDavSyncObjectStore : ISyncObjectStore
{
    private static readonly XNamespace Dav = "DAV:";
    private const int MaxListingBytes = 16 * 1024 * 1024;
    private const string PropertiesXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/><d:getlastmodified/><d:getetag/></d:prop></d:propfind>";
    private readonly Dictionary<string, DestinationVersion> _versions = new(StringComparer.Ordinal);
    private readonly S3SyncSettings _settings;
    private readonly Uri _root;
    private readonly string _rootPath;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _directoryGate = new(1, 1);
    private readonly HashSet<string> _knownCollections = new(StringComparer.Ordinal);
    private bool _endpointChecked;

    public WebDavSyncObjectStore(S3SyncSettings settings, HttpMessageHandler? handler = null)
    {
        _settings = S3SyncSettings.Normalize(settings);
        var validation = (_settings with { Provider = SyncProvider.WebDav }).Validate();
        if (validation is not null) throw new InvalidOperationException(UiText.Localize(validation));
        _root = new Uri(_settings.WebDavEndpoint + "/", UriKind.Absolute);
        _rootPath = Uri.UnescapeDataString(_root.AbsolutePath);
        _client = new HttpClient(handler ?? CreateHandler(_settings), disposeHandler: true)
        {
            // Each operation owns a timeout covering headers AND body reads.
            Timeout = Timeout.InfiniteTimeSpan
        };
        if (_settings.WebDavUsername.Length > 0)
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(_settings.WebDavUsername + ":" + _settings.WebDavPassword)));
    }

    private static HttpClientHandler CreateHandler(S3SyncSettings settings)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = settings.ConcurrentRequests
        };
        if (settings.SkipTlsVerify)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return handler;
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken cancellationToken) =>
        (await ListObjectsAsync(prefix, cancellationToken)).Select(item => item.Key).ToArray();

    public async Task<IReadOnlyList<SyncObjectMetadata>> ListObjectsAsync(
        string prefix,
        CancellationToken cancellationToken)
    {
        await EnsureEndpointAsync(cancellationToken);
        try
        {
            var result = new Dictionary<string, SyncObjectMetadata>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(prefix.TrimEnd('/'));
            while (queue.TryDequeue(out var collection))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(collection)) continue;
                if (seen.Count > 10_000) throw ListingTooLarge();
                // Only the requested root may be absent. A missing child means
                // the traversal no longer describes a complete directory tree.
                var entries = await ReadCollectionAsync(collection, depthOne: true, allowMissing: seen.Count == 1, cancellationToken);
                if (entries is null) continue;
                foreach (var entry in entries)
                {
                    if (entry.Key == collection) continue;
                    if (entry.IsCollection) queue.Enqueue(entry.Key);
                    else if (!result.TryAdd(entry.Key, new SyncObjectMetadata(entry.Key, entry.LastModified) { ETag = entry.ETag }))
                        throw InvalidListing();
                    if (result.Count > 200_000) throw ListingTooLarge();
                }
            }
            // Never use entries from a failed listing to authorize replacement.
            foreach (var item in result.Values) ObserveVersion(item.Key, new(true, item.ETag));
            return result.Values.ToArray();
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Forbidden
            or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            throw new SyncListingUnavailableException(exception.Message, exception);
        }
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) => WithTimeoutAsync(async token =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, ObjectUri(key));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            using var fallback = new HttpRequestMessage(HttpMethod.Get, ObjectUri(key));
            using var read = await _client.SendAsync(fallback, HttpCompletionOption.ResponseHeadersRead, token);
            return ObserveExistence(key, read, "GET");
        }
        return ObserveExistence(key, response, "HEAD");
    }, cancellationToken);

    private bool ObserveExistence(string key, HttpResponseMessage response, string method)
    {
        var exists = response.StatusCode != HttpStatusCode.NotFound;
        if (exists) EnsureSuccess(response, method);
        ObserveVersion(key, exists ? new(true, StrongETag(response)) : default);
        return exists;
    }

    private static bool ValidRange(HttpContentHeaders headers, long start) =>
        headers.NonValidated.TryGetValues("Content-Range", out var values) && values.Count == 1
        && headers.ContentRange is { From: { } from, To: { } to } range
        && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
        && from == start && to >= from && to < long.MaxValue
        && (range.Length is null || range.Length == to + 1)
        && (headers.ContentLength is null || headers.ContentLength == to - from + 1);

    public async Task<SyncObjectRead> OpenReadAsync(
        string key,
        CancellationToken cancellationToken,
        long rangeStart = 0)
    {
        var timeout = CreateTimeout(cancellationToken);
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ObjectUri(key));
            if (rangeStart > 0)
                request.Headers.Range = new RangeHeaderValue(rangeStart, null);
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                ObserveVersion(key, default);
                throw new SyncObjectNotFoundException(UiText.Get("远端同步对象不存在。"));
            }
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            var headers = response.Content.Headers;
            if (rangeStart > 0 && (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                || (partial && !ValidRange(headers, rangeStart))))
            {
                response.Dispose();
                response = null;
                timeout.Dispose();
                return await OpenReadAsync(key, cancellationToken, rangeStart: 0);
            }
            if (!partial || rangeStart <= 0) EnsureSuccess(response, "GET");
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            ObserveVersion(key, new(true, StrongETag(response)));
            var segmentLength = partial ? headers.ContentRange!.To - rangeStart + 1 : null;
            return new SyncObjectRead(new TimedReadStream(
                    stream,
                    timeout,
                    cancellationToken,
                    TimeSpan.FromSeconds(_settings.TimeoutSeconds),
                    segmentLength),
                segmentLength ?? headers.ContentLength ?? -1,
                new DownloadLease(response, timeout),
                isPartialResponse: partial,
                totalLength: partial ? headers.ContentRange!.Length : headers.ContentLength);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            response?.Dispose();
            timeout.Dispose();
            throw RequestTimeout(exception);
        }
        catch
        {
            response?.Dispose();
            timeout.Dispose();
            throw;
        }
    }

    // RFC 9110 entity-tag, restricted to bytes that can be sent verbatim in
    // an HTTP header. Never interpolate a weak tag, wildcard or arbitrary XML.
    private static string? StrongETag(string? value)
    {
        var tag = value?.Trim(' ', '\t');
        if (tag is not { Length: >= 2 } || tag[0] != '"' || tag[^1] != '"') return null;
        foreach (var c in tag.AsSpan(1, tag.Length - 2))
            if (c is < '!' or '"' or > '~') return null;
        return tag;
    }

    private static string? StrongETag(HttpResponseMessage response) =>
        response.Headers.NonValidated.TryGetValues("ETag", out var tags) && tags.Count == 1
            ? StrongETag(tags.ToString()) : null;

    private readonly record struct DestinationVersion(bool Exists, string? ETag, bool Conflicted = false);

    private DestinationVersion ExpectedVersion(string key)
    {
        lock (_versions)
        {
            var version = _versions.GetValueOrDefault(key);
            if (version.Conflicted) throw Conflict(key);
            return version;
        }
    }

    private void ObserveVersion(string key, DestinationVersion current)
    {
        lock (_versions)
        {
            if (_versions.TryGetValue(key, out var prior))
            {
                if (prior.Conflicted || prior.Exists != current.Exists
                    || (prior.ETag is not null && current.ETag is not null && prior.ETag != current.ETag))
                    throw Conflict(key);
                if (prior.ETag is not null) return;
            }
            _versions[key] = current;
        }
    }

    private SyncConflictException Conflict(string key)
    {
        // A retry in this sync run cannot adopt another writer's version.
        lock (_versions) _versions[key] = new(false, null, Conflicted: true);
        return new SyncConflictException(UiText.Get("云端同步状态已变化，请重新检查。"));
    }

    public async Task PutAsync(
        string key,
        Stream input,
        string contentType,
        CancellationToken cancellationToken,
        string? knownSha256 = null)
    {
        var expected = ExpectedVersion(key);
        await EnsureParentAsync(key, cancellationToken);
        var slash = key.LastIndexOf('/');
        var temporaryKey = (slash < 0 ? string.Empty : key[..(slash + 1)]) + $".libzora-upload-{Guid.NewGuid():N}.tmp";
        var published = false;
        try
        {
            using (var timeout = CreateTimeout(cancellationToken))
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, ObjectUri(temporaryKey))
                {
                    Content = new UploadContent(
                        input,
                        contentType,
                        timeout,
                        TimeSpan.FromSeconds(_settings.TimeoutSeconds))
                };
                try
                {
                    using var response = await _client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        timeout.Token);
                    EnsureSuccess(response, "PUT");
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw RequestTimeout(exception);
                }
            }

            await WithTimeoutAsync(async token =>
            {
                if (ExpectedVersion(key) != expected) throw Conflict(key);
                using var request = new HttpRequestMessage(new HttpMethod("MOVE"), ObjectUri(temporaryKey));
                var destination = ObjectUri(key).AbsoluteUri;
                request.Headers.Add("Destination", destination);
                // If-Match would check the temporary source. RFC 4918's tagged
                // If list binds the validator to the actual destination. Only
                // known existing entries on legacy servers lack this guard.
                request.Headers.Add("Overwrite", expected.Exists ? "T" : "F");
                if (expected.ETag is { } tag) request.Headers.Add("If", $"<{destination}> ([{tag}])");
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                    throw Conflict(key);
                EnsureSuccess(response, "MOVE");
                lock (_versions)
                {
                    if (ExpectedVersion(key) != expected) throw Conflict(key);
                    // A successful replacement without its new validator needs
                    // another observation before any further guarded overwrite.
                    if (StrongETag(response) is { } publishedTag) _versions[key] = new(true, publishedTag);
                    else if (expected.ETag is not null) _versions.Remove(key);
                    else _versions[key] = new(true, null);
                }
                return true;
            }, cancellationToken);
            published = true;
        }
        finally
        {
            if (!published) await TryDeleteTemporaryAsync(temporaryKey);
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
        DeleteInternalAsync(key, cancellationToken);

    public async Task TestWriteAsync(string prefix, CancellationToken cancellationToken)
    {
        var key = $"{prefix}/.libzora-connection-{Guid.NewGuid():N}.bin";
        var bytes = RandomNumberGenerator.GetBytes(32);
        // A refused create-only MOVE never gave us ownership of the target.
        using var input = new MemoryStream(bytes, writable: false);
        await PutAsync(key, input, "application/octet-stream", cancellationToken);
        var cleaned = false;
        try
        {
            using (var response = await OpenReadAsync(key, cancellationToken))
            {
                var downloaded = new byte[bytes.Length];
                await response.ResponseStream.ReadExactlyAsync(downloaded, cancellationToken);
                if (!CryptographicOperations.FixedTimeEquals(bytes, downloaded)
                    || await response.ResponseStream.ReadAsync(new byte[1], cancellationToken) != 0)
                    throw new InvalidDataException(UiText.Get("WebDAV 测试文件校验失败。"));
            }
            await DeleteInternalAsync(key, cancellationToken);
            cleaned = true;
        }
        finally
        {
            if (!cleaned) await TryDeleteTemporaryAsync(key);
        }
    }

    private async Task EnsureEndpointAsync(CancellationToken cancellationToken)
    {
        await _directoryGate.WaitAsync(cancellationToken);
        try
        {
            if (_endpointChecked) return;
            await ReadCollectionAsync(string.Empty, depthOne: false, allowMissing: false, cancellationToken);
            _endpointChecked = true;
            _knownCollections.Add(string.Empty);
        }
        finally { _directoryGate.Release(); }
    }

    private async Task EnsureParentAsync(string key, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        await EnsureEndpointAsync(cancellationToken);
        await _directoryGate.WaitAsync(cancellationToken);
        try
        {
            var parts = key.Split('/');
            var collection = string.Empty;
            foreach (var part in parts[..^1])
            {
                collection = collection.Length == 0 ? part : collection + "/" + part;
                if (_knownCollections.Contains(collection)) continue;
                var status = await WithTimeoutAsync(async token =>
                {
                    using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), ObjectUri(collection + "/"));
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    if (response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict))
                        EnsureSuccess(response, "MKCOL");
                    return response.StatusCode;
                }, cancellationToken);
                if (status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict)
                {
                    // 405 can mean either "already exists" or "MKCOL is
                    // disabled". Verify a collection instead of assuming it.
                    if (await ReadCollectionAsync(collection, false, true, cancellationToken) is null)
                        throw RequestFailure("MKCOL", status);
                }
                _knownCollections.Add(collection);
            }
        }
        finally { _directoryGate.Release(); }
    }

    private Task<IReadOnlyList<DavEntry>?> ReadCollectionAsync(
        string key, bool depthOne, bool allowMissing, CancellationToken cancellationToken) =>
        WithTimeoutAsync<IReadOnlyList<DavEntry>?>(async token =>
        {
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), ObjectUri(key.Length == 0 ? key : key + "/"))
            {
                Content = new StringContent(PropertiesXml, Encoding.UTF8, "application/xml")
            };
            request.Headers.TryAddWithoutValidation("Depth", depthOne ? "1" : "0");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode != HttpStatusCode.MultiStatus)
            {
                EnsureSuccess(response, "PROPFIND");
                throw InvalidListing();
            }
            // Bound the stream even for chunked responses. EOF at the budget
            // would make a truncated document look like a complete listing.
            if (response.Content.Headers.ContentLength > MaxListingBytes) throw ListingTooLarge();
            using var reader = XmlReader.Create(new TimedReadStream(
                await response.Content.ReadAsStreamAsync(token), token, cancellationToken), new XmlReaderSettings
            {
                Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = MaxListingBytes
            });
            XDocument document;
            try { document = await XDocument.LoadAsync(reader, LoadOptions.None, token); }
            catch (XmlException exception) { throw new InvalidDataException(UiText.Get("WebDAV 文件列表无效，请检查服务地址。"), exception); }
            if (document.Root?.Name != Dav + "multistatus") throw InvalidListing();

            var result = new List<DavEntry>();
            var foundSelf = false;
            var prefix = key.Length == 0 ? string.Empty : key + "/";
            foreach (var item in document.Root.Elements(Dav + "response"))
            {
                var href = item.Element(Dav + "href")?.Value.Trim();
                if (string.IsNullOrWhiteSpace(href)) throw InvalidListing();
                var entryKey = KeyFromHref(request.RequestUri!, href);
                // Depth: 1 must contain only this collection and its direct
                // children. Reject links outside it before issuing requests.
                if (entryKey != key && (!depthOne || !entryKey.StartsWith(prefix, StringComparison.Ordinal)
                    || entryKey[prefix.Length..].Contains('/')))
                    throw InvalidListing();
                if (item.Element(Dav + "status") is { } status)
                {
                    var code = StatusCode(status.Value);
                    if (code is < 200 or >= 300) throw RequestFailure("PROPFIND", (HttpStatusCode)code, response);
                }
                XElement? type = null;
                string? lastModifiedText = null;
                string? etag = null;
                foreach (var propertyStatus in item.Elements(Dav + "propstat"))
                {
                    var code = StatusCode(propertyStatus.Element(Dav + "status")?.Value);
                    var properties = propertyStatus.Element(Dav + "prop") ?? throw InvalidListing();
                    if (code is < 200 or >= 300)
                    {
                        // Only resourcetype is essential for traversal. Denied
                        // optional metadata is common on older DAV servers.
                        if (properties.Element(Dav + "resourcetype") is not null || code == 429)
                            throw RequestFailure("PROPFIND", (HttpStatusCode)code, response);
                        continue;
                    }
                    foreach (var property in properties.Elements())
                    {
                        if (property.Name == Dav + "resourcetype")
                            type = type is null ? property : throw InvalidListing();
                        else if (property.Name == Dav + "getlastmodified") lastModifiedText = property.Value;
                        else if (property.Name == Dav + "getetag")
                            etag = etag is null && !property.HasElements ? property.Value : throw InvalidListing();
                    }
                }
                if (type is null) throw InvalidListing();
                DateTimeOffset? lastModified = DateTimeOffset.TryParse(
                    lastModifiedText,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsedLastModified)
                    ? parsedLastModified
                    : null;
                var isCollection = type.Element(Dav + "collection") is not null;
                if (entryKey == key)
                {
                    if (!isCollection) throw InvalidListing();
                    foundSelf = true;
                }
                result.Add(new DavEntry(entryKey, isCollection, lastModified, StrongETag(etag)));
            }
            if (!foundSelf) throw InvalidListing();
            return result;
        }, cancellationToken);

    private string KeyFromHref(Uri collectionUri, string href)
    {
        if (!Uri.TryCreate(collectionUri, href, out var uri)
            || !string.Equals(uri.Scheme, _root.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.IdnHost, _root.IdnHost, StringComparison.OrdinalIgnoreCase)
            || uri.Port != _root.Port || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw InvalidListing();
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (path.TrimEnd('/') == _rootPath.TrimEnd('/')) return string.Empty;
        if (!path.StartsWith(_rootPath, StringComparison.Ordinal)) throw InvalidListing();
        var key = path[_rootPath.Length..].TrimEnd('/');
        ValidateKey(key);
        return key;
    }

    private Uri ObjectUri(string key)
    {
        ValidateKey(key);
        return new Uri(_root.AbsoluteUri + string.Join('/', key.Split('/').Select(Uri.EscapeDataString)), UriKind.Absolute);
    }

    private static void ValidateKey(string key)
    {
        if (key.StartsWith('/') || key.Contains('\\') || key.Any(char.IsControl)
            || key.Split('/').Any(part => part is "." or "..") || key.Contains("//", StringComparison.Ordinal))
            throw InvalidListing();
    }

    private static int StatusCode(string? status)
    {
        var parts = status?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts is { Length: >= 2 } && int.TryParse(parts[1], out var code) && code is >= 100 and <= 599
            ? code : throw InvalidListing();
    }

    private Task<bool> DeleteInternalAsync(string key, CancellationToken cancellationToken) => WithTimeoutAsync(async token =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, ObjectUri(key));
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.NotFound) EnsureSuccess(response, "DELETE");
        lock (_versions) _versions.Remove(key);
        return true;
    }, cancellationToken);

    private async Task TryDeleteTemporaryAsync(string key)
    {
        // Cleanup only the unique file created by this operation, even when
        // the user has cancelled. A cleanup failure must not hide the cause.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await DeleteInternalAsync(key, cleanup.Token); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or TimeoutException) { }
    }

    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds));
        return timeout;
    }

    private async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        try { return await action(timeout.Token); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        { throw RequestTimeout(exception); }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string method)
    {
        // 202 is only queued work; 207 can contain per-resource failures.
        // Neither guarantees that a snapshot was published in full.
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent))
            throw RequestFailure(method, response.StatusCode, response);
    }

    private static Exception RequestFailure(string method, HttpStatusCode status, HttpResponseMessage? response = null)
    {
        var hint = status switch
        {
            HttpStatusCode.Unauthorized => UiText.Get("请检查 WebDAV 用户名和密码，部分服务需要应用密码。"),
            HttpStatusCode.Forbidden => UiText.Get("请检查 WebDAV 目录的读写权限。"),
            HttpStatusCode.NotFound => UiText.Get("请确认 WebDAV 服务地址指向已存在的目录。"),
            HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented => UiText.Get("服务端需要支持 PROPFIND、MKCOL、GET、PUT、MOVE 和 DELETE。"),
            HttpStatusCode.InsufficientStorage => UiText.Get("WebDAV 存储空间不足。"),
            _ when (int)status is >= 300 and < 400 => UiText.Get("请填写重定向后的最终 WebDAV 服务地址。"),
            _ => UiText.Get("请检查 WebDAV 服务状态和目录权限。")
        };
        var error = new HttpRequestException(UiText.Get("WebDAV {0} 失败（HTTP {1}）。{2}", method, (int)status, hint), null, status);
        if (status != HttpStatusCode.TooManyRequests) return error;
        var retry = response?.Headers.RetryAfter;
        var delay = retry?.Delta ?? (retry?.Date - (response?.Headers.Date ?? DateTimeOffset.UtcNow));
        return new SyncRateLimitedException(error.Message, delay < TimeSpan.Zero ? TimeSpan.Zero : delay, error);
    }

    private static SyncListingUnavailableException ListingTooLarge()
    {
        var error = InvalidListing();
        return new SyncListingUnavailableException(error.Message, error);
    }

    private static InvalidDataException InvalidListing() => new(UiText.Get("WebDAV 文件列表无效，请检查服务地址。"));
    private static TimeoutException RequestTimeout(Exception inner) =>
        new(UiText.Get("WebDAV 请求超时，请检查网络或增大超时设置。"), inner);

    public void Dispose()
    {
        _client.Dispose();
        _directoryGate.Dispose();
    }

    private sealed record DavEntry(string Key, bool IsCollection, DateTimeOffset? LastModified, string? ETag);

    private sealed class DownloadLease(HttpResponseMessage response, CancellationTokenSource timeout) : IDisposable
    {
        public void Dispose() { response.Dispose(); timeout.Dispose(); }
    }

    private sealed class UploadContent : HttpContent
    {
        private readonly Stream _input;
        private readonly CancellationTokenSource _timeout;
        private readonly TimeSpan _idleTimeout;

        public UploadContent(
            Stream input,
            string contentType,
            CancellationTokenSource timeout,
            TimeSpan idleTimeout)
        {
            _input = input;
            _timeout = timeout;
            _idleTimeout = idleTimeout;
            Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _input.CanSeek ? _input.Length - _input.Position : 0;
            return _input.CanSeek;
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            CopyWithIdleTimeoutAsync(stream, _timeout.Token);

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken) =>
            CopyWithIdleTimeoutAsync(stream, cancellationToken);

        private async Task CopyWithIdleTimeoutAsync(Stream destination, CancellationToken cancellationToken)
        {
            var buffer = new byte[128 * 1024];
            while (true)
            {
                var read = await _input.ReadAsync(buffer, cancellationToken);
                if (read == 0) return;
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                _timeout.CancelAfter(_idleTimeout);
            }
        }
    }

    private sealed class TimedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationTokenSource? _timeoutSource;
        private readonly CancellationToken _timeoutToken;
        private readonly CancellationToken _requestToken;
        private readonly TimeSpan _idleTimeout;
        private long? _remaining;

        public TimedReadStream(Stream inner, CancellationToken timeoutToken, CancellationToken requestToken)
        {
            _inner = inner;
            _timeoutToken = timeoutToken;
            _requestToken = requestToken;
            _idleTimeout = Timeout.InfiniteTimeSpan;
            _remaining = MaxListingBytes;
        }

        public TimedReadStream(
            Stream inner,
            CancellationTokenSource timeoutSource,
            CancellationToken requestToken,
            TimeSpan idleTimeout,
            long? segmentLength)
        {
            _inner = inner;
            _timeoutSource = timeoutSource;
            _timeoutToken = timeoutSource.Token;
            _requestToken = requestToken;
            _idleTimeout = idleTimeout;
            _remaining = segmentLength;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _timeoutSource?.CancelAfter(_idleTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_timeoutToken, cancellationToken);
            try
            {
                var read = await _inner.ReadAsync(buffer, linked.Token);
                if (_remaining is { } remaining)
                {
                    if (read > remaining)
                    {
                        if (_timeoutSource is null) throw ListingTooLarge();
                        throw new InvalidDataException(UiText.Get("远端文件长度超过响应声明，已拒绝安装。"));
                    }
                    if (_timeoutSource is not null && read == 0 && !buffer.IsEmpty && remaining > 0)
                        throw new EndOfStreamException();
                    _remaining = remaining - read;
                }
                if (read > 0) _timeoutSource?.CancelAfter(_idleTimeout);
                return read;
            }
            catch (OperationCanceledException exception) when (!_requestToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { throw RequestTimeout(exception); }
        }

    }
}
