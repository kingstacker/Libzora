using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    [Fact]
    public async Task ResumeSurvivesAmbiguousFailureAndFollowsServerGrantedExport()
    {
        var origin = OfficialCloudEndpoints.Control(sandbox: true);
        var cutoff = DateTimeOffset.UtcNow.AddHours(1);
        var scopeWindow = new CloudExportWindow(cutoff, true);
        var observations = new List<RetainedCloudExportRequest>();
        var firstServerId = Guid.NewGuid(); // Simulate an existing job on the same account's other device.
        var addedServerId = Guid.NewGuid();
        var export = Guid.NewGuid();
        using var client = CreateAccountClient(Guid.NewGuid(), async (request, token) =>
        {
            Assert.Equal(origin, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal("international", Assert.Single(request.Headers.GetValues("X-Libzora-Region")));
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Libzora-Retention-Export")));
                Assert.Equal(export.ToString("D"), Assert.Single(request.Headers.GetValues("X-Libzora-Retention-Export-Id")));
                return new(HttpStatusCode.OK);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.False(request.Headers.Contains("X-Libzora-Retention-Export-Id"));
            var dto = (await request.Content!.ReadFromJsonAsync(
                RetainedCloudExportJsonContext.Default.RetainedCloudExportRequest, token))!;
            observations.Add(dto);
            if (observations.Count == 1) throw new HttpRequestException("Synthetic response loss.");
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    exportId = export, accessUntil = cutoff,
                    requestId = observations.Count >= 3 ? addedServerId : firstServerId
                })
            };
        });
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), client,
            dataRegion: AccountRegion.International, defaultServerUrl: _ => origin,
            officialCloudProduct: true, officialCloudProductSandbox: true);
        var signed = await accounts.SignInAsync(origin, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var scope = new AccountChangeScope(signed.User!.Id, signed.Region, signed.ServerUrl, signed.SessionGeneration);
        await Assert.ThrowsAsync<HttpRequestException>(() => accounts.BeginRetainedCloudExportAsync(scope, scopeWindow, default));
        var resumed = await accounts.BeginRetainedCloudExportAsync(scope, scopeWindow, default);
        Assert.Equal(observations[0], observations[1]);
        Assert.True(observations[1].ResumeExisting);
        Assert.Equal(export, resumed.ExportId);
        Assert.Equal(cutoff, resumed.AccessUntil);
        await accounts.BeginRetainedCloudExportAsync(scope, scopeWindow, default);
        Assert.Equal(new(firstServerId, true), observations[2]);
        await accounts.BeginRetainedCloudExportAsync(scope, scopeWindow, default);
        Assert.Equal(new(addedServerId, true), observations[3]);
        using var listing = await accounts.SendOfficialCloudUploadControlAsync(scope, new Uri(origin + "/"),
            HttpMethod.Get, "objects?prefix=fixture", null, default,
            retentionExport: true, retainedExportId: export);
        Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.SendOfficialCloudUploadControlAsync(scope,
            new Uri(origin + "/"), HttpMethod.Get, "objects?prefix=fixture", null, default,
            retentionExport: false, retainedExportId: export));
    }
}
