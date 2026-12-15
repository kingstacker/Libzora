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
    public async Task CloudMeasurementsRequireConsentExpireWithSessionAndNeverRetry()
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
        var current = await LoginAsync(accounts);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(current, Enabled(current));
        async Task Read() => Assert.Equal(OfficialCloudStorageState.Unavailable, (await accounts.GetOfficialCloudStorageAsync()).State);
        await Read();
        await Read();
        Assert.False(accounts.CloudMetricsEnabled(scope));
        Assert.False(await accounts.SetCloudMetricsAsync(scope with { SessionGeneration = null }, true, default));
        Assert.False(await accounts.SetCloudMetricsAsync(scope with { ServerUrl = "https://untrusted.invalid" }, true, default));
        Assert.False(await accounts.SetCloudMetricsAsync(scope with { Region = AccountRegion.China }, true, default));
        Assert.True(await accounts.SetCloudMetricsAsync(scope, true, default));
        await Read();
        await Read();
        await Read();
        await Read();
        Assert.Equal(6, samples.Count);
        Assert.All(samples.Take(3), item => Assert.Null(item));
        Assert.Matches("^v1;status;network;[0-9]+$", samples[3]);
        Assert.Matches("^v1;status;timeout;[0-9]+$", samples[4]);
        Assert.Matches("^v1;status;limited;[0-9]+$", samples[5]);
        Assert.False(await accounts.SetCloudMetricsAsync(scope, false, default));
        await Read();
        Assert.Null(samples.Last());
        Assert.True(await accounts.SetCloudMetricsAsync(scope, true, default));
        await Read();
        Assert.Null(samples.Last());
        await LoginAsync(accounts);
        await Read();
        Assert.False(accounts.CloudMetricsEnabled(scope));
        Assert.Null(samples.Last());
    }

    [Fact]
    public async Task RevocationDiscardsInflightEvenAfterEnablingAgain()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = CreateAccountClient(Guid.NewGuid(), async (request, _) =>
        {
            Assert.Null(Sample(request));
            entered.TrySetResult();
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var accounts = Accounts(client);
        var current = await LoginAsync(accounts);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(current, Enabled(current));
        Assert.True(await accounts.SetCloudMetricsAsync(scope, true, default));
        var first = accounts.GetOfficialCloudStorageAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(await accounts.SetCloudMetricsAsync(scope, false, default));
        Assert.True(await accounts.SetCloudMetricsAsync(scope, true, default));
        release.SetResult();
        await first;
        await accounts.GetOfficialCloudStorageAsync();
    }

    [Fact]
    public async Task DataMeasurementsAreBoundedAndSentOnlyToKnownControls()
    {
        var samples = new List<string?>();
        using var client = CreateAccountClient(Guid.NewGuid(), (request, _) =>
        {
            samples.Add(Sample(request));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var accounts = Accounts(client);
        var current = await LoginAsync(accounts);
        var scope = OfficialCloudQaObjectStore.ValidateAccount(current, Enabled(current));
        Assert.True(await accounts.SetCloudMetricsAsync(scope, true, default));
        using var download = new HttpClient(new Handler((request, _) =>
        {
            Assert.Null(Sample(request));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        for (var i = 0; i < 40; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://r2.invalid/path?credential=hidden");
            using var reply = await accounts.SendCloudDataAsync(scope, download, request, default);
        }
        using var other = await accounts.SendOfficialCloudUploadControlAsync(scope, new Uri(scope.ServerUrl),
            HttpMethod.Get, "unsupported", null, default);
        Assert.Null(Assert.Single(samples));
        for (var i = 0; i < 33; i++) await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(32, samples.Count(s => s?.StartsWith("v1;r2_get;success;") == true));
        Assert.StartsWith("v1;status;server;", samples.Last());
    }

    [Theory]
    [InlineData(10, "10", "get", 302, "success")]
    [InlineData(10.001, "25", "head", 404, "success")]
    [InlineData(25, "25", "status", 403, "denied")]
    [InlineData(501, "1000", "part", 507, "limited")]
    [InlineData(10000, "10000", "worker_put", 502, "server")]
    [InlineData(10001, "over", "r2_get", 504, "timeout")]
    [InlineData(7500, "10000", "status", 302, "other")]
    public void CloudMetricsHaveClosedWireVocabulary(double elapsed, string bucket, string operation, int status, string outcome)
    {
        Assert.Equal(bucket, AccountService.CloudTimeBucket(elapsed));
        Assert.Equal(outcome, AccountService.CloudHttpOutcome(operation, status));
    }
}
