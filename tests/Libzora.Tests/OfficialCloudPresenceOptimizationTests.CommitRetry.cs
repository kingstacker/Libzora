using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    [Fact]
    public async Task InterruptedRegistrationRebuildsEncryptedDeltaAndReferencesInOneRetry()
    {
        var a = await NewCloud();
        var book = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(book.Id, "Interrupted rename");
        var initial = Assert.Single((await a.State()).DeltaHead!.Segments);
        var baseline = a.Store.References[a.OwnKey];
        a.Store.BeforeSnapshotPut = () => throw new IOException("Interrupted after registering references");
        await Assert.ThrowsAsync<IOException>(() => a.Sync());
        var abandoned = Assert.Single(a.Store.References[a.OwnKey].Except(baseline));
        var attempts = 0;
        a.Store.BeforeSnapshotPut = () =>
        {
            if (++attempts == 1)
            {
                Assert.Contains(abandoned, a.Store.References[a.OwnKey]);
                throw new SyncConflictException("Commit already registered", new OfficialCloudQaObjectStore.DeltaCommitAlreadyUsedException());
            }
            return Task.CompletedTask;
        };
        Assert.False((await a.Sync()).IsPartial);
        a.Store.BeforeSnapshotPut = null;
        Assert.Equal(2, attempts);
        var segments = (await a.State()).DeltaHead!.Segments;
        Assert.Equal(initial, segments[0]);
        Assert.DoesNotContain(abandoned, a.Store.References[a.OwnKey]);
        Assert.Contains(segments[^1].Key, a.Store.References[a.OwnKey]);
        Assert.Equal(segments[^1].Id, a.Store.Feed.Last().CommitId);
        var peer = await PeerFixture(a);
        Assert.False((await peer.Sync()).IsPartial);
        Assert.Equal("Interrupted rename", Assert.Single(await peer.Library.SearchAsync()).Title);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task CommitRetryIsBoundedAndDoesNotRetryUnrelatedConflicts(bool commitConflict, int expected)
    {
        var a = await NewCloud();
        var initial = (await a.State()).DeltaHead!.Segments[^1];
        var book = Assert.Single(await a.Library.SearchAsync());
        await a.Library.RenameBookAsync(book.Id, "Unpublished rename");
        var attempts = 0;
        a.Store.BeforeSnapshotPut = () =>
        {
            attempts++;
            throw new SyncConflictException("Conflict", commitConflict ? new OfficialCloudQaObjectStore.DeltaCommitAlreadyUsedException() : null);
        };
        await Assert.ThrowsAsync<SyncConflictException>(() => a.Sync());
        Assert.Equal(expected, attempts);
        Assert.Equal(initial, (await a.State()).DeltaHead!.Segments[^1]);
        Assert.Equal(initial.Id, Assert.Single(a.Store.Feed).CommitId);
    }
}
