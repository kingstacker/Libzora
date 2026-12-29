using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed partial class OfficialCloudWorkerUploadTests : IDisposable
{
    private const string Api = "api.libzora.org";
    private const string Edge = "uploads.libzora.org";
    private const string Passphrase = "synthetic-worker-upload-passphrase";
    private const string SnapshotDevice = "c1f937b94fe04989848133e22cbc2c42b";
    private const string SnapshotKey = "libzora/devices/" + SnapshotDevice + "/snapshot.bin";
    private readonly string _path = TestHelpers.CreateTempDirectory();

    [Theory]
    [InlineData(1, 1)]
    [InlineData(32 * 1024 * 1024, 1)]
    [InlineData(32 * 1024 * 1024 + 1, 2)]
    [InlineData(1_000_000_000, 30)]
    public void CiphertextUsesFixedPartThreshold(long bytes, int count) =>
        Assert.Equal(count, OfficialCloudWorkerUpload.PartCount(bytes));

    [Fact]
    public async Task ExistingSyncSnapshotIsEncryptedBeforeUploadAndPublishedOnlyByControlPlane()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var engine = Engine();
        var snapshot = new S3SyncSnapshot { DeviceId = SnapshotDevice };
        var id = await engine.StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), snapshot, null, default);
        var spool = Checkpoint(id);
        var original = await File.ReadAllBytesAsync(Path.Combine(spool, "ciphertext.bin"));
        Assert.True(original.AsSpan().StartsWith("LIBZORA-SYNC1"u8));
        var manifest = await File.ReadAllTextAsync(Path.Combine(spool, "resume.json"));
        foreach (var forbidden in new[] { SnapshotKey, Passphrase, Api, Edge, _path, fake.Token }) Assert.DoesNotContain(forbidden, manifest);
        Assert.Empty(fake.WorkerParts);

        await transfer.CommitAsync(scope, id, SnapshotKey, createOnly: true, ifMatch: null, default);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.Equal(1, fake.CapabilityCalls);
        Assert.Equal(0, fake.StatusCalls);
        Assert.Single(fake.WorkerParts);
        Assert.Equal(SHA256.HashData(original), fake.PartDigests[1]);
        Assert.False(File.Exists(Path.Combine(spool, "resume.json")));
        Assert.False(File.Exists(Path.Combine(spool, "ciphertext.bin")));
    }

    [Fact]
    public async Task SnapshotReferencesAreRegisteredForServerUploadBeforePublishing()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var calls = new List<(Guid UploadId, int CompleteCalls)>();
        await transfer.CommitAsync(scope, id, SnapshotKey, true, null, default, (uploadId, _) =>
        {
            calls.Add((uploadId, fake.CompleteCalls));
            return Task.CompletedTask;
        });
        var call = Assert.Single(calls);
        Assert.Equal(fake.UploadId, call.UploadId);
        Assert.NotEqual(id, call.UploadId);
        Assert.Equal(0, call.CompleteCalls);
        Assert.Equal(1, fake.CompleteCalls);
    }

    [Fact]
    public async Task AccountScopeAndServerCapabilityAreRequiredBeforeIssuingAnyUploadTicket()
    {
        using var fake = new FakeCloud { AdvertiseWorker = false };
        using var accounts = NewAccounts(fake);
        Assert.Throws<InvalidOperationException>(() => new OfficialCloudWorkerUpload(accounts, _path));
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var unrelated = scope with { AccountId = Guid.NewGuid() };
        await Assert.ThrowsAsync<SyncAuthExpiredException>(() => transfer.CommitAsync(unrelated, id, SnapshotKey, true, null, default));
        Assert.Equal(0, fake.CapabilityCalls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(0, fake.PartRequests);
    }

    [Theory]
    [InlineData("wrong-route")]
    [InlineData("redirect")]
    [InlineData("injected-header")]
    [InlineData("retouched-ciphertext")]
    [InlineData("enabled-wrong-host")]
    public async Task MalformedGrantOrMutatedCiphertextCannotBePublished(string mode)
    {
        using var fake = new FakeCloud { Fault = mode };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        if (mode == "retouched-ciphertext")
        {
            var local = Path.Combine(Checkpoint(id), "ciphertext.bin");
            var bytes = await File.ReadAllBytesAsync(local);
            bytes[^1] ^= 1;
            await File.WriteAllBytesAsync(local, bytes);
        }
        var failure = await Record.ExceptionAsync(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.NotNull(failure);
        Assert.DoesNotContain("synthetic-edge-ticket", failure.Message);
        Assert.DoesNotContain(_path, failure.Message);
        Assert.Equal(0, fake.CompleteCalls);
        Assert.Equal(mode == "redirect" ? 1 : 0, fake.WorkerParts.Count);
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
    }

    [Fact]
    public async Task ARealPaddedChunkedBookResumesOnlyUnconfirmedPartsAfterCancellationAcrossTransportInstances()
    {
        using var fake = new FakeCloud { PauseSecond = true };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        var engine = Engine();
        var settings = Settings();
        var plaintext = new byte[OfficialCloudWorkerUpload.PartBytes + 19]; // Padme ensures >32 MiB ciphertext.
        var plaintextDigest = Convert.ToHexString(SHA256.HashData(plaintext));
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(S3SyncService).GetMethod("InitializeBlobNamingSession", hidden)!
            .Invoke(engine, [settings, new S3SyncState(), Array.Empty<S3SyncSnapshot>(), true]);
        var key = (string)typeof(S3SyncService).GetMethod("BlobKey", hidden)!.Invoke(engine, [settings, plaintextDigest])!;
        Assert.DoesNotContain(plaintextDigest, key, StringComparison.OrdinalIgnoreCase);
        using var input = new MemoryStream(plaintext, writable: false);
        Guid id;
        byte[] staged;
        using (var first = Transfer(accounts, fake))
        using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            id = await engine.StageOfficialCloudBookAsync(first, scope, settings, plaintextDigest, input, cancel.Token);
            staged = await File.ReadAllBytesAsync(Path.Combine(Checkpoint(id), "ciphertext.bin"), cancel.Token);
            Assert.True(staged.AsSpan().StartsWith("LIBZORA-SYNC3"u8));
            var uploading = first.CommitAsync(scope, id, key, true, null, cancel.Token);
            await fake.FirstAck.Task.WaitAsync(cancel.Token);
            await fake.SecondReached.Task.WaitAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await uploading);
        }
        Assert.Equal(0, fake.CompleteCalls);
        Assert.True(fake.PeakWorkerCalls <= 2);
        Assert.Contains(2, fake.WorkerParts);
        Assert.Single(fake.PartDigests);

        fake.PauseSecond = false;
        using var second = Transfer(accounts, fake);
        await second.CommitAsync(scope, id, key, true, null, default);
        Assert.Equal([1, 2, 2], fake.WorkerParts.OrderBy(x => x).ToArray());
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.Equal(SHA256.HashData(staged.AsSpan(0, OfficialCloudWorkerUpload.PartBytes)), fake.PartDigests[1]);
        Assert.Equal(SHA256.HashData(staged.AsSpan(OfficialCloudWorkerUpload.PartBytes)), fake.PartDigests[2]);

        using var reconstructed = new MemoryStream(staged, false);
        var restored = Path.Combine(_path, "restored-book.bin");
        await (Task)typeof(S3SyncService).GetMethod("DecryptBlobToPathAsync", hidden)!
            .Invoke(engine, [reconstructed, restored, Passphrase, CancellationToken.None])!;
        Assert.Equal(plaintextDigest, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(restored))));
    }

    [Fact]
    public async Task WorkerRateLimitDoesNotRetryBeforeRetryAfterAndKeepsTheCiphertext()
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        var error = await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(TimeSpan.FromSeconds(42), error.RetryAfter);
        Assert.Single(fake.WorkerParts);
        Assert.Equal(0, fake.CompleteCalls);

        fake.Fault = null;
        await transfer.AbortAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(1, fake.AbortCalls);
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("retired")]
    [InlineData("missing")]
    public async Task DefinitivelyTerminatedUploadDiscardsOnlyItsOwnCheckpoint(string state)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        fake.Fault = state;
        await Assert.ThrowsAsync<CloudUploadTerminatedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
        Assert.Equal(0, fake.AbortCalls); // Server physical-debt and cleanup rules remain untouched.
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("retired")]
    [InlineData("missing")]
    public async Task ImmutableBlobRestartsWithNewOperationAfterTerminalCheckpoint(string state)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = AccountRegion.International, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var key = "regions/international/libzora/objects/encrypted/" + new string('a', 64) + "/" + new string('b', 64);
        var ciphertext = new byte[64];
        "LIBZORA-SYNC1"u8.CopyTo(ciphertext);
        OfficialCloudQaObjectStore Store() => new(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        using (var first = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await Assert.ThrowsAsync<SyncRateLimitedException>(() => PutFixtureAsync(first, key, input));
        fake.Fault = state;
        using (var second = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await PutFixtureAsync(second, key, input);
        Assert.Equal(2, fake.InitCalls);
        Assert.Equal(2, fake.Operations.Distinct().Count());
        Assert.Equal(1, fake.CompleteCalls);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("expired_completing")]
    [InlineData("retired")]
    [InlineData("missing")]
    [InlineData("status_ready")]
    public async Task AbortDiscardsTerminalCheckpointWithoutCancellingRemoteUpload(string state)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var engine = Engine();
        var id = await engine.StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        var other = await engine.StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        fake.Fault = state;
        await transfer.AbortAsync(scope, id, SnapshotKey, true, null, default);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(0, fake.AbortCalls);
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
        Assert.False(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
        Assert.True(File.Exists(Path.Combine(Checkpoint(other), "ciphertext.bin")));
    }

    [Theory]
    [InlineData("status_throttle")]
    [InlineData("status_unauthorized")]
    [InlineData("status_failure")]
    public async Task AbortPreservesCheckpointWhenStatusCannotBeVerified(string state)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        fake.Fault = state;
        await Assert.ThrowsAnyAsync<Exception>(() => transfer.AbortAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(0, fake.AbortCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
    }

    [Fact]
    public async Task AbortPreservesActiveCompletionAndHonorsServerRetryAfter()
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        fake.Fault = "active_completing";
        var error = await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.AbortAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(TimeSpan.FromSeconds(2), error.RetryAfter);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(1, fake.AbortCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "resume.json")));
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
    }

    [Fact]
    public async Task SnapshotRestartsAfterExpiredCompletionWithoutCancellingRemoteUpload()
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var ciphertext = new byte[64];
        "LIBZORA-SYNC1"u8.CopyTo(ciphertext);
        OfficialCloudQaObjectStore Store() => new(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        const string snapshotKey = "regions/international/" + SnapshotKey;
        using (var first = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await Assert.ThrowsAsync<SyncRateLimitedException>(() => PutFixtureAsync(first, snapshotKey, input));
        fake.Fault = "expired_completing";
        using (var second = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await PutFixtureAsync(second, snapshotKey, input);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(2, fake.InitCalls);
        Assert.Equal(2, fake.Operations.Distinct().Count());
        Assert.Equal(1, fake.CompleteCalls);
    }

    [Fact]
    public async Task SnapshotRechecksVersionWhenPreviousUploadPublishesDuringAbort()
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var ciphertext = new byte[64]; "LIBZORA-SYNC1"u8.CopyTo(ciphertext);
        OfficialCloudQaObjectStore Store() => new(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        const string snapshotKey = "regions/international/" + SnapshotKey;
        using (var first = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await Assert.ThrowsAsync<SyncRateLimitedException>(() => PutFixtureAsync(first, snapshotKey, input));
        fake.Fault = "status_publishes";
        using (var second = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await PutFixtureAsync(second, snapshotKey, input);
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(2, fake.InitCalls);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.False(fake.LastCreateOnly);
        Assert.NotNull(fake.LastIfMatch);
    }

    [Fact]
    public async Task SnapshotRetryRejectsADifferentWritersPublishedVersion()
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = scope.Region, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var ciphertext = new byte[64]; "LIBZORA-SYNC1"u8.CopyTo(ciphertext);
        OfficialCloudQaObjectStore Store() => new(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        const string key = "regions/international/" + SnapshotKey;
        using (var first = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await Assert.ThrowsAsync<SyncRateLimitedException>(() => PutFixtureAsync(first, key, input));
        fake.Fault = "status_other_publishes";
        using (var retry = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await Assert.ThrowsAsync<IOException>(() => PutFixtureAsync(retry, key, input));
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(0, fake.CompleteCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalExpiryWithoutServerConfirmationCannotDiscardAnActiveCompletion(bool hasDate)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.CommitAsync(scope, id, SnapshotKey, true, null, default));
        fake.Fault = hasDate ? "status_clock_ahead" : "status_no_date";
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => transfer.AbortAsync(scope, id, SnapshotKey, true, null, default));
        Assert.Equal(1, fake.AbortCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(id), "ciphertext.bin")));
    }

    [Fact]
    public async Task EmptyOperationDirectoriesCannotHideAResumableCheckpoint()
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake);
        var scope = await LoginAsync(accounts);
        var spool = Path.Combine(_path, "cache", "official-cloud-uploads-v1");
        Directory.CreateDirectory(spool);
        for (var index = 0; index < 600; index++)
            Directory.CreateDirectory(Path.Combine(spool, Guid.NewGuid().ToString("N")));
        using var transfer = Transfer(accounts, fake);
        var id = await Engine().StageOfficialCloudSnapshotAsync(transfer, scope, Settings(), new() { DeviceId = SnapshotDevice }, null, default);
        Assert.Equal(id, await transfer.FindCheckpointAsync(scope, SnapshotKey, true, null, default));
    }

    [Theory]
    [InlineData("abort_missing")]
    [InlineData("abort_ready")]
    public async Task SnapshotRestartsWithNewOperationAfterOldUploadWasPurgedOrPublished(string state)
    {
        using var fake = new FakeCloud { Fault = "throttle" };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var settings = Settings() with { Enabled = true, ProviderChosenByUser = true,
            AccountRegion = AccountRegion.International, AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl };
        var ciphertext = new byte[64];
        "LIBZORA-SYNC1"u8.CopyTo(ciphertext);
        OfficialCloudQaObjectStore Store() => new(accounts, settings, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);
        const string snapshotKey = "regions/international/libzora/devices/" + SnapshotDevice + "/snapshot.bin";
        using (var first = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await Assert.ThrowsAsync<SyncRateLimitedException>(() => PutFixtureAsync(first, snapshotKey, input));
        fake.Fault = state;
        using (var second = Store())
        using (var input = new MemoryStream(ciphertext, false))
            await PutFixtureAsync(second, snapshotKey, input);
        Assert.Equal(1, fake.AbortCalls);
        Assert.Equal(2, fake.InitCalls);
        Assert.Equal(2, fake.Operations.Distinct().Count());
        Assert.Equal(1, fake.CompleteCalls);
    }

    private string Checkpoint(Guid id) => Path.Combine(_path, "cache", "official-cloud-uploads-v1", id.ToString("N"));
    private S3SyncService Engine() => new(new AppPaths(_path), new TestHelpers.PlaintextSecretProtector());
    private static S3SyncSettings Settings() => new() { EncryptionKey = Passphrase };
    private AccountService NewAccounts(FakeCloud fake, bool product = false)
    {
        fake.Product = product;
        return new(new AppPaths(_path), new TestHelpers.PlaintextSecretProtector(), fake.AccountClient,
            dataRegion: AccountRegion.International, officialCloudProduct: product);
    }

    private static async Task PutFixtureAsync(OfficialCloudQaObjectStore store, string key, Stream input)
    {
        if (key.EndsWith("/snapshot.bin", StringComparison.Ordinal))
        {
            if (store.DeltaProtocol != 7) await store.VerifyReadyAsync(default);
            store.SetDeltaCommit(key, Guid.NewGuid().ToString("N"));
            await store.SetSnapshotReferencesAsync(key, [], [], true, default);
        }
        await store.PutAsync(key, input, "application/octet-stream", default);
    }

    private OfficialCloudWorkerUpload Transfer(AccountService accounts, FakeCloud fake) =>
        new(accounts, Path.Combine(_path, "cache"), explicitEnable: true, offlineWorker: fake.NewEdgeHandler());

    private static async Task<AccountChangeScope> LoginAsync(AccountService accounts)
    {
        await accounts.SelectRegionAsync(AccountRegion.International);
        var status = await accounts.SignInAsync("https://" + Api, "offline_fixture_reader", AccountHttpHandler.TestPassword);
        return new(status.User!.Id, status.Region, status.ServerUrl, status.SessionGeneration);
    }

    public void Dispose() => TestHelpers.TryDelete(_path);

    private sealed class FakeCloud : IDisposable
    {
        private readonly Guid _account = Guid.NewGuid();
        private readonly Guid _upload = Guid.NewGuid();
        private Guid _etag;
        public Guid UploadId => _upload;
        public string Token { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
        public HttpClient AccountClient { get; }
        public bool Product { get; set; }
        public bool AdvertiseWorker { get; init; } = true;
        public string? Fault { get; set; }
        public bool PauseSecond { get; set; }
        public Func<string, string?, HttpResponseMessage?>? OnControl { get; set; }
        public bool PreservePendingInitialization { get; init; }
        public bool HonorRequestedPartBytes { get; init; }
        public int? LastRequestedPartBytes { get; private set; }
        private int _partBytes = OfficialCloudWorkerUpload.PartBytes;
        private Guid? _pendingOperation;
        public TaskCompletionSource FirstAck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<int, byte[]> PartDigests { get; } = new();
        public ConcurrentQueue<int> WorkerParts { get; } = new();
        private int _active, _peak;
        public int PeakWorkerCalls => _peak;
        public int InitCalls, CompleteCalls, AbortCalls, CapabilityCalls, PartRequests, StatusCalls, HeadCalls, ListCalls, ObjectReadCalls;
        public bool LastCreateOnly;
        public string? LastIfMatch;
        public string? ListedKey;
        public bool InlineFirstPart;
        public object[]? PrefetchedDeviceSnapshots;
        public List<Guid> Operations { get; } = [];
        private long _bytes;
        private bool _ready;

        internal FakeCloud()
        {
            _etag = _upload;
            AccountClient = new(new Handler(ControlAsync));
        }
        internal HttpMessageHandler NewEdgeHandler() => new Handler(EdgeAsync);
        public void Dispose() => AccountClient.Dispose();

        private async Task<HttpResponseMessage> ControlAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(Api, request.RequestUri!.Host);
            Assert.False(request.Headers.Contains("X-Libzora-Upload-Ticket"));
            if (request.RequestUri.AbsolutePath == "/api/accounts/login")
                return Reply(new AccountSessionResponse
                {
                    User = new AccountUser(_account, "offline_fixture_reader"),
                    Region = AccountRegion.International,
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    Token = Token
                });
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            if (request.Content is not null)
            {
                Assert.Equal("application/json", request.Content.Headers.ContentType!.MediaType);
                Assert.Equal((await request.Content.ReadAsByteArrayAsync(token)).LongLength, request.Content.Headers.ContentLength);
                Assert.InRange(request.Content.Headers.ContentLength!.Value, 1, 4096);
                Assert.Empty(request.Content.Headers.ContentEncoding);
                Assert.False(request.Headers.TransferEncodingChunked ?? false);
            }
            if (OnControl is { } intercept && intercept(request.RequestUri.AbsolutePath,
                    request.Content is null ? null : await request.Content.ReadAsStringAsync(token)) is { } reply)
                return reply;
            switch (request.RequestUri.AbsolutePath)
            {
                case "/api/cloud-sync/status":
                    CapabilityCalls++;
                    return Reply(new { version = 1, deltaProtocol = Product ? 7 : 0, deltaCursor = 0, safeReclamationVersion = 1, uploadEnabled = AdvertiseWorker, uploadTransport = "worker",
                        uploadHost = Fault == "enabled-wrong-host" ? "uploads.legacy.example.invalid" : Edge,
                        maxObjectBytes = 1_000_000_000, quotaBytes = 500_000_000, usedBytes = 0, pendingBytes = 0,
                        plan = "cloud", hasHistory = true, expiresAt = DateTimeOffset.UtcNow.AddHours(1),
                        deviceSnapshots = request.RequestUri.Query.Contains("includeDeviceSnapshots=1", StringComparison.Ordinal)
                            ? PrefetchedDeviceSnapshots : null });
                case "/api/cloud-sync/objects":
                    ListCalls++;
                    return Reply(new
                    {
                        objects = ListedKey is not null && _ready
                            ? new object[] { new { key = ListedKey, bytes = _bytes, modifiedAt = DateTimeOffset.UtcNow, eTag = $"\"{_etag:N}\"" } }
                            : Array.Empty<object>(),
                        nextCursor = (string?)null
                    });
                case "/api/cloud-sync/object":
                    if (request.Method == HttpMethod.Get) ObjectReadCalls++;
                    else HeadCalls++;
                    if (!_ready) return new(HttpStatusCode.NotFound);
                    var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                    head.Content.Headers.ContentLength = _bytes;
                    head.Headers.Add("X-Libzora-Object-Length", _bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    head.Headers.ETag = new($"\"{_etag:N}\"");
                    return head;
                case "/api/cloud-sync/uploads/references": return new(HttpStatusCode.NoContent);
                case "/api/cloud-sync/uploads/init":
                    InitCalls++;
                    if (Fault == "create-conflict") return new(HttpStatusCode.PreconditionFailed);
                    if (Fault is "init-throttle" or "init-failure" or "init-unauthorized")
                    {
                        var failure = new HttpResponseMessage(Fault == "init-throttle" ? HttpStatusCode.TooManyRequests
                            : Fault == "init-failure" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Unauthorized);
                        if (Fault == "init-throttle") failure.Headers.RetryAfter = new(TimeSpan.FromSeconds(42));
                        return failure;
                    }
                    if (Fault == "init-malformed") return Reply(new { transport = "worker" });
                    bool requestedInlineFirstPart;
                    using (var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    {
                        LastCreateOnly = doc.RootElement.GetProperty("createOnly").GetBoolean();
                        var hasPartBytes = doc.RootElement.TryGetProperty("partBytes", out var requestedPartBytes)
                            && requestedPartBytes.ValueKind == JsonValueKind.Number;
                        requestedInlineFirstPart = doc.RootElement.TryGetProperty("includeFirstPart", out var inlineEl)
                            && inlineEl.ValueKind == JsonValueKind.True;
                        Assert.Equal((LastCreateOnly ? 4 : 5) + (hasPartBytes ? 1 : 0) + (requestedInlineFirstPart ? 1 : 0),
                            doc.RootElement.EnumerateObject().Count());
                        if (hasPartBytes)
                        {
                            LastRequestedPartBytes = requestedPartBytes.GetInt32();
                            if (HonorRequestedPartBytes && OfficialCloudWorkerUpload.IsValidPartBytes(LastRequestedPartBytes.Value))
                                _partBytes = LastRequestedPartBytes.Value;
                        }
                        LastIfMatch = doc.RootElement.TryGetProperty("ifMatch", out var condition) && condition.ValueKind == JsonValueKind.String
                            ? condition.GetString() : null;
                        if (!LastCreateOnly) Assert.Equal($"\"{_etag:N}\"", LastIfMatch);
                        var operation = doc.RootElement.GetProperty("operationId").GetGuid();
                        Operations.Add(operation);
                        if (PreservePendingInitialization && _pendingOperation is { } previous && previous != operation && !_ready)
                        {
                            var busy = new HttpResponseMessage(HttpStatusCode.Conflict);
                            busy.Headers.Add("X-Libzora-Error", "cloud_object_busy");
                            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
                            return busy;
                        }
                        if (_pendingOperation != operation) _ready = false;
                        _pendingOperation = operation;
                        _bytes = doc.RootElement.GetProperty("bytes").GetInt64();
                    }
                    if (Fault == "lost-init") { Fault = null; throw new HttpRequestException("Synthetic lost initialization reply."); }
                    if (Fault == "init-ready")
                    {
                        _ready = true;
                        Fault = "status_ready";
                        var published = Status();
                        Fault = null;
                        return published;
                    }
                    if (Fault == "init-expired")
                    {
                        _pendingOperation = null;
                        Fault = null;
                        return Reply(new { uploadId = _upload, transport = "worker", partBytes = OfficialCloudWorkerUpload.PartBytes,
                            partCount = OfficialCloudWorkerUpload.PartCount(_bytes), bytes = _bytes, state = "pending",
                            expiresAt = DateTimeOffset.UtcNow.AddMinutes(-1), completeBy = DateTimeOffset.UtcNow.AddMinutes(-1),
                            completedParts = Array.Empty<int>() });
                    }
                    return Status(includeFirstPart: InlineFirstPart && requestedInlineFirstPart);
                case "/api/cloud-sync/uploads/status":
                    StatusCalls++;
                    Assert.Equal("?uploadId=" + _upload.ToString("D"), request.RequestUri.Query);
                    if (Fault is "expired" or "expired_completing" or "retired" or "missing")
                    {
                        var state = Fault;
                        Fault = null;
                        if (state == "missing") return new(HttpStatusCode.NotFound);
                        return Reply(new { uploadId = _upload, transport = "worker", partBytes = OfficialCloudWorkerUpload.PartBytes,
                            partCount = OfficialCloudWorkerUpload.PartCount(_bytes), bytes = _bytes,
                            state = state == "retired" ? "retired" : state == "expired_completing" ? "completing" : "pending",
                            expiresAt = DateTimeOffset.UtcNow.AddMinutes(-1), completeBy = DateTimeOffset.UtcNow.AddMinutes(-1),
                            completedParts = PartDigests.Keys.OrderBy(x => x).ToArray() });
                    }
                    if (Fault is "status_publishes" or "status_other_publishes")
                    {
                        if (Fault == "status_other_publishes") _etag = Guid.NewGuid();
                        Fault = "status_ready";
                        _ready = true;
                        var published = Status();
                        Fault = null;
                        return published;
                    }
                    if (Fault is "status_clock_ahead" or "status_no_date")
                    {
                        var active = Reply(new { uploadId = _upload, transport = "worker", partBytes = OfficialCloudWorkerUpload.PartBytes,
                            partCount = OfficialCloudWorkerUpload.PartCount(_bytes), bytes = _bytes, state = "completing",
                            expiresAt = DateTimeOffset.UtcNow.AddMinutes(1), completeBy = DateTimeOffset.UtcNow.AddMinutes(-1),
                            completedParts = Enumerable.Range(1, OfficialCloudWorkerUpload.PartCount(_bytes)).ToArray() });
                        active.Headers.Date = Fault == "status_no_date" ? null : DateTimeOffset.UtcNow.AddMinutes(-5);
                        return active;
                    }
                    if (Fault == "status_throttle")
                    {
                        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(42));
                        return limited;
                    }
                    if (Fault == "status_unauthorized") return new(HttpStatusCode.Unauthorized);
                    if (Fault == "status_failure") return new(HttpStatusCode.ServiceUnavailable);
                    return Status();
                case "/api/cloud-sync/uploads/part":
                    Interlocked.Increment(ref PartRequests);
                    using (var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    {
                        Assert.Equal(_upload, doc.RootElement.GetProperty("uploadId").GetGuid());
                        var part = doc.RootElement.GetProperty("partNumber").GetInt32();
                        var offset = (part - 1L) * _partBytes;
                        var bytes = Math.Min(_partBytes, _bytes - offset);
                        var headers = new Dictionary<string, string> { ["X-Libzora-Upload-Ticket"] = $"synthetic-edge-ticket.{part}",
                            ["Content-Length"] = bytes.ToString(System.Globalization.CultureInfo.InvariantCulture), ["Content-Type"] = "application/octet-stream" };
                        if (Fault == "injected-header") headers["Cookie"] = "mock-denied";
                        return Reply(new { url = "https://" + Edge + (Fault == "wrong-route" ? "/v1/parts?track=1" : "/v1/parts"),
                            headers, partNumber = part, offset, bytes, expiresAt = DateTimeOffset.UtcNow.AddSeconds(60) });
                    }
                case "/api/cloud-sync/uploads/complete":
                    CompleteCalls++;
                    if (Fault == "complete-not-ready")
                    {
                        Fault = null;
                        var notReady = new HttpResponseMessage(HttpStatusCode.Conflict);
                        notReady.Headers.Add("X-Libzora-Error", "cloud_upload_not_ready");
                        return notReady;
                    }
                    Assert.Equal((int)Math.Ceiling(_bytes / (double)_partBytes), PartDigests.Count);
                    _ready = true;
                    if (Fault == "lost-complete") { Fault = null; throw new HttpRequestException("Synthetic lost acknowledgement."); }
                    var response = new HttpResponseMessage(HttpStatusCode.NoContent);
                    response.Headers.ETag = new($"\"{_etag:N}\"");
                    return response;
                case "/api/cloud-sync/uploads/abort":
                    AbortCalls++;
                    if (Fault is "expired_completing" or "active_completing" or "status_clock_ahead" or "status_no_date")
                    {
                        var busy = new HttpResponseMessage(HttpStatusCode.Conflict);
                        busy.Headers.Add("X-Libzora-Error", "cloud_object_busy");
                        busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
                        return busy;
                    }
                    if (Fault is "abort_missing" or "abort_ready")
                    {
                        var state = Fault;
                        Fault = null;
                        if (state == "abort_missing") return new(HttpStatusCode.NotFound);
                        var completed = new HttpResponseMessage(HttpStatusCode.Conflict);
                        completed.Headers.Add("X-Libzora-Error", "cloud_upload_completed");
                        return completed;
                    }
                    if (PreservePendingInitialization) _pendingOperation = null;
                    return new(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException("Unexpected synthetic VPS route.");
            }
        }

        private HttpResponseMessage Status(bool includeFirstPart = false)
        {
            var partCount = (int)Math.Ceiling(_bytes / (double)_partBytes);
            var state = _ready || Fault == "status_ready" ? "ready" : Fault == "active_completing" ? "completing" : "pending";
            var completedParts = Fault is "status_ready" or "active_completing"
                ? Enumerable.Range(1, OfficialCloudWorkerUpload.PartCount(_bytes)).ToArray()
                : PartDigests.Keys.OrderBy(x => x).ToArray();
            object? firstPart = null;
            if (includeFirstPart && state == "pending" && partCount == 1 && completedParts.Length == 0)
            {
                firstPart = new
                {
                    url = "https://" + Edge + "/v1/parts",
                    headers = new Dictionary<string, string>
                    {
                        ["X-Libzora-Upload-Ticket"] = "synthetic-edge-ticket.1",
                        ["Content-Length"] = _bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["Content-Type"] = "application/octet-stream"
                    },
                    partNumber = 1,
                    offset = 0L,
                    bytes = _bytes,
                    expiresAt = DateTimeOffset.UtcNow.AddSeconds(60)
                };
            }
            return Reply(new
            {
                uploadId = _upload,
                transport = "worker",
                partBytes = _partBytes,
                partCount,
                bytes = _bytes,
                state,
                expiresAt = DateTimeOffset.UtcNow.AddHours(1),
                completeBy = DateTimeOffset.UtcNow.AddHours(2),
                completedParts,
                firstPart
            });
        }

        private async Task<HttpResponseMessage> EdgeAsync(HttpRequestMessage request, CancellationToken token)
        {
            var active = Interlocked.Increment(ref _active);
            var previous = _peak;
            while (active > previous)
            {
                var observed = Interlocked.CompareExchange(ref _peak, active, previous);
                if (observed == previous) break;
                previous = observed;
            }
            try
            {
                Assert.Equal($"https://{Edge}/v1/parts", request.RequestUri!.AbsoluteUri);
                Assert.Equal(HttpMethod.Put, request.Method);
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("Cookie"));
                Assert.False(request.Headers.Contains("X-Libzora-Region"));
                Assert.False(request.Headers.TransferEncodingChunked ?? false);
                var ticket = Assert.Single(request.Headers.GetValues("X-Libzora-Upload-Ticket"));
                var part = int.Parse(ticket.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture);
                WorkerParts.Enqueue(part);
                if (Fault == "redirect")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                    redirect.Headers.Location = new("https://unexpected.example.invalid/");
                    return redirect;
                }
                if (Fault == "throttle")
                {
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(42));
                    return limited;
                }
                if (part == 2 && PauseSecond)
                {
                    SecondReached.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType!.MediaType);
                Assert.Empty(request.Content.Headers.ContentEncoding);
                var expected = Math.Min(_partBytes, _bytes - (part - 1L) * _partBytes);
                Assert.Equal(expected, request.Content.Headers.ContentLength);
                using var bytes = await request.Content.ReadAsStreamAsync(token);
                PartDigests[part] = await SHA256.HashDataAsync(bytes, token);
                Assert.Equal(Convert.ToHexString(PartDigests[part]).ToLowerInvariant(),
                    Assert.Single(request.Headers.GetValues("X-Libzora-Part-SHA256")));
                if (part == 1) FirstAck.TrySetResult();
                if (Fault == "lost-part") { Fault = null; throw new HttpRequestException("Synthetic lost part acknowledgement."); }
                return new(HttpStatusCode.NoContent);
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        private static HttpResponseMessage Reply<T>(T value)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            response.Headers.Date = DateTimeOffset.UtcNow;
            return response;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
