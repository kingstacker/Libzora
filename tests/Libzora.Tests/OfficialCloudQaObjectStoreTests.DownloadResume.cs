using System.Net;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public async Task CompleteOrOversizedCheckpointRestartsWithAValidatedFullResponse(long offset)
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
        var body = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 };
        using var store = new OfficialCloudQaObjectStore(accounts, Enabled(status), Path.Combine(_root, "cache"), new(),
            downloadHandler: new Handler((request, _) =>
            {
                Assert.Null(request.Headers.Range);
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
            }));
        using var read = await store.OpenReadAsync(Key, default, offset);
        Assert.False(read.IsPartialResponse);
        Assert.Equal(body.Length, read.TotalLength);
        var downloaded = new byte[body.Length];
        await read.ResponseStream.ReadExactlyAsync(downloaded);
        Assert.Equal(body, downloaded);
    }
}
