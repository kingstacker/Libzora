using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private static S3SyncSnapshot ReferenceSnapshot(int count) => new()
    {
        Files = Enumerable.Range(1, count).Select(i => new S3SyncBookFile { Sha256 = $"{i:x64}" }).ToList()
    };

    [Fact]
    public async Task ReferencePreflightReservesOneSegmentDeduplicatesAcrossTrashAndSkipsUnavailableCovers()
    {
        var paths = new AppPaths(_root);
        paths.EnsureDirectories();
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector());
        var store = new Store();
        var settings = new S3SyncSettings { Provider = SyncProvider.OfficialCloud, Prefix = "libzora" };
        var view = ReferenceSnapshot(20_014);
        view.TrashItems = [new() { Files = [new() { Sha256 = view.Files[10].Sha256.ToUpperInvariant() }] },
            new() { File = new() { Sha256 = new string('f', 64) } }];
        view.Books.Add(new() { CoverHash = view.Files[0].Sha256 });
        await engine.PreflightCloudReferencesAsync(store, settings, view, default);
        Assert.Equal(0, store.Lists);
        view.TrashItems[0].Files!.Add(new() { Sha256 = new string('c', 64) });
        var limit = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.PreflightCloudReferencesAsync(store, settings, view, default));
        Assert.Contains("20016", limit.Message);
        Assert.Equal(0, store.Lists);
        Assert.Equal(0, store.Puts);
    }

    [Theory]
    [InlineData("book")]
    [InlineData("archive")]
    [InlineData("trash")]
    public async Task ReferencePreflightCountsOnlyRealLocalOrPublishedCovers(string kind)
    {
        var paths = new AppPaths(_root);
        paths.EnsureDirectories();
        var engine = new S3SyncService(paths, new TestHelpers.PlaintextSecretProtector());
        var store = new Store();
        var settings = new S3SyncSettings { Provider = SyncProvider.OfficialCloud, Prefix = "libzora" };
        var view = ReferenceSnapshot(20_015);
        const string relative = "cover.jpg";
        var path = Path.Combine(paths.Data, relative);
        var bytes = "synthetic cover"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var book = new S3SyncBook { Id = Guid.NewGuid(), CoverHash = hash, CoverFileName = relative, LocalCoverPath = relative };
        if (kind == "book") view.Books.Add(book);
        else if (kind == "archive") view.ReadingMaterialBooks.Add(book);
        else
        {
            view.TrashItems = [new() { Id = book.Id, CoverHash = hash }];
            view.LocalTrashCoverPaths[book.Id] = relative;
        }
        Task Preflight() => engine.PreflightCloudReferencesAsync(store, settings, view, default);
        await Preflight();
        await File.WriteAllTextAsync(path, "stale cover");
        await Preflight();
        await File.WriteAllBytesAsync(path, bytes);
        await Assert.ThrowsAsync<InvalidOperationException>(Preflight);
        File.Delete(path);
        await store.PutAsync("libzora/objects/plain/" + hash.ToLowerInvariant(), Stream.Null, "", default);
        await Assert.ThrowsAsync<InvalidOperationException>(Preflight);
    }

    [Fact]
    public async Task ReferencePreflightCountsOnlyExistingNamespaceAliases()
    {
        var engine = new S3SyncService(new AppPaths(_root), new TestHelpers.PlaintextSecretProtector());
        var store = new Store();
        var settings = new S3SyncSettings { Provider = SyncProvider.OfficialCloud, Prefix = "libzora", EncryptionKey = "synthetic-reference-test" };
        var view = ReferenceSnapshot(20_015);
        view.BlobNamingSalts = [new string('1', 64), new string('2', 64)];
        typeof(S3SyncService).GetMethod("InitializeBlobNamingSession", Hidden)!.Invoke(engine,
            [settings, new S3SyncState(), new[] { view }, false]);
        var keys = ((IEnumerable<string>)typeof(S3SyncService).GetMethod("BlobKeys", Hidden)!
            .Invoke(engine, [settings, view.Files[0].Sha256])!).ToArray();
        Assert.Equal(2, keys.Length);
        await store.PutAsync(keys[1], Stream.Null, "", default);
        await engine.PreflightCloudReferencesAsync(store, settings, view, default);
        await store.PutAsync(keys[0], Stream.Null, "", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.PreflightCloudReferencesAsync(store, settings, view, default));
        Assert.Equal(2, store.Puts);
    }
}

public sealed partial class OfficialCloudWorkerUploadTests
{
    [Theory]
    [InlineData(20_016)]
    [InlineData(20_017)]
    public async Task RegistrationChecksDistinctLiveKeysIncludingEveryRetainedSegmentBeforeInit(int liveCount)
    {
        using var fake = new FakeCloud();
        using var accounts = NewAccounts(fake, product: true);
        var scope = await LoginAsync(accounts);
        using var store = RepairStore(accounts, scope, fake);
        await store.VerifyReadyAsync(default);
        var prefix = "regions/international/libzora/objects/encrypted/" + new string('a', 64) + "/";
        var keys = Enumerable.Range(1, 20_017).Select(i => prefix + $"{i:x64}").ToArray();
        var segments = keys.Take(16).Select(key => new[] { key }).ToArray();
        store.SuggestSnapshotReferences(keys);
        var offset = 0;
        fake.OnControl = (route, _) =>
        {
            if (route != "/api/cloud-sync/objects") return null;
            var page = keys.Skip(offset).Take(Math.Min(500, liveCount - offset)).ToArray();
            offset += page.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                objects = page.Select(key => new { key, bytes = 128, modifiedAt = DateTimeOffset.UtcNow, eTag = $"\"{fake.UploadId:N}\"" }),
                nextCursor = offset < liveCount ? page[^1] : null
            }) };
        };
        Task Register() => store.SetSnapshotReferencesAsync("regions/international/" + SnapshotKey,
            [.. keys, .. keys.Take(16)], segments, true, default);
        if (liveCount == 20_016) await Register();
        else
        {
            var limit = await Assert.ThrowsAsync<InvalidOperationException>(Register);
            Assert.Contains("20016", limit.Message);
        }
        Assert.Equal(liveCount, offset);
        Assert.Equal(0, fake.InitCalls);
    }
}
