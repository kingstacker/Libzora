using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.Common;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class AppleCloudKitSnapshotPublicationTests
{
    private const string Root = "regions/international/libzora/";
    private const string Head = Root + "devices/9f5716820fa942118611a28643adb6ef/snapshot.bin";
    private const string A = Root + "objects/encrypted/a/body";
    private const string B = Root + "objects/encrypted/b/body";
    private const string Trash = Root + "objects/encrypted/b/trash";

    private static AppleCloudKitSyncObjectStore Create(AppleCloudKitSyncProviderFactory.CloudKitCall call) =>
        new("fixture-zone", "fixture-account", new S3SyncSettings { AccountRegion = AccountRegion.International }, call);

    private static async Task PublishAsync(ISyncObjectStore store)
    {
        using var input = new MemoryStream([1, 2]);
        await store.PutAsync(Head, input, "application/octet-stream", default);
    }

    [Fact]
    public async Task PublicationUsesImmutableGroupsAndTheReadTagEvenAfterThrottle()
    {
        var attempts = 0;
        using var store = Create((zone, action, record, key, path, account, _) =>
        {
            Assert.Equal("fixture-account", account);
            Assert.Equal("obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + Head), record);
            if (action == 3)
            {
                Assert.Equal(Head, key);
                File.WriteAllBytes(path!, [7]);
                return (0, "read-tag");
            }
            Assert.Equal(11, action);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path!));
            using var doc = JsonDocument.Parse(key!);
            var request = doc.RootElement;
            Assert.Equal(Head, request.GetProperty("key").GetString());
            Assert.Equal(attempts < 2 ? "read-tag" : "saved-tag", request.GetProperty("tag").GetString());
            var groups = request.GetProperty("groups").Deserialize<string[][]>()!;
            Assert.Equal(2, groups.Length);
            Assert.Equal(new[] { A, B }, groups[0]);
            Assert.Equal(new[] { Trash }, groups[1]);
            return ++attempts == 1 ? (7, null) : (0, "saved-tag");
        });
        Assert.True(store.SupportsSnapshotReferences);
        using (await store.OpenReadAsync(Head, default)) { }
        string[] aliases = [A, B];
        await store.SetSnapshotReferencesAsync(Head, [A, B, Trash], [aliases, [Trash]], false, default);
        aliases[1] = Trash;
        await Assert.ThrowsAsync<SyncRateLimitedException>(() => PublishAsync(store));
        await PublishAsync(store);
        // A compaction in the same run must use the committed tag, not the initial read.
        await store.SetSnapshotReferencesAsync(Head, [A, B, Trash], [[A, B], [Trash]], true, default);
        await PublishAsync(store);
        Assert.Equal(3, attempts);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public async Task ConcurrentCreateOrMissingBodyNeverFallsBackToAnUnconditionalPut(int failure)
    {
        var attempts = 0;
        using var store = Create((_, action, _, payload, _, _, _) =>
        {
            Assert.Equal(11, action);
            using var doc = JsonDocument.Parse(payload!);
            Assert.Equal("", doc.RootElement.GetProperty("tag").GetString());
            attempts++;
            return (failure, null);
        });
        await store.SetSnapshotReferencesAsync(Head, [A, B], [[A, B]], true, default);
        var error = await Assert.ThrowsAsync<SyncConflictException>(() => PublishAsync(store));
        Assert.Equal(failure == 10, error.InnerException is SyncObjectNotFoundException);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RejectsEmptyGroupsAndForeignOrPlainAliasesBeforeNativeCall()
    {
        using var store = Create((_, _, _, _, _, _, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<SyncConflictException>(() =>
            store.SetSnapshotReferencesAsync(Head, [A], [[]], true, default));
        foreach (var invalid in new[] { "regions/china/libzora/objects/encrypted/x", Root + "objects/plain/x", Head })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.SetSnapshotReferencesAsync(Head, [A], [[A, invalid]], true, default));
    }
}
