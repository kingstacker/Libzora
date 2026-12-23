using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class AccountSessionPersistenceTests
{
    private void ForgetProcessRevocation()
    {
        // Simulate a restart without mutating another parallel test's static state.
        var cleared = (ConcurrentDictionary<string, string>)typeof(AccountSessionStore)
            .GetField("ClearedInProcess", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        cleared.TryRemove(Path.GetFullPath(MarkerPath), out _);
    }

    private async Task SeedUnversionedSessionAsync()
    {
        _paths.EnsureDirectories();
        var clear = JsonSerializer.SerializeToUtf8Bytes(new ProtectedAccountSessionEnvelope
        {
            Version = 2, Region = AccountRegion.International, ServerUrl = AccountService.DefaultServerUrl, Session = SessionValue()
        }, AccountStorageJsonContext.Default.ProtectedAccountSessionEnvelope);
        var settings = new PersistedAccountSettings
        {
            ActiveRegion = AccountRegion.International,
            Connections = [new() { Region = AccountRegion.International, ServerUrl = AccountService.DefaultServerUrl,
                ProtectedSession = Convert.ToBase64String(_protector.Protect(clear)) }]
        };
        await File.WriteAllTextAsync(FilePath, JsonSerializer.Serialize(settings, AccountStorageJsonContext.Default.PersistedAccountSettings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOsLeasePersistsScopedRevocationAcrossRestart(bool markerObstructed)
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        var before = await File.ReadAllBytesAsync(FilePath);
        File.Delete(FilePath + ".lock");
        Directory.CreateDirectory(FilePath + ".lock");
        if (markerObstructed) Directory.CreateDirectory(MarkerPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.SignOutAsync(revokeRemote: false));
        Assert.True(accounts.HasPendingLocalClear);
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath));
        Assert.Single(Directory.GetFiles(_paths.Data, "account-session.json.international.cleared.revoked-*"));
        ForgetProcessRevocation();
        if (markerObstructed) Directory.Delete(MarkerPath);
        using var restarted = Create(http);
        Assert.False((await restarted.GetStatusAsync()).IsLoggedIn);
        Directory.Delete(FilePath + ".lock");
        Assert.True((await restarted.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase")).IsLoggedIn);
        using var fresh = Create(http);
        Assert.True((await fresh.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedUnversionedLogoutCannotMaskANewLogin(bool leaseFailure)
    {
        await SeedUnversionedSessionAsync();
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var stale = Create(http);
        Assert.True((await stale.GetStatusAsync()).IsLoggedIn);
        using var current = Create(http);
        Assert.True((await current.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase")).IsLoggedIn);
        var latest = Entry(AccountRegion.International).ToJsonString();
        if (leaseFailure)
        {
            File.Delete(FilePath + ".lock");
            Directory.CreateDirectory(FilePath + ".lock");
            await Assert.ThrowsAsync<InvalidOperationException>(() => stale.SignOutAsync(revokeRemote: false));
        }
        else await stale.SignOutAsync(revokeRemote: false);
        Assert.Equal(latest, Entry(AccountRegion.International).ToJsonString());
        using var sameProcess = Create(http);
        Assert.True((await sameProcess.GetStatusAsync()).IsLoggedIn);
        ForgetProcessRevocation();
        using var restarted = Create(http);
        Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task DelayedRevocationCannotRemoveANewerDirectoryReauthenticationAcknowledgement()
    {
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        var old = Entry(AccountRegion.International)["authenticationRevision"]!.GetValue<string>();
        Directory.CreateDirectory(MarkerPath);
        await accounts.SignOutAsync(revokeRemote: false);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        var acknowledged = await File.ReadAllTextAsync(MarkerPath + ".reauthenticated");
        var store = new AccountSessionStore(_paths, _protector);
        await Assert.ThrowsAnyAsync<IOException>(() => Task.Run(() => store.MarkCleared(AccountRegion.International, old)));
        Assert.Equal(acknowledged, await File.ReadAllTextAsync(MarkerPath + ".reauthenticated"));
        Assert.NotNull((await store.LoadAsync(default)).Connections[AccountRegion.International].Session);
    }

    [Fact]
    public async Task EmptyRevocationMarkerOnlyMatchesUnversionedAuthentication()
    {
        await SeedUnversionedSessionAsync();
        var store = new AccountSessionStore(_paths, _protector);
        store.MarkCleared(AccountRegion.International);
        ForgetProcessRevocation();
        Assert.Null((await store.LoadAsync(default)).Connections[AccountRegion.International].Session);
        using var http = new HttpClient(new Handler(request => Session(request)));
        using var current = Create(http);
        await current.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        store.MarkCleared(AccountRegion.International); // An old, delayed unversioned revocation is not a wildcard.
        Assert.NotNull((await store.LoadAsync(default)).Connections[AccountRegion.International].Session);
        ForgetProcessRevocation();
        Assert.NotNull((await store.LoadAsync(default)).Connections[AccountRegion.International].Session);
    }

    [Theory]
    [InlineData("select-current")]
    [InlineData("select-other")]
    [InlineData("refresh")]
    public async Task TemporaryKeystoreFailureReportsErrorWithoutSigningOutOrChangingSelection(string operation)
    {
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/session")
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionInfo(_user, DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International), AccountJsonContext.Default.AccountSessionInfo) }
            : Session(request)));
        using var accounts = Create(http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        await accounts.SelectRegionAsync(AccountRegion.China);
        await accounts.SignInAsync(AccountRegions.DefaultServerUrl(AccountRegion.China), _user.Username, "synthetic-passphrase");
        await accounts.SelectRegionAsync(AccountRegion.International);
        var before = await File.ReadAllBytesAsync(FilePath);
        var status = await accounts.GetStatusAsync();
        _protector.Unavailable = true;
        await Assert.ThrowsAsync<SecretStoreUnavailableException>(() => operation switch
        {
            "select-current" => accounts.SelectRegionAsync(AccountRegion.International),
            "select-other" => accounts.SelectRegionAsync(AccountRegion.China),
            _ => accounts.GetStatusAsync(validateSession: true)
        });
        Assert.Equal(status, await accounts.GetStatusAsync());
        Assert.Equal(before, await File.ReadAllBytesAsync(FilePath));
        Assert.False(accounts.HasPendingLocalClear);
        Assert.False(File.Exists(MarkerPath));
        _protector.Unavailable = false;
        Assert.True((await accounts.GetStatusAsync(validateSession: true)).IsLoggedIn);
        using var restarted = Create(http);
        Assert.True((await restarted.GetStatusAsync()).IsLoggedIn);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("logout")]
    [InlineData("login")]
    public async Task RegionalCredentialWritesPreserveTheLatestExplicitSelection(string operation)
    {
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/session")
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionInfo(_user, DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International), AccountJsonContext.Default.AccountSessionInfo) }
            : Session(request)));
        using var stale = Create(http);
        await stale.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        using var selecting = Create(http);
        await selecting.SelectRegionAsync(AccountRegion.China);
        switch (operation)
        {
            case "refresh": await stale.GetStatusAsync(validateSession: true); break;
            case "logout": await stale.SignOutAsync(revokeRemote: false); break;
            default: await stale.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase"); break;
        }
        Assert.Equal((int)AccountRegion.China, JsonNode.Parse(await File.ReadAllTextAsync(FilePath))!["activeRegion"]!.GetValue<int>());
        using var restarted = Create(http);
        var result = await restarted.GetStatusAsync();
        Assert.Equal(AccountRegion.China, result.Region);
        Assert.False(result.IsLoggedIn);
        Assert.Equal(AccountRegion.International, (await stale.SelectRegionAsync(AccountRegion.International)).Region);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmailVerificationReconcilesContentChangesWithoutRepeatingTheConsumedCode(bool duringPost)
    {
        var serverUser = _user;
        AccountService? other = null;
        var posts = 0;
        var reads = 0;
        using var http = new HttpClient(new AsyncHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/profile"))
            {
                serverUser = serverUser with { Username = "renamed_reader" };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(serverUser, AccountJsonContext.Default.AccountUser) };
            }
            if (path.EndsWith("/email/verify"))
            {
                posts++;
                if (duringPost) await other!.UpdateProfileAsync("renamed_reader", "synthetic-passphrase");
                serverUser = serverUser with { EmailVerified = true };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(serverUser, AccountJsonContext.Default.AccountUser) };
            }
            if (path.EndsWith("/session"))
            {
                reads++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new AccountSessionInfo(serverUser, DateTimeOffset.UtcNow.AddDays(7), AccountRegion.International), AccountJsonContext.Default.AccountSessionInfo) };
            }
            return Session(request, serverUser);
        }));
        using var first = Create(http);
        other = first;
        await first.SignInAsync(AccountService.DefaultServerUrl, _user.Username, "synthetic-passphrase");
        using var stale = Create(http);
        await stale.GetStatusAsync();
        if (!duringPost) await first.UpdateProfileAsync("renamed_reader", "synthetic-passphrase");
        var result = await stale.ConfirmEmailVerificationAsync("123456");
        Assert.True(result.User!.EmailVerified);
        Assert.Equal("renamed_reader", result.User.Username);
        Assert.Equal(1, posts);
        Assert.Equal(duringPost ? 1 : 0, reads);
        using var restarted = Create(http);
        Assert.True((await restarted.GetStatusAsync()).User!.EmailVerified);
    }
}
