using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class ReaderFontDownloadTests : IDisposable
{
    private readonly AppPaths _installation = new(Path.Combine(Path.GetTempPath(), "reader-fonts-" + Guid.NewGuid().ToString("N")));
    private AppPaths Library => AccountRegionPaths.ForRegion(_installation, AccountRegion.International);
    private static readonly ReaderFontCatalogEntry Font = ReaderFontCatalog.Find("zhuque-fangsong")!;
    private static bool Beta => AccountServerEndpoints.IsFullBetaBuild;
    private static string Origin => Beta ? AccountServerEndpoints.AppleStoreKitSandboxServerUrl
        : AccountServerEndpoints.InternationalDefaultServerUrl;
    private static readonly string TestTicket = new('t', 43);
    private AccountService Accounts(HttpClient client, AccountRegion region = AccountRegion.International) =>
        new(_installation, new Protector(), client, dataRegion: region, requireProductionAccounts: !Beta);

    [Fact]
    public async Task GuestInstallationIsStableAndOutsideTheLibrary()
    {
        List<string> ids = [];
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Origin + "/api/reader-fonts/downloads", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("international", request.Headers.GetValues("X-Libzora-Region").Single());
            ids.Add(request.Headers.GetValues("X-Libzora-Font-Install").Single());
            return new(HttpStatusCode.TooManyRequests);
        }));
        for (var i = 0; i < 2; i++)
        {
            using var accounts = Accounts(http);
            var fonts = new FontLibraryService(Library, accounts, http);
            await fonts.ListAsync();
            Assert.Equal(i, ids.Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        }
        Assert.Equal(ids[0], ids[1]);
        Assert.True(Guid.TryParseExact(ids[0], "N", out _));
        Assert.Empty(Directory.EnumerateFiles(Library.Fonts));
    }

    [Fact]
    public async Task NoNetworkWhenOutOfScopeAndNoCallerSpecifiedFileOrDigest()
    {
        using var http = new HttpClient(new Handler(_ => throw new Xunit.Sdk.XunitException("Unexpected request")));
        using var accounts = Accounts(http, AccountRegion.China);
        var fonts = new FontLibraryService(_installation, accounts, http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font with { FileName = "../other.ttf", Sha256 = "" }));
        Assert.Empty(await fonts.ListAsync());
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(401)]
    [InlineData(302)]
    [InlineData(200)]
    public async Task DeniedOrMalformedGrantNeverReachesWorkerOrRetriesAsGuest(int status)
    {
        var count = 0;
        using var http = new HttpClient(new Handler(_ => { count++; return new((HttpStatusCode)status) { Content = JsonContent.Create(new { ticket = "not a ticket" }) }; }));
        using var worker = new HttpClient(new Handler(_ => throw new Xunit.Sdk.XunitException("Unexpected worker request")));
        using var accounts = Accounts(http);
        var fonts = new FontLibraryService(Library, accounts, worker);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        if (status == 429) Assert.Equal(AccountService.FontLimited, error.Message);
        Assert.Equal(1, count);
        Assert.Empty(await fonts.ListAsync());
    }

    [Fact]
    public async Task AccountAuthorizationStaysOnApiAndInterruptedTransferUsesSameRequestAndNewRange()
    {
        var requests = new List<Guid>();
        var user = new AccountUser(Guid.NewGuid(), "font_reader", AppleLinked: true, HasPassword: false);
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/apple/login"))
                return Json(new AccountSessionResponse { Region = AccountRegion.International, User = user,
                    Token = new string('A', 43), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });
            Assert.Equal(Origin + "/api/reader-fonts/downloads", request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = request.Content!.ReadFromJsonAsync(ReaderFontJsonContext.Default.ReaderFontRequest).GetAwaiter().GetResult()!;
            Assert.Equal(Font.Id, body.FontId);
            requests.Add(body.RequestId);
            return Json(new { ticket = TestTicket });
        }));
        using var worker = new HttpClient(new Handler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("X-Libzora-Font-Install"));
            Assert.Equal(TestTicket, request.Headers.GetValues("X-Libzora-Font-Ticket").Single());
            Assert.Equal((Beta ? "https://fonts-beta.libzora.org" : "https://fonts.libzora.org") + "/v1/fonts/zhuque-fangsong",
                request.RequestUri!.AbsoluteUri);
            if (requests.Count == 1)
            {
                Assert.Null(request.Headers.Range);
                var prefix = new ByteArrayContent([1, 2, 3]);
                prefix.Headers.ContentLength = Font.Bytes;
                return new(HttpStatusCode.OK) { Content = prefix };
            }
            Assert.Equal("bytes=3-", request.Headers.Range?.ToString());
            var invalid = new ByteArrayContent(new byte[Font.Bytes - 3]);
            invalid.Headers.ContentRange = new ContentRangeHeaderValue(3, Font.Bytes - 1, Font.Bytes);
            return new(HttpStatusCode.PartialContent) { Content = invalid };
        }));
        using var accounts = Accounts(http);
        await accounts.SignInWithAppleAsync(Origin, new AppleSignInCredential { IdentityToken = "fixture", AuthorizationCode = "fixture", Nonce = "fixture" });
        var fonts = new FontLibraryService(Library, accounts, worker);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        Assert.Contains("校验", failure.Message);
        Assert.Equal(2, requests.Count);
        Assert.Equal(requests[0], requests[1]);
        Assert.Empty(Directory.EnumerateFiles(Library.ReaderCache, "*.part", SearchOption.AllDirectories));
        Assert.Empty(await fonts.ListAsync());
    }

    [Fact]
    public async Task WorkerConnectionFailureReusesRequestAndDoesNotExposeDetails()
    {
        List<Guid> ids = [];
        using var api = new HttpClient(new Handler(request =>
        {
            var body = request.Content!.ReadFromJsonAsync(ReaderFontJsonContext.Default.ReaderFontRequest).GetAwaiter().GetResult()!;
            ids.Add(body.RequestId);
            return Json(new { ticket = TestTicket });
        }));
        using var worker = new HttpClient(new Handler(_ => throw new HttpRequestException("private transport detail")));
        using var accounts = Accounts(api);
        var fonts = new FontLibraryService(Library, accounts, worker);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        Assert.DoesNotContain("private", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fonts.InstallCatalogAsync(Font));
        Assert.Equal(2, ids.Count);
        Assert.Equal(ids[0], ids[1]);
    }

    [Fact]
    public async Task RangeMustMatchAndFullResponseReplacesPrefix()
    {
        Library.EnsureDirectories();
        var part = Path.Combine(Library.ReaderCache, "sample.part");
        await File.WriteAllBytesAsync(part, [1, 2]);
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([3, 4]) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(1, 2, 4);
        await Assert.ThrowsAsync<InvalidDataException>(() => FontLibraryService.CopyFontAsync(response, part, 4, 2, null, default));
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 3, 4);
        await FontLibraryService.CopyFontAsync(response, part, 4, 2, null, default);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(part));
        using var replacement = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([5, 6, 7, 8]) };
        await FontLibraryService.CopyFontAsync(replacement, part, 4, 2, null, default);
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, await File.ReadAllBytesAsync(part));
    }

    [Fact]
    public async Task AlreadyInstalledFontDoesNotNeedAnAccountOrNetwork()
    {
        Library.EnsureDirectories();
        var item = new ManagedFont(Font.Id, Font.DisplayName, "catalog:" + Font.Id, "sample.ttf", DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(Path.Combine(Library.Fonts, "manifest.json"), JsonSerializer.Serialize(new[] { item }));
        await File.WriteAllBytesAsync(Path.Combine(Library.Fonts, item.RelativePath), [1]);
        var fonts = new FontLibraryService(Library);
        Assert.Equal(item.Id, (await fonts.InstallCatalogAsync(Font)).Id);
        await fonts.RemoveAsync(item.Id);
        Assert.Empty(await fonts.ListAsync());
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var control = request.RequestUri!.AbsoluteUri.StartsWith(Origin + "/", StringComparison.Ordinal);
            const string marker = "X-Libzora-Full-Beta";
            Assert.Equal(Beta && control, request.Headers.Contains(marker));
            var response = Beta && request.RequestUri.AbsolutePath == "/api/accounts/full-beta"
                ? new HttpResponseMessage(HttpStatusCode.NoContent) : send(request);
            if (Beta && control) response.Headers.Add(marker, "1");
            return Task.FromResult(response);
        }
    }
    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }
    public void Dispose()
    {
        if (Directory.Exists(_installation.Root)) Directory.Delete(_installation.Root, recursive: true);
    }
}
