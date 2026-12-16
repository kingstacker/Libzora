using System.Net;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    private const string SampleHeader = "X-Libzora-Sync-Metric";
    private static string? Sample(HttpRequestMessage request) =>
        request.Headers.TryGetValues(SampleHeader, out var values) ? Assert.Single(values) : null;

    [Fact]
    public async Task CloudRequestsNeverReportTimingsEvenAfterErrorsOrSessionChanges()
    {
        var samples = new List<string?>();
        using var client = CreateAccountClient(Guid.NewGuid(), (request, _) =>
        {
            samples.Add(Sample(request));
            return samples.Count switch
            {
                3 => throw new HttpRequestException("private details must not be transmitted"),
                4 => throw new TaskCanceledException("untrusted timeout detail"),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests))
            };
        });
        using var accounts = Accounts(client);
        await LoginAsync(accounts);
        for (var i = 0; i < 6; i++)
            Assert.Equal(OfficialCloudStorageState.Unavailable, (await accounts.GetOfficialCloudStorageAsync()).State);
        await LoginAsync(accounts);
        Assert.Equal(OfficialCloudStorageState.Unavailable, (await accounts.GetOfficialCloudStorageAsync()).State);
        Assert.Equal(7, samples.Count);
        Assert.All(samples, item => Assert.Null(item));
    }
}
