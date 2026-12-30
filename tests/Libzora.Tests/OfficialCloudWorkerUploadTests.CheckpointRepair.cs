using System.Net;
using System.Security.Cryptography;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudWorkerUploadTests
{
    private static readonly string RepairKey = "regions/international/libzora/objects/encrypted/" + new string('a', 64) + "/" + new string('b', 64);

    private static byte[] RepairEnvelope(byte marker)
    {
        var bytes = new byte[128];
        "LIBZORA-SYNC3"u8.CopyTo(bytes);
        bytes[^1] = marker;
        return bytes;
    }

    private OfficialCloudQaObjectStore RepairStore(AccountService accounts, AccountChangeScope scope, FakeCloud fake) =>
        new(accounts, Settings() with { Enabled = true, ProviderChosenByUser = true, AccountRegion = scope.Region,
            AccountUserId = scope.AccountId, AccountServerUrl = scope.ServerUrl }, Path.Combine(_path, "cache"), new(),
            workerHandler: fake.NewEdgeHandler(), sandbox: false, product: true);

    private async Task<Guid> InterruptBlobAsync(AccountService accounts, AccountChangeScope scope, FakeCloud fake, bool loseInit = false)
    {
        using var transfer = Transfer(accounts, fake);
        var id = await transfer.StageAsync(scope, RepairKey, true, null,
            (path, token) => File.WriteAllBytesAsync(path, RepairEnvelope(1), token), default);
        fake.Fault = loseInit ? "lost-init" : "throttle";
        await Assert.ThrowsAnyAsync<IOException>(() => transfer.CommitAsync(scope, id, RepairKey, true, null, default));
        fake.Fault = null;
        return id;
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("truncated", false)]
    [InlineData("digest", false)]
    [InlineData("header", false)]
    [InlineData("missing", true)]
    public async Task DamagedImmutablePayloadRecoversOriginalReservationBeforeRestaging(string damage, bool loseInit)
    {
        using var fake = new FakeCloud { PreservePendingInitialization = true };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var prior = await InterruptBlobAsync(accounts, scope, fake, loseInit);
        var payload = Path.Combine(Checkpoint(prior), "ciphertext.bin");
        if (damage == "missing") File.Delete(payload);
        else await File.WriteAllBytesAsync(payload, damage switch
        {
            "truncated" => RepairEnvelope(1)[..64],
            "header" => new byte[128],
            _ => RepairEnvelope(2)
        });
        using var store = RepairStore(accounts, scope, fake);
        using var input = new MemoryStream(RepairEnvelope(3), false);
        await store.PutAsync(RepairKey, input, "application/octet-stream", default);
        Assert.Equal(loseInit ? 3 : 2, fake.Operations.Count);
        Assert.All(fake.Operations.SkipLast(1), operation => Assert.Equal(prior, operation));
        Assert.NotEqual(prior, fake.Operations[^1]);
        Assert.Equal(1, fake.StatusCalls);
        Assert.Equal(1, fake.AbortCalls);
        Assert.Equal(1, fake.CompleteCalls);
        Assert.True(fake.LastCreateOnly);
        Assert.Equal(SHA256.HashData(RepairEnvelope(3)), fake.PartDigests[1]);
        Assert.False(File.Exists(Path.Combine(Checkpoint(prior), "resume.json")));
    }

    [Theory]
    [InlineData("status_publishes", false)]
    [InlineData("retired", true)]
    [InlineData("missing", true)]
    [InlineData("expired_completing", true)]
    public async Task DamagedBlobWithTerminalStatusNeverAbortsAndOnlyReplacesUnpublishedData(string status, bool replace)
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var prior = await InterruptBlobAsync(accounts, scope, fake);
        File.Delete(Path.Combine(Checkpoint(prior), "ciphertext.bin"));
        fake.Fault = status;
        using var store = RepairStore(accounts, scope, fake);
        using var input = new MemoryStream(RepairEnvelope(2), false);
        await store.PutAsync(RepairKey, input, "application/octet-stream", default);
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(replace ? 2 : 1, fake.InitCalls);
        Assert.Equal(replace ? 1 : 0, fake.CompleteCalls);
        Assert.False(File.Exists(Path.Combine(Checkpoint(prior), "resume.json")));
    }

    [Theory]
    [InlineData("active_completing")]
    [InlineData("status_failure")]
    [InlineData("status_unauthorized")]
    [InlineData("status_throttle")]
    [InlineData("malformed")]
    [InlineData("abort_failed")]
    [InlineData("init-failure")]
    public async Task DamagedBlobKeepsOnlyRecoveryHandleWhenOldOperationIsUncertain(string status)
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var prior = await InterruptBlobAsync(accounts, scope, fake, loseInit: status == "init-failure");
        File.Delete(Path.Combine(Checkpoint(prior), "ciphertext.bin"));
        fake.Fault = status;
        fake.OnControl = (route, _) => (route, status) switch
        {
            ("/api/cloud-sync/uploads/status", "malformed") => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") },
            ("/api/cloud-sync/uploads/abort", "abort_failed") => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => null
        };
        using var store = RepairStore(accounts, scope, fake);
        using var input = new MemoryStream(RepairEnvelope(2), false);
        var failure = await Record.ExceptionAsync(() => store.PutAsync(RepairKey, input, "application/octet-stream", default));
        Assert.NotNull(failure);
        Assert.DoesNotContain(_path, failure.Message);
        Assert.Equal(prior, Assert.Single(fake.Operations));
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(0, fake.CompleteCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(prior), "resume.json")));
    }

    [Fact]
    public async Task MalformedServiceReplyDoesNotRetireValidImmutableCiphertext()
    {
        using var fake = new FakeCloud { HonorRequestedPartBytes = true };
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        var prior = await InterruptBlobAsync(accounts, scope, fake);
        fake.Fault = "injected-header";
        using var store = RepairStore(accounts, scope, fake);
        using var input = new MemoryStream(RepairEnvelope(2), false);
        await Assert.ThrowsAsync<IOException>(() => store.PutAsync(RepairKey, input, "application/octet-stream", default));
        Assert.Equal(1, fake.InitCalls);
        Assert.Equal(0, fake.AbortCalls);
        Assert.Equal(0, fake.CompleteCalls);
        Assert.True(File.Exists(Path.Combine(Checkpoint(prior), "resume.json")));
        Assert.Equal(RepairEnvelope(1), await File.ReadAllBytesAsync(Path.Combine(Checkpoint(prior), "ciphertext.bin")));
    }
}
