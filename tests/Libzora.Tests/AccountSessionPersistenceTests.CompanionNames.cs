using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class AccountSessionPersistenceTests
{
    [Fact]
    public async Task CompanionNameChangesSendOneRoleAndRespectScopeAndServerFailures()
    {
        var names = new Dictionary<string,string> { ["cat"] = "Miso" };
        var endpointPresent = true;
        var mutations = 0;
        using var http = new HttpClient(new AsyncHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/accounts/companion-name")
            {
                mutations++;
                if (!endpointPresent) return new(HttpStatusCode.NotFound);
                var dto = await request.Content!.ReadFromJsonAsync(AccountJsonContext.Default.AccountCompanionNameUpdate);
                Assert.Equal("tree", dto!.Role);
                if (dto.Name is { } name) names[dto.Role] = name;
                else names.Remove(dto.Role);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(
                    _user with { CompanionNames = new(names) }, AccountJsonContext.Default.AccountUser) };
            }
            return Session(request, _user with { CompanionNames = new(names) });
        }));
        using var accounts = Create(http);
        var account = await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        var scope = new AccountChangeScope(_user.Id, account.Region, account.ServerUrl, account.SessionGeneration);
        var updated = await accounts.UpdateCompanionNameAsync("tree", "  小\n\t杉  ", scope);
        Assert.Equal("小 杉", updated.User!.CompanionNames!["tree"]);
        Assert.Equal("Miso", updated.User.CompanionNames["cat"]);
        endpointPresent = false;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => accounts.UpdateCompanionNameAsync("tree","Not synced",scope));
        Assert.Equal("小 杉", (await accounts.GetStatusAsync()).User!.CompanionNames!["tree"]);
        endpointPresent = true;
        Assert.False((await accounts.UpdateCompanionNameAsync("tree","  ",scope)).User!.CompanionNames!.ContainsKey("tree"));
        await accounts.SignOutAsync(revokeRemote: false);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => accounts.UpdateCompanionNameAsync("tree","Stale",scope));
        Assert.Equal(3, mutations);
    }

    [Fact]
    public async Task FreeAccountOpensItsOwnProfileStreamAndReceivesAvatarInvalidation()
    {
        var user = _user with { CompanionNames = [] };
        var paths = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Enqueue(path);
            if (path != "/api/accounts/profile-events") return Session(request, user);
            Assert.NotNull(request.Headers.Authorization);
            Assert.Equal("international", request.Headers.GetValues("X-Libzora-Region").Single());
            return new(HttpStatusCode.OK) { Content = new StringContent(
                "event: change\ndata: {\"reason\":\"avatar\",\"seq\":1}\n\n",
                System.Text.Encoding.UTF8, "text/event-stream") };
        }));
        using var accounts = Create(http);
        var status = await accounts.SignInAsync("https://profile.example.invalid", user.Username, "fixture-password");
        Assert.False(accounts.OfficialCloudProductConfigured);
        var scope = new AccountChangeScope(user.Id, status.Region, status.ServerUrl, status.SessionGeneration);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new OfficialCloudChangeListener(accounts, signal =>
        { if (signal.Reason == "avatar") received.TrySetResult(); });
        stream.Configure(true, scope, null, profileOnly: true);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(paths, path => path.StartsWith("/api/cloud-sync/"));
    }

    [Fact]
    public async Task DisposingAccountServiceStopsProfileListener()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        var accounts = Create(http);
        var status = await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        using var stream = new OfficialCloudChangeListener(accounts, _ => { });
        stream.Configure(true, new AccountChangeScope(_user.Id, status.Region, status.ServerUrl, status.SessionGeneration), null, profileOnly: true);
        Assert.True(stream.IsActive);
        accounts.Dispose();
        Assert.False(stream.IsActive);
        using var late = new OfficialCloudChangeListener(accounts, _ => { });
        late.Configure(true, new AccountChangeScope(_user.Id, status.Region, status.ServerUrl, status.SessionGeneration), null, profileOnly: true);
        Assert.False(late.IsActive);
    }

    [Fact]
    public void CompanionNamesPreserveGraphemesAndBoundUntrustedValues()
    {
        const string pig = "🐷";
        var sixteen = string.Concat(Enumerable.Repeat(pig,16));
        Assert.Equal(sixteen, CompanionNames.Normalize(sixteen+pig));
        Assert.Null(CompanionNames.Normalize(" \t\n "));
        Assert.False(CompanionNames.Valid(new Dictionary<string,string> { ["bad"] = "name" }));
        Assert.False(CompanionNames.Valid(new Dictionary<string,string> { ["tree"] = "x"+new string('\u0300',300) }));
    }
}
