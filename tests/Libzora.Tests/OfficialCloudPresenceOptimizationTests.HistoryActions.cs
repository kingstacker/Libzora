using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    private sealed partial class FullStore
    {
        // The real cloud omits the local head from the listing and returns a
        // version GUID on publication. The default fixture uses hash ETags.
        public void UseHistoryVersionOnPublish(string device, string key)
        {
            ExcludedDevice = device;
            BeforeSnapshotPut = () =>
            {
                _history.Add(new(Guid.NewGuid(), device, key, DateTimeOffset.UtcNow, "auto", 0));
                return Task.CompletedTask;
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryPinNotifiesOnceAfterMergeEvenWhenALateEditPreventsPinning(bool lateEdit)
    {
        var source = await NewCloud();
        var peer = await PeerFixture(source);
        peer.Store.UseHistoryVersionOnPublish(peer.Device, peer.OwnKey);
        var target = new S3SyncStoredSettings(peer.Device, peer.Settings);
        var notifications = new List<S3SyncResult>();
        async Task Refresh(S3SyncResult result)
        {
            notifications.Add(result);
            var book = Assert.Single(await peer.Library.SearchAsync());
            if (lateEdit) await peer.Library.RenameBookAsync(book.Id, "Edited after sync");
        }

        Task Pin() => peer.Engine.PinCloudVersionAsync(target, onSyncApplied: Refresh);
        if (lateEdit) await Assert.ThrowsAsync<InvalidOperationException>(Pin);
        else await Pin();

        var applied = Assert.Single(notifications);
        Assert.True(applied.Changed);
        Assert.False(applied.IsPartial);
        Assert.Equal(1, applied.BooksAdded);
    }

    [Fact]
    public async Task HistoryPinNotifiesBeforeRejectingPartialSync()
    {
        var cloud = await NewCloud();
        var file = Assert.Single(Assert.Single(await cloud.Library.SearchAsync()).Files);
        File.Delete(cloud.Library.GetAbsoluteFilePath(file));
        var notifications = new List<S3SyncResult>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => cloud.Engine.PinCloudVersionAsync(
            new S3SyncStoredSettings(cloud.Device, cloud.Settings), onSyncApplied: result =>
            {
                notifications.Add(result);
                return Task.CompletedTask;
            }));
        Assert.True(Assert.Single(notifications).IsPartial);
    }

    [Fact]
    public async Task HistoryDeleteAcceptsUnsyncedLibraryButRejectsStaleCursorWithoutTransfers()
    {
        var cloud = await NewCloud();
        cloud.Store.TrackHistory = true;
        var target = new S3SyncStoredSettings(cloud.Device, cloud.Settings);
        var book = Assert.Single(await cloud.Library.SearchAsync());
        await cloud.Library.RenameBookAsync(book.Id, "Published");
        await cloud.Sync();
        var page = await cloud.Engine.CloudVersionsAsync(target);
        var item = Assert.Single(page.Items);
        await cloud.Library.RenameBookAsync(book.Id, "Local edit");
        await Assert.ThrowsAsync<InvalidOperationException>(() => cloud.Engine.PreviewCloudVersionAsync(target, item.Id));

        var transfers = (cloud.Store.Reads, cloud.Store.Puts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cloud.Engine.DeleteCloudVersionAsync(target, item.Id, page.Cursor - 1));
        Assert.Single((await cloud.Engine.CloudVersionsAsync(target)).Items);
        await cloud.Engine.DeleteCloudVersionAsync(target, item.Id, page.Cursor);
        Assert.Empty((await cloud.Engine.CloudVersionsAsync(target)).Items);
        Assert.Equal(transfers, (cloud.Store.Reads, cloud.Store.Puts));
        Assert.Equal("Local edit", Assert.Single(await cloud.Library.SearchAsync()).Title);
    }
}
