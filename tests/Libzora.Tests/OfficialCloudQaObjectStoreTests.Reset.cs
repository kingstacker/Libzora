using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudQaObjectStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerResetNeedsNoSyncKeyAndKeepsLocalBooks(bool hasKey)
    {
        using var fixture = new ResetFixture(Path.Combine(_root, "reset"));
        var scope = await fixture.Login();
        var device = Guid.NewGuid().ToString("N");
        var legacy = new S3SyncSettingsStore(fixture.Paths, fixture.Protector);
        await legacy.SaveAsync(device, fixture.Settings(scope) with { EncryptionKey = hasKey ? "synthetic-old-key" : "" });
        var library = new SqliteBookLibraryService(fixture.Paths, new BookMetadataService());
        await library.InitializeAsync();
        var path = Path.Combine(_root, "local-reset-book.txt");
        await File.WriteAllTextAsync(path, "Synthetic local book, not personal data.");
        await library.ImportAsync([path]);
        var book = Assert.Single(await library.SearchAsync());
        var file = Assert.Single(book.Files);
        var bytes = await File.ReadAllBytesAsync(library.GetAbsoluteFilePath(file));
        var request = ResetRequest();
        var stages = new List<OfficialCloudResetStage>();
        var result = await fixture.Engine.ResetOfficialCloudAsync(scope, request,
            progress: new TestHelpers.InlineProgress<OfficialCloudResetStage>(stages.Add));
        Assert.Equal(new[] { OfficialCloudResetStage.ResettingCloud, OfficialCloudResetStage.UpdatingDevice }, stages);
        Assert.Equal(1, result.SyncGeneration);
        Assert.True(result.CleanupPending);
        var state = await fixture.Engine.LoadLocalConnectionProfileAsync(default);
        Assert.False(state.Settings.Enabled);
        Assert.False(state.LibrarySyncConfirmed);
        Assert.Equal(1, state.Settings.OfficialCloudGeneration);
        Assert.Empty(state.Settings.EncryptionKey);
        Assert.False((await fixture.Engine.LocalBackupStateAsync(default)).HasKey);
        Assert.Equal(book.Id, Assert.Single(await library.SearchAsync()).Id);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(library.GetAbsoluteFilePath(file)));
        Assert.Equal(1, fixture.ResetPosts);
        Assert.Equal(0, fixture.ObjectRequests);
        // Exact response-loss retry stays the same logical generation.
        var retry = await fixture.Engine.ResetOfficialCloudAsync(scope, request);
        Assert.Equal(result, retry);
    }

    [Theory]
    [InlineData("missing-cleanup")]
    [InlineData("wrong-generation")]
    [InlineData("wrong-id")]
    public async Task InvalidResetRepliesNeverClaimSuccessAndLeaveSyncDisabled(string reply)
    {
        using var fixture = new ResetFixture(Path.Combine(_root, reply)) { InvalidReply = reply };
        var scope = await fixture.Login();
        var device = Guid.NewGuid().ToString("N");
        await new S3SyncSettingsStore(fixture.Paths, fixture.Protector).SaveAsync(device, fixture.Settings(scope));
        var stages = new List<OfficialCloudResetStage>();
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Engine.ResetOfficialCloudAsync(scope, ResetRequest(),
            progress: new TestHelpers.InlineProgress<OfficialCloudResetStage>(stages.Add)));
        Assert.Equal(OfficialCloudResetStage.ResettingCloud, Assert.Single(stages));
        Assert.False((await fixture.Engine.LoadLocalConnectionProfileAsync(default)).Settings.Enabled);
    }

    [Fact]
    public async Task UnconfirmedForeignAndUnsupportedResetsNeverDeleteAnything()
    {
        using var fixture = new ResetFixture(Path.Combine(_root, "denied"));
        var scope = await fixture.Login();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Engine.ResetOfficialCloudAsync(scope,
            new() { RequestId = Guid.NewGuid(), CurrentPassword = "synthetic-login-password" }));
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => fixture.Engine.ResetOfficialCloudAsync(
            scope with { AccountId = Guid.NewGuid() }, ResetRequest()));
        fixture.Supported = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Engine.ResetOfficialCloudAsync(scope, ResetRequest()));
        Assert.Equal(0, fixture.ResetPosts);
        Assert.Equal(0, fixture.ObjectRequests);
    }

    [Fact]
    public async Task NormalTransferRefusesNewGenerationBeforeReadingOrUploadingObjects()
    {
        using var fixture = new ResetFixture(Path.Combine(_root, "generation"));
        var scope = await fixture.Login();
        fixture.Generation = 2;
        using var store = fixture.Factory.MakeStore(fixture.Settings(scope));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ListKeysAsync("regions/international/libzora/", default));
        Assert.Equal(0, fixture.ObjectRequests);
        var previous = fixture.Factory.BuildStorageIdentity(fixture.Settings(scope));
        Assert.NotEqual(previous, fixture.Factory.BuildStorageIdentity(fixture.Settings(scope) with { OfficialCloudGeneration = 2 }));
    }

    [Fact]
    public async Task ExplicitReconfigurationClearsOnlyLocalCloudBaselineAndKeyWithoutResettingServer()
    {
        using var fixture = new ResetFixture(Path.Combine(_root, "reconfigure"));
        var scope = await fixture.Login();
        await new S3SyncSettingsStore(fixture.Paths, fixture.Protector).SaveAsync(Guid.NewGuid().ToString("N"), fixture.Settings(scope));
        fixture.Generation = 3;
        await fixture.Engine.PrepareOfficialCloudAfterResetAsync(scope, 3, default);
        var stored = await fixture.Engine.LoadLocalConnectionProfileAsync(default);
        Assert.Equal(3, stored.Settings.OfficialCloudGeneration);
        Assert.False(stored.Settings.Enabled || stored.LibrarySyncConfirmed);
        Assert.Empty(stored.Settings.EncryptionKey);
        Assert.Equal(0, fixture.ResetPosts);
        Assert.Equal(0, fixture.ObjectRequests);
        await fixture.Engine.SaveLocalBackupAsync(scope.SessionGeneration!.Value, "synthetic-new-key", default);
        Assert.True((await fixture.Engine.LocalBackupStateAsync(default)).HasKey);
    }

    private static OfficialCloudResetRequest ResetRequest() => new()
    {
        RequestId = Guid.NewGuid(), Confirmation = OfficialCloudResetRequest.ConfirmationToken,
        CurrentPassword = "synthetic-login-password"
    };

    private sealed class ResetFixture : IDisposable
    {
        public AppPaths Paths { get; }
        public ISecretProtector Protector { get; } = new TestHelpers.PlaintextSecretProtector();
        public AccountService Accounts { get; }
        public S3SyncService Engine { get; }
        public OfficialCloudProviderFactory Factory { get; }
        public long Generation { get; set; }
        public bool Supported { get; set; } = true;
        public string? InvalidReply { get; init; }
        public int ResetPosts { get; private set; }
        public int ObjectRequests { get; private set; }
        private readonly HttpClient _http;
        private Guid _requestId;
        public ResetFixture(string path)
        {
            Paths = AccountRegionPaths.ForRegion(new(path), AccountRegion.International);
            _http = CreateAccountClient(Guid.NewGuid(), Handle);
            Accounts = ProductAccount(Paths, Protector, _http, sandbox: true);
            Factory = new(Accounts, Path.Combine(path, "cache"));
            Engine = ProductEngine(Paths, Protector, Accounts, Factory);
        }
        public async Task<AccountChangeScope> Login()
        {
            var status = await Accounts.SignInAsync(OfficialCloudEndpoints.Control(true), "offline_fixture_reader", AccountHttpHandler.TestPassword);
            return new(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
        }
        public S3SyncSettings Settings(AccountChangeScope scope) => new()
        {
            Provider = SyncProvider.OfficialCloud, Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl,
            EncryptionKey = "synthetic-old-key"
        };
        private async Task<HttpResponseMessage> Handle(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("sandbox.libzora.org", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath == "/api/cloud-sync/status")
                return Reply(new { version = 1, resetSupported = Supported, syncGeneration = Generation });
            if (request.RequestUri.AbsolutePath == "/api/cloud-sync/reset")
            {
                ResetPosts++;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.False(request.Headers.Contains("X-Libzora-Sync-Generation"));
                var text = await request.Content!.ReadAsStringAsync(token);
                Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(text), request.Content.Headers.ContentLength);
                using var json = JsonDocument.Parse(text);
                Assert.False(json.RootElement.TryGetProperty("encryptionKey", out _));
                Assert.False(json.RootElement.TryGetProperty("accountId", out _));
                var id = json.RootElement.GetProperty("requestId").GetGuid();
                if (_requestId != id) { _requestId = id; Generation++; }
                var reply = new JsonObject { ["version"] = 1, ["requestId"] = id.ToString(), ["syncGeneration"] = Generation, ["cleanupPending"] = true };
                if (InvalidReply == "missing-cleanup") reply.Remove("cleanupPending");
                if (InvalidReply == "wrong-generation") reply["syncGeneration"] = Generation + 1;
                if (InvalidReply == "wrong-id") reply["requestId"] = Guid.NewGuid().ToString();
                return Reply(reply);
            }
            ObjectRequests++;
            throw new InvalidOperationException("No object transfer is allowed in reset tests.");
        }
        public void Dispose() { Accounts.Dispose(); _http.Dispose(); }
    }
}
