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
    public async Task LegacyFreeSessionRefreshesProfileWithoutCloudAndPersistsIt()
    {
        var updated = _user with { AvatarId = "pine", CompanionNames = new() { ["tree"] = "小杉" } };
        var requests = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath.EndsWith("/session", StringComparison.Ordinal)
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionInfo(updated,
                    DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International), AccountJsonContext.Default.AccountSessionInfo) }
                : Session(request);
        }));
        using (var legacy = Create(http))
            await legacy.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "fixture-password");
        requests.Clear();
        using (var accounts = Create(http))
        {
            Assert.False(OfficialCloudChangeListener.IsAvailable(accounts));
            Assert.Null((await accounts.GetStatusAsync()).User!.CompanionNames);
            Assert.Equal(updated, (await accounts.GetStatusAsync(validateSession: true)).User);
        }
        using var restarted = Create(http);
        Assert.Equal(updated, (await restarted.GetStatusAsync()).User);
        Assert.Equal(new[] { "/api/accounts/session" }, requests);
    }

    [Fact]
    public void DisposingAccountServiceStopsOfficialCloudListener()
    {
        using var accounts = new AccountService(_paths, _protector, dataRegion: AccountRegion.International,
            officialCloudProduct: true, officialCloudProductSandbox: true);
        var scope = new AccountChangeScope(_user.Id, AccountRegion.International, "https://sandbox.example.invalid", 1);
        using var stream = new OfficialCloudChangeListener(accounts, _ => { },
            openStreamOverride: (_, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token).ContinueWith<HttpResponseMessage>(_ => new(HttpStatusCode.OK), token));
        stream.Configure(true, scope, "device-1");
        Assert.True(stream.IsActive);
        accounts.Dispose();
        Assert.False(stream.IsActive);
        using var late = new OfficialCloudChangeListener(accounts, _ => { });
        late.Configure(true, scope, "device-1");
        Assert.False(late.IsActive);
    }

    [Fact]
    public void CompanionNamesPreserveGraphemesAndZwjEmojisAndBoundUntrustedValues()
    {
        const string pig = "🐷";
        var sixteen = string.Concat(Enumerable.Repeat(pig, 16));
        Assert.Equal(sixteen, CompanionNames.Normalize(sixteen + pig));
        Assert.Equal("小猫🐈\u200D⬛", CompanionNames.Normalize("  小猫🐈\u200D⬛  "));
        Assert.Equal("👩\u200D💻", CompanionNames.Normalize("\u200D👩\u200D💻\u200D"));
        Assert.Null(CompanionNames.Normalize(" \t\n\u200D "));
        Assert.Equal("a b", CompanionNames.Normalize("a\u200B\u200Db"));
        Assert.False(CompanionNames.Valid(new Dictionary<string, string> { ["bad"] = "name" }));
        Assert.False(CompanionNames.Valid(new Dictionary<string, string> { ["tree"] = "x" + new string('\u0300', 300) }));
    }

    [Fact]
    public void AccountUserComparesCompanionNamesByContent()
    {
        var a = _user with { CompanionNames = new Dictionary<string, string> { ["tree"] = "小杉", ["cat"] = "咪咪" } };
        var b = _user with { CompanionNames = new Dictionary<string, string> { ["cat"] = "咪咪", ["tree"] = "小杉" } };
        var c = _user with { CompanionNames = new Dictionary<string, string> { ["tree"] = "大树" } };
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.NotEqual(a, _user);
    }
}
