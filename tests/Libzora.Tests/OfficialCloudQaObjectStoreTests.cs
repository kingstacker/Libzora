using System.Net;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests : IDisposable
{
    private const string Prefix = "regions/international/libzora/devices/";
    private const string Key = Prefix + "fixture/snapshot.bin";
    private const string ReadHost = OfficialCloudEndpoints.OfflineFixtureR2Host;
    private const string Bucket = "example-r2-direct-beta";
    private const string PhysicalKey = "official/v3/international/000000000000000000000000000000a1";
    private const string ETag = "\"01bf73c239ab4a27abad4a1719b218d0\"";
    private readonly string _root = TestHelpers.CreateTempDirectory();

    [Theory]
    [InlineData(AccountRegion.International, "https://sandbox.example.invalid/", true)]
    [InlineData(AccountRegion.China, "https://sandbox.example.invalid/", false)]
    [InlineData(AccountRegion.International, "https://api.libzora.org/", false)]
    [InlineData(AccountRegion.International, "https://sandbox.example.invalid:8443/", false)]
    [InlineData(AccountRegion.International, "https://sandbox.example.invalid/legacy", false)]
    [InlineData(AccountRegion.International, "https://sandbox.example.invalid.example.invalid/", false)]
    [InlineData(AccountRegion.International, "http://sandbox.example.invalid/", false)]
    public void QaAccountOriginNeverFallsThroughToAnotherService(AccountRegion region, string address, bool accepted) =>
        Assert.Equal(accepted, OfficialCloudQaProviderFactory.IsSandboxAccountEndpoint(region, new(address)));

    [Fact]
    public void MeteredReadUrisRemainPinnedAndRejectRedirectAndRegionSwivels()
    {
        var ticket = "eyJpZCI6IjEyMyJ9." + new string('A', 43);
        var good = new Uri("https://uploads-beta.example.invalid/v1/objects?ticket=" + ticket);
        Assert.Equal(good, OfficialCloudQaObjectStore.PinnedDownloadUri(good));
        foreach (var wrong in new[] { good.AbsoluteUri + "&target=https://example.invalid",
            good.AbsoluteUri + "#fragment", good.AbsoluteUri.Replace("uploads-beta.example.invalid", "uploads.libzora.org"),
            good.AbsoluteUri.Replace("https://", "http://"), good.AbsoluteUri.Replace("/v1/objects", "/v1/parts"),
            good.AbsoluteUri.Replace("uploads-beta.example.invalid", "uploads-beta.example.invalid:8443") })
            Assert.Throws<InvalidDataException>(() => OfficialCloudQaObjectStore.PinnedDownloadUri(new Uri(wrong)));
    }

    [Fact]
    public void ReadsAcceptRealSdkPresigningWithSyntheticCredentials()
    {
        var url = SignedUrl();
        Assert.Equal(url, OfficialCloudQaObjectStore.PinnedDownloadUri(url, offlineFixture: true));
        Assert.Throws<InvalidDataException>(() => OfficialCloudQaObjectStore.PinnedDownloadUri(url));
    }

    [Theory]
    [InlineData("host")]
    [InlineData("bucket")]
    [InlineData("legacy")]
    [InlineData("scheme")]
    [InlineData("query")]
    [InlineData("port")]
    public void SignedDownloadCannotSwivelOutsideQa(string change)
    {
        var original = SignedUrl().AbsoluteUri;
        var wrong = change switch
        {
            "host" => original.Replace(ReadHost, ReadHost + ".example.invalid", StringComparison.Ordinal),
            "bucket" => original.Replace(Bucket, "production-example", StringComparison.Ordinal),
            "legacy" => original.Replace("/v3/", "/v2/", StringComparison.Ordinal),
            "scheme" => original.Replace("https://", "http://", StringComparison.Ordinal),
            "port" => original.Replace(ReadHost, ReadHost + ":8443", StringComparison.Ordinal),
            _ => original + "&X-Amz-Expires=3600"
        };
        Assert.Throws<InvalidDataException>(() => OfficialCloudQaObjectStore.PinnedDownloadUri(new(wrong), offlineFixture: true));
    }

    [Fact]
    public async Task PagedListHeadRangedDownloadAndVersionedDeleteUseOnlyExpectedRoutes()
    {
        var bookId = Guid.NewGuid();
        using var accountHttp = CreateAccountClient(bookId, (request, _) =>
        {
            var url = request.RequestUri!;
            Assert.Equal("sandbox.example.invalid", url.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("international", Assert.Single(request.Headers.GetValues("X-Libzora-Region")));
            if (url.AbsolutePath.EndsWith("/objects", StringComparison.Ordinal))
            {
                Assert.StartsWith("?prefix=", url.Query);
                var start = url.Query.Contains("&cursor=", StringComparison.Ordinal) ? 500 : 0;
                var now = DateTimeOffset.UtcNow;
                var objects = Enumerable.Range(start, start == 0 ? 500 : 1)
                    .Select(i => new { key = Prefix + i.ToString("D4") + "/snapshot.bin", bytes = 8, modifiedAt = now, eTag = ETag }).ToArray();
                return Task.FromResult(Reply(new { objects, nextCursor = start == 0 ? objects[^1].key : null }));
            }
            Assert.EndsWith("/object", url.AbsolutePath);
            Assert.Equal("?key=" + Uri.EscapeDataString(Key), url.Query);
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal(ETag, Assert.Single(request.Headers.IfMatch).ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            var response = ObjectResponse(request.Method == HttpMethod.Get ? HttpStatusCode.Redirect : HttpStatusCode.OK);
            if (request.Method == HttpMethod.Get) response.Headers.Location = SignedUrl();
            else Assert.Equal(HttpMethod.Head, request.Method);
            return Task.FromResult(response);
        });
        using var accounts = Accounts(accountHttp);
        var auth = await LoginAsync(accounts);
        var downloadCalls = 0;
        using var store = new OfficialCloudQaObjectStore(accounts, Enabled(auth), Path.Combine(_root, "cache"), new(),
            downloadHandler: new Handler((request, _) =>
            {
                downloadCalls++;
                Assert.Equal(ReadHost, request.RequestUri!.Host);
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.False(request.Headers.Contains("X-Libzora-Official-Cloud-QA"));
                Assert.False(request.Headers.Contains("X-Libzora-Region"));
                Assert.Equal("bytes=2-", request.Headers.Range!.ToString());
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[] { 2, 3, 4, 5, 6, 7 }) };
                response.Content.Headers.ContentRange = new(2, 7, 8);
                return Task.FromResult(response);
            }));
        Assert.Equal(501, (await store.ListObjectsAsync(Prefix, default)).Count);
        Assert.True(await store.ExistsAsync(Key, default));
        using (var download = await store.OpenReadAsync(Key, default, rangeStart: 2))
        {
            Assert.True(download.IsPartialResponse);
            Assert.Equal(8, download.TotalLength);
            Assert.Equal(6, download.ContentLength);
            var bytes = new byte[6];
            await download.ResponseStream.ReadExactlyAsync(bytes);
            Assert.Equal(new byte[] { 2, 3, 4, 5, 6, 7 }, bytes);
        }
        await store.DeleteAsync(Key, default);
        Assert.Equal(1, downloadCalls);
    }

    [Fact]
    public async Task AVersionChangedSinceListingCannotBeDeleted()
    {
        using var accountHttp = CreateAccountClient(Guid.NewGuid(), (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/objects", StringComparison.Ordinal))
                return Task.FromResult(Reply(new { objects = new[] { new { key = Key, bytes = 8,
                    modifiedAt = DateTimeOffset.UtcNow, eTag = ETag } }, nextCursor = (string?)null }));
            Assert.Equal(HttpMethod.Head, request.Method);
            var response = ObjectResponse(HttpStatusCode.OK);
            response.Headers.ETag = new("\"de8a4a49a2f044b4828a06aded28a1ee\"");
            return Task.FromResult(response);
        });
        using var accounts = Accounts(accountHttp);
        var status = await LoginAsync(accounts);
        using var store = new OfficialCloudQaObjectStore(accounts, Enabled(status), Path.Combine(_root, "cache"), new());
        Assert.Single(await store.ListObjectsAsync(Prefix, default));
        var error = await Assert.ThrowsAsync<IOException>(() => store.DeleteAsync(Key, default));
        Assert.Contains("version changed", error.Message);
    }

    [Fact]
    public async Task ChangingAccountRegionStopsAnAlreadyOpenedDownload()
    {
        using var accountHttp = CreateAccountClient(Guid.NewGuid(), (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = ObjectResponse(HttpStatusCode.Redirect);
            response.Headers.Location = SignedUrl();
            return Task.FromResult(response);
        });
        using var accounts = Accounts(accountHttp);
        var status = await LoginAsync(accounts);
        using var store = new OfficialCloudQaObjectStore(accounts, Enabled(status), Path.Combine(_root, "cache"), new(),
            downloadHandler: new Handler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8]) })));
        using var read = await store.OpenReadAsync(Key, default);
        await accounts.SelectRegionAsync(AccountRegion.China);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read.ResponseStream.ReadExactlyAsync(new byte[1]));
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => store.ExistsAsync(Key, default));
    }

    [Fact]
    public async Task ForeignBindingAndMissingOptInCannotReachMutationEndpoints()
    {
        using var http = CreateAccountClient(Guid.NewGuid(), (_, _) => throw new InvalidOperationException("Unexpected request."));
        using var accounts = Accounts(http);
        var status = await LoginAsync(accounts);
        using var unbound = new OfficialCloudQaObjectStore(accounts, Enabled(status) with { Enabled = false }, Path.Combine(_root, "cache"), new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => unbound.DeleteAsync(Key, default));
        using var other = new OfficialCloudQaObjectStore(accounts, Enabled(status) with { AccountUserId = Guid.NewGuid() }, Path.Combine(_root, "cache"), new());
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => other.DeleteAsync(Key, default));
    }

    private static HttpResponseMessage ObjectResponse(HttpStatusCode status)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(new byte[8]) };
        response.Headers.Add("X-Libzora-Object-Length", "8");
        response.Headers.ETag = new(ETag);
        return response;
    }

    private static Uri SignedUrl(string physicalKey = PhysicalKey)
    {
        // AWSSDK generates the signed URL locally; explicitly fake credentials
        // make this deterministic, with no SDK credential or network lookup.
        using var s3 = new AmazonS3Client("test-qa-r2-key", "local-synthetic-signing-fixture",
            new AmazonS3Config { ServiceURL = "https://" + ReadHost, ForcePathStyle = true, AuthenticationRegion = "auto" });
        return new(s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = Bucket, Key = physicalKey, Expires = DateTime.UtcNow.AddMinutes(2), Verb = Amazon.S3.HttpVerb.GET
        }));
    }

    private AccountService Accounts(HttpClient client) => new(new AppPaths(_root), new TestHelpers.PlaintextSecretProtector(), client);

    private static S3SyncSettings Enabled(AccountStatus status) => new()
    {
        Provider = SyncProvider.Custom, CustomProviderId = OfficialCloudQaProviderFactory.ProviderId,
        AccountRegion = AccountRegion.International, AccountServerUrl = status.ServerUrl, AccountUserId = status.User!.Id,
        Enabled = true, ProviderChosenByUser = true, EncryptionKey = "synthetic-qa-sync-key"
    };

    private static async Task<AccountStatus> LoginAsync(AccountService accounts)
    {
        await accounts.SelectRegionAsync(AccountRegion.International);
        return await accounts.SignInAsync(OfficialCloudQaProviderFactory.SandboxEndpoint, "offline_fixture_reader", AccountHttpHandler.TestPassword);
    }

    private static HttpClient CreateAccountClient(Guid account, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> other) =>
        new(new Handler(async (request, token) =>
        {
            var result = request.RequestUri!.AbsolutePath == "/api/accounts/full-beta"
                ? new HttpResponseMessage(HttpStatusCode.NoContent) : await SendAsync(request, token);
            if (AccountServerEndpoints.IsFullBetaBuild)
            {
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Libzora-Full-Beta")));
                result.Headers.Add("X-Libzora-Full-Beta", "1");
            }
            return result;

            Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
                req.RequestUri!.AbsolutePath == "/api/accounts/login"
            ? Task.FromResult(Reply(new AccountSessionResponse
            {
                User = new(account, "offline_fixture_reader"), Region = AccountRegion.International, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(20),
                Token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
            }))
            : other(req, ct);
        }));

    private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    public void Dispose() => TestHelpers.TryDelete(_root);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
