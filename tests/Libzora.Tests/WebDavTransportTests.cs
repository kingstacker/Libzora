using System.Net;
using System.Text;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class WebDavTransportTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CreatesDirectoriesAndListsNestedObjectsWithEscapedPaths(bool absoluteHrefs, bool relativeHrefs)
    {
        var server = new WebDavTestServer { AbsoluteHrefs = absoluteHrefs, RelativeHrefs = relativeHrefs };
        var settings = server.Settings();
        var key = settings.Prefix + "/devices/device/snapshot.bin";
        using var store = new WebDavSyncObjectStore(settings, server.Handler());
        Assert.Empty(await store.ListKeysAsync(settings.Prefix + "/devices/", default));
        using var input = new MemoryStream("test-content"u8.ToArray());
        await store.PutAsync(key, input, "application/octet-stream", default);
        Assert.True(input.CanRead);
        Assert.Equal(key, Assert.Single(await store.ListKeysAsync(settings.Prefix + "/devices/", default)));
        using var read = await store.OpenReadAsync(key, default);
        using var downloaded = new MemoryStream();
        await read.ResponseStream.CopyToAsync(downloaded);
        Assert.Equal("test-content", Encoding.UTF8.GetString(downloaded.ToArray()));
        Assert.All(server.Requests.Where(request => request.Method == "PROPFIND"), request => Assert.Contains(request.Depth, new[] { "0", "1" }));
        Assert.Contains(server.Requests, request => request.Uri.AbsoluteUri.Contains("%23%25", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Files.Keys, path => path.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConnectionTestUsesRealHttpAndLeavesNoProbeFile()
    {
        var server = new WebDavTestServer();
        await using var listener = server.Listen();
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            // Public provider routing and the production HttpClient remain
            // under test. Grant only the fixture's sync entitlement; production
            // constructors still deny unauthorised membership access.
            var paths = new AppPaths(root);
            var protector = new TestHelpers.PlaintextSecretProtector();
            using var accounts = new AccountService(paths, protector);
            await accounts.SelectRegionAsync(Libzora.Core.AccountRegion.China);
            var service = new S3SyncService(paths, protector, accounts, Libzora.Core.AccountRegion.China,
                TestHelpers.ActivatedFeatures);
            await service.TestConnectionAsync(server.Settings(listener.Origin));
            Assert.Empty(server.Files);
            foreach (var method in new[] { "PROPFIND", "MKCOL", "PUT", "MOVE", "GET", "DELETE" })
                Assert.Contains(server.Requests, request => request.Method == method);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AuthenticationAndPermissionErrorsAreNotReportedAsMissing(HttpStatusCode status)
    {
        var server = new WebDavTestServer { BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(new(status)) };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => store.ExistsAsync("sync/object", default));
        Assert.Equal(status, error.StatusCode);
        Assert.Contains("WebDAV", error.Message);
    }

    [Fact]
    public async Task ProductionHandlerDoesNotSendCredentialsToRedirectTargets()
    {
        var server = new WebDavTestServer();
        var other = new WebDavTestServer();
        await using var listener = server.Listen();
        await using var target = other.Listen();
        server.BeforeRequest = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            response.Headers.Location = new Uri(other.Settings(target.Origin).WebDavEndpoint + "/");
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(listener.Origin));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => store.ListKeysAsync("sync/devices/", default));
        Assert.Equal(HttpStatusCode.MovedPermanently, error.StatusCode);
        Assert.Single(server.Requests);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task HeadUnsupportedFallsBackToGetWithoutTreatingForbiddenAsAbsent()
    {
        var server = new WebDavTestServer();
        server.Files[server.PathFor("sync/object")] = [1, 2, 3];
        server.BeforeRequest = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method == "HEAD" ? new(HttpStatusCode.MethodNotAllowed) : null);
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        Assert.True(await store.ExistsAsync("sync/object", default));
        Assert.False(await store.ExistsAsync("sync/missing", default));
        Assert.Equal(2, server.Requests.Count(request => request.Method == "GET"));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.MultiStatus)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task FailedPublicationRetainsPreviousSnapshotAndCleansTemporaryFile(HttpStatusCode status)
    {
        var server = new WebDavTestServer();
        var key = server.Settings().Prefix + "/devices/test/snapshot.bin";
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var original = new MemoryStream("original-snapshot"u8.ToArray());
        await store.PutAsync(key, original, "application/octet-stream", default);
        server.BeforeRequest = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method == "MOVE" ? new(status) : null);
        using var changed = new MemoryStream("new-snapshot"u8.ToArray());
        await Assert.ThrowsAsync<HttpRequestException>(() => store.PutAsync(key, changed, "application/octet-stream", default));
        Assert.Equal("original-snapshot", Encoding.UTF8.GetString(server.Files[server.PathFor(key)]));
        Assert.Single(server.Files);
        Assert.True(changed.CanRead);
    }

    [Fact]
    public async Task CancelledUploadDoesNotPublishPartialBytes()
    {
        var server = new WebDavTestServer();
        var key = server.Settings().Prefix + "/devices/test/snapshot.bin";
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var original = new MemoryStream("original"u8.ToArray());
        await store.PutAsync(key, original, "application/octet-stream", default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.BeforeRequest = async (request, token) =>
        {
            if (request.Method == "PUT")
            {
                server.Files[request.Path] = request.Body[..1];
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return null;
        };
        using var cancellation = new CancellationTokenSource();
        using var input = new MemoryStream("changed"u8.ToArray());
        var upload = store.PutAsync(key, input, "application/octet-stream", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
        Assert.Equal("original", Encoding.UTF8.GetString(server.Files[server.PathFor(key)]));
        Assert.Single(server.Files);
    }

    [Theory]
    [InlineData("https://unrelated.example.test/dav/foreign/")]
    [InlineData("/outside-root/")]
    [InlineData("../../outside-root/")]
    public async Task DirectoryListingCannotEscapeRemoteRoot(string href)
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(WebDavTestServer.XmlResponse($"""
            <D:multistatus xmlns:D="DAV:"><D:response><D:href>{href}</D:href>
            <D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>
            <D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>
            """));
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ListKeysAsync("sync/devices/", default));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task XmlDtdIsRejectedAndRedirectDoesNotFollowWithCredentials()
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(WebDavTestServer.XmlResponse("""
            <!DOCTYPE multistatus [<!ENTITY data SYSTEM "https://unrelated.example.test/entity">]>
            <multistatus xmlns="DAV:">&data;</multistatus>
            """));
        using (var store = new WebDavSyncObjectStore(server.Settings(), server.Handler()))
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ListKeysAsync("sync/devices/", default));
        server.BeforeRequest = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            response.Headers.Location = new Uri("https://unrelated.example.test/dav/");
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        using (var store = new WebDavSyncObjectStore(server.Settings(), server.Handler()))
            await Assert.ThrowsAsync<HttpRequestException>(() => store.ListKeysAsync("sync/devices/", default));
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PROPFIND")]
    public async Task CancellationInterruptsBodyReadsAfterHeaders(string method)
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(new(method == "GET" ? HttpStatusCode.OK : HttpStatusCode.MultiStatus)
        { Content = new StreamContent(new PendingReadStream()) });
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (method == "PROPFIND") await store.ListKeysAsync("sync/devices/", cancellation.Token);
            else
            {
                using var read = await store.OpenReadAsync("sync/object", cancellation.Token);
                await read.ResponseStream.ReadExactlyAsync(new byte[8], cancellation.Token);
            }
        });
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ConfiguredTimeoutCoversDownloadBody()
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK)
        { Content = new StreamContent(new PendingReadStream()) });
        using var store = new WebDavSyncObjectStore(server.Settings() with { TimeoutSeconds = 10 }, server.Handler());
        using var read = await store.OpenReadAsync("sync/object", default);
        var error = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await read.ResponseStream.ReadExactlyAsync(new byte[8]).AsTask().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("WebDAV", error.Message);
    }

    [Theory]
    [InlineData("bytes 3-5/6", 6L)]
    [InlineData("bytes 3-5/*", null)]
    public async Task ResumeKeepsSegmentAndCompleteLengthsSeparate(string range, long? total)
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(Partial(range));
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var read = await store.OpenReadAsync("object", default, 3);
        Assert.Equal("bytes=3-", Assert.Single(server.Requests).Range);
        Assert.True(read.IsPartialResponse);
        Assert.Equal(3, read.ContentLength);
        Assert.Equal(total, read.TotalLength);
        using var output = new MemoryStream();
        await read.ResponseStream.CopyToAsync(output);
        Assert.Equal("def"u8.ToArray(), output.ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes */6")]
    [InlineData("bytes 0-2/3")]
    [InlineData("bytes 3-2/6")]
    [InlineData("bytes 3-5/5")]
    [InlineData("bytes 3-5/7")]
    [InlineData("bytes 3-4/5")]
    [InlineData("items 3-5/6")]
    public async Task InvalidResumeRangeRestartsWithoutAppending(string? range)
    {
        var server = new WebDavTestServer();
        server.Files[server.PathFor("object")] = "abcdef"u8.ToArray();
        server.BeforeRequest = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Range is null ? null : Partial(range));
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var read = await store.OpenReadAsync("object", default, 3);
        Assert.Collection(server.Requests, r => Assert.Equal("bytes=3-", r.Range), r => Assert.Null(r.Range));
        Assert.False(read.IsPartialResponse);
        Assert.Equal(6L, read.TotalLength);
        using var output = new MemoryStream();
        await read.ResponseStream.CopyToAsync(output);
        Assert.Equal("abcdef"u8.ToArray(), output.ToArray());
    }

    [Fact]
    public async Task MultipleRangesAreAmbiguousEvenIfTheFirstMatches()
    {
        var server = new WebDavTestServer();
        server.Files[server.PathFor("object")] = "abcdef"u8.ToArray();
        server.BeforeRequest = (request, _) =>
        {
            if (request.Range is null) return Task.FromResult<HttpResponseMessage?>(null);
            var reply = Partial("bytes 3-5/6");
            reply.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-2/3");
            return Task.FromResult<HttpResponseMessage?>(reply);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var read = await store.OpenReadAsync("object", default, 3);
        Assert.False(read.IsPartialResponse);
        Assert.Equal(6L, read.TotalLength);
    }

    [Fact]
    public async Task UnsolicitedPartialResponseCannotBeUsedAsFullDownload()
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) => Task.FromResult<HttpResponseMessage?>(Partial("bytes 0-2/6"));
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => store.OpenReadAsync("object", default, 3));
        Assert.Equal(HttpStatusCode.PartialContent, error.StatusCode);
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData("bytes 3-6/*", typeof(EndOfStreamException))]
    [InlineData("bytes 3-4/*", typeof(InvalidDataException))]
    public async Task UnknownLengthBodyMustStillMatchItsRange(string range, Type error)
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (_, _) =>
        {
            var reply = Partial(range);
            reply.Content.Headers.ContentLength = null;
            return Task.FromResult<HttpResponseMessage?>(reply);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var read = await store.OpenReadAsync("object", default, 3);
        await Assert.ThrowsAsync(error, () => read.ResponseStream.CopyToAsync(Stream.Null));
    }

    private static HttpResponseMessage Partial(string? range)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent("def"u8.ToArray()) };
        if (range is not null) response.Content.Headers.TryAddWithoutValidation("Content-Range", range);
        return response;
    }

    [Fact]
    public async Task UndeclaredOversizedListingDoesNotReturnTheValidPrefix()
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (request, _) =>
        {
            if (request.Depth != "1") return Task.FromResult<HttpResponseMessage?>(null);
            var response = WebDavTestServer.XmlResponse("""
                <multistatus xmlns="DAV:"><response><href>./</href><propstat><prop><resourcetype><collection/></resourcetype></prop>
                <status>HTTP/1.1 200 OK</status></propstat></response></multistatus>
                """ + new string(' ', 16 * 1024 * 1024));
            response.Content.Headers.ContentLength = null;
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        await Assert.ThrowsAsync<SyncListingUnavailableException>(() => store.ListKeysAsync("sync/objects/", default));
    }

    [Theory]
    [InlineData("GET", "17", 17)]
    [InlineData("HEAD", "Thu, 01 Jan 2026 12:00:30 GMT", 30)]
    [InlineData("PROPFIND", "Thu, 01 Jan 2026 11:59:00 GMT", 0)]
    [InlineData("MOVE", "invalid", null)]
    [InlineData("PUT", null, null)]
    public async Task ThrottlingSurfacesRetryAfter(string method, string? retryAfter, int? seconds)
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (request, _) =>
        {
            if (request.Method != method) return Task.FromResult<HttpResponseMessage?>(null);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.Date = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            if (retryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        using var input = new MemoryStream([1]);
        var error = await Assert.ThrowsAsync<SyncRateLimitedException>(() => method switch
        {
            "GET" => store.OpenReadAsync("key", default),
            "HEAD" => store.ExistsAsync("key", default),
            "PROPFIND" => store.ListKeysAsync("sync/objects/", default),
            _ => store.PutAsync("key", input, "application/octet-stream", default)
        });
        Assert.Equal(seconds is { } value ? TimeSpan.FromSeconds(value) : (TimeSpan?)null, error.RetryAfter);
        Assert.Empty(server.Files);
    }

    [Theory]
    [InlineData("PROPFIND")]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task SnapshotPublicationConditionsTheDestinationAndNeverRetriesAConflict(string observe)
    {
        var server = new WebDavTestServer();
        var directory = server.Settings().Prefix + "/devices/device/";
        var key = directory + "snapshot.bin";
        server.Files[server.PathFor(key)] = [1];
        server.BeforeRequest = (request, _) =>
        {
            if (request.Method == "MOVE")
            {
                server.Files[server.PathFor(key)] = [2];
                return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.PreconditionFailed));
            }
            if (request.Method != observe || request.Depth == "0") return Task.FromResult<HttpResponseMessage?>(null);
            if (observe == "PROPFIND")
            {
                Assert.Contains("getetag", Encoding.UTF8.GetString(request.Body), StringComparison.Ordinal);
                return Task.FromResult<HttpResponseMessage?>(SnapshotListing("&quot;old&quot;"));
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
            response.Headers.ETag = new("\"old\"");
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        if (observe == "PROPFIND")
            Assert.Equal("\"old\"", Assert.Single(await store.ListObjectsAsync(directory, default)).ETag);
        else if (observe == "HEAD") Assert.True(await store.ExistsAsync(key, default));
        else
        {
            using var read = await store.OpenReadAsync(key, default);
            await read.ResponseStream.CopyToAsync(Stream.Null);
        }
        using var input = new MemoryStream([3]);
        await Assert.ThrowsAsync<SyncConflictException>(() => store.PutAsync(key, input, "application/octet-stream", default));
        server.BeforeRequest = null;
        input.Position = 0;
        await Assert.ThrowsAsync<SyncConflictException>(() => store.PutAsync(key, input, "application/octet-stream", default));
        var move = Assert.Single(server.Requests, request => request.Method == "MOVE");
        Assert.Equal("T", move.Overwrite);
        Assert.Equal(server.Settings().WebDavEndpoint + "/" + WebDavTestServer.EncodePath(key), move.Destination);
        Assert.Equal($"<{move.Destination}> ([\"old\"])", move.If);
        Assert.Null(move.IfMatch);
        Assert.Equal(new byte[] { 2 }, Assert.Single(server.Files).Value);
    }

    [Fact]
    public async Task CreateOnlyMoveDoesNotOverwriteAConcurrentSnapshot()
    {
        var server = new WebDavTestServer();
        var key = "sync/devices/local/snapshot.bin";
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        Assert.False(await store.ExistsAsync(key, default));
        server.Files[server.PathFor(key)] = [1];
        using var input = new MemoryStream([2]);
        await Assert.ThrowsAsync<SyncConflictException>(() => store.PutAsync(key, input, "application/octet-stream", default));
        var move = Assert.Single(server.Requests, request => request.Method == "MOVE");
        Assert.Equal("F", move.Overwrite);
        Assert.Null(move.If);
        Assert.Null(move.IfMatch);
        Assert.Equal(new byte[] { 1 }, Assert.Single(server.Files).Value);
    }

    [Fact]
    public async Task ConnectionProbeNeverDeletesAnExistingTargetAfterMoveConflict()
    {
        var server = new WebDavTestServer();
        server.BeforeRequest = (request, _) =>
        {
            if (request.Method == "MOVE")
                server.Files[Uri.UnescapeDataString(new Uri(request.Destination!).AbsolutePath)] = [1];
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        await Assert.ThrowsAsync<SyncConflictException>(() => store.TestWriteAsync("sync", default));
        Assert.Equal(new byte[] { 1 }, Assert.Single(server.Files).Value);
        Assert.EndsWith(".tmp", Assert.Single(server.Requests, request => request.Method == "DELETE").Path, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("W/&quot;weak&quot;")]
    [InlineData("*")]
    [InlineData("unquoted")]
    [InlineData("&quot;one&quot;, &quot;two&quot;")]
    [InlineData("&quot;one&quot;&#13;&#10;X: other")]
    public async Task InvalidOrWeakListingTagsCannotBecomeMoveConditions(string value)
    {
        var server = new WebDavTestServer();
        var key = "sync/devices/device/snapshot.bin";
        server.Files[server.PathFor(key)] = [1];
        server.BeforeRequest = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Depth == "1" ? SnapshotListing(value) : null);
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        Assert.Null(Assert.Single(await store.ListObjectsAsync("sync/devices/device/", default)).ETag);
        using var input = new MemoryStream([2]);
        await store.PutAsync(key, input, "application/octet-stream", default);
        var move = Assert.Single(server.Requests, request => request.Method == "MOVE");
        Assert.Null(move.If);
        Assert.Equal("T", move.Overwrite);
        Assert.Equal(new byte[] { 2 }, Assert.Single(server.Files).Value);
    }

    [Fact]
    public async Task ChangedSnapshotBetweenListingAndReadCannotAuthorizeAnOverwrite()
    {
        var server = new WebDavTestServer();
        var key = "sync/devices/device/snapshot.bin";
        server.BeforeRequest = (request, _) => Task.FromResult<HttpResponseMessage?>(request.Method switch
        {
            "PROPFIND" when request.Depth == "1" => SnapshotListing("&quot;v1&quot;"),
            "GET" => new(HttpStatusCode.OK) { Headers = { ETag = new("\"v2\"") } },
            _ => null
        });
        using var store = new WebDavSyncObjectStore(server.Settings(), server.Handler());
        Assert.Equal(key, Assert.Single(await store.ListKeysAsync("sync/devices/device/", default)));
        await Assert.ThrowsAsync<SyncConflictException>(() => store.OpenReadAsync(key, default));
        using var input = new MemoryStream([2]);
        await Assert.ThrowsAsync<SyncConflictException>(() => store.PutAsync(key, input, "application/octet-stream", default));
        Assert.DoesNotContain(server.Requests, request => request.Method is "MOVE" or "PUT");
    }

    private static HttpResponseMessage SnapshotListing(string tag) => WebDavTestServer.XmlResponse($"""
        <multistatus xmlns="DAV:">
          <response><href>./</href><propstat><prop><resourcetype><collection/></resourcetype></prop>
            <status>HTTP/1.1 200 OK</status></propstat></response>
          <response><href>snapshot.bin</href>
            <propstat><prop><resourcetype/><getetag>{tag}</getetag></prop><status>HTTP/1.1 200 OK</status></propstat>
            <propstat><prop><getlastmodified/></prop><status>HTTP/1.1 403 Forbidden</status></propstat>
          </response>
        </multistatus>
        """);

    private sealed class PendingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
