using Xunit;
using Model = Libzora.Platform.Common.Tests.CloudKitV2RetirementProtocolModel;

namespace Libzora.Platform.Common.Tests;

public sealed class CloudKitV2RetirementProtocolTests
{
    private static readonly Guid BookA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid BookB = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly string Unique = new('a', 64);
    private static readonly string Shared = new('b', 64);
    private static readonly string Other = new('c', 64);

    private static Model Ready()
    {
        var store = new Model("development-beta/current-test-apple/libzora-account-a/international");
        store.ActivateFromVerifiedCopy(store.ReadStamp(), Model.LegacyZone, true,
            [new(BookA, [Unique, Shared]), new(BookB, [Shared, Other])], []);
        return store;
    }

    [Fact]
    public void ConfirmedPurgeDereferencesOnlySelectedBookAndRemovesOnlyUnsharedAsset()
    {
        var store = Ready();
        var trashA = store.MoveToTrash(store.ReadStamp(), BookA);
        store.Retire(store.ReadStamp(), "op-a", [trashA]);
        Assert.True(store.IsTerminal(BookA));
        Assert.False(store.HasBook(BookA));
        Assert.True(store.HasBook(BookB));
        var plan = store.Plan(store.ReadStamp(), "op-a");
        Assert.Equal([Unique], plan.AssetIds);
        store.CommitCleanup(plan);
        Assert.False(store.HasAsset(Unique));
        Assert.True(store.HasAsset(Shared));
        Assert.True(store.HasAsset(Other));
        Assert.Empty(store.Plan(store.ReadStamp(), "op-a").AssetIds);
    }

    [Fact]
    public void AnotherDeviceAddingAReferenceInvalidatesAnOldCleanupPlan()
    {
        var store = Ready();
        var trashA = store.MoveToTrash(store.ReadStamp(), BookA);
        store.Retire(store.ReadStamp(), "op-a", [trashA]);
        var plan = store.Plan(store.ReadStamp(), "op-a");
        Assert.Equal([Unique], plan.AssetIds);
        store.UpdateExistingBook(store.ReadStamp(), BookB, [Unique, Shared, Other]);
        Assert.Throws<InvalidOperationException>(() => store.CommitCleanup(plan));
        Assert.Empty(store.Plan(store.ReadStamp(), "op-a").AssetIds);
        Assert.True(store.HasAsset(Unique));
    }

    [Fact]
    public void DisconnectedWritersCannotReviveTerminalBooksEvenAfterGettingNewRevision()
    {
        var store = Ready();
        var oldWriter = store.ReadStamp();
        var trashA = store.MoveToTrash(store.ReadStamp(), BookA);
        store.Retire(store.ReadStamp(), "op-a", [trashA]);
        Assert.Throws<InvalidOperationException>(() => store.RestoreFromTrash(store.ReadStamp(), trashA));
        Assert.Throws<InvalidOperationException>(() => store.UpdateExistingBook(oldWriter, BookA, [Unique]));
        Assert.Throws<InvalidOperationException>(() => store.UpdateExistingBook(store.ReadStamp(), BookA, [Unique]));
        Assert.False(store.HasBook(BookA));
    }

    [Fact]
    public void DefaultZoneDifferentAccountOrPreCutoverCannotMutateNewZone()
    {
        var store = new Model("development-beta/apple-a/libzora-account-a/international");
        var other = new Model("development-beta/apple-a/libzora-account-b/international");
        var sameAccountOtherStage = new Model("production/apple-a/libzora-account-a/international");
        var preCutover = store.ReadStamp();
        Assert.Throws<InvalidOperationException>(() => store.Retire(preCutover, "op-a", [new(BookA, 0)]));
        Assert.Throws<InvalidOperationException>(() => store.ActivateFromVerifiedCopy(preCutover, Model.LegacyZone, false, [], []));
        Assert.Throws<InvalidOperationException>(() => store.ActivateFromVerifiedCopy(preCutover, other.Zone, true, [], []));
        store.ActivateFromVerifiedCopy(preCutover, Model.LegacyZone, true,
            [new(BookA, [Unique]), new(BookB, [Shared])], [BookA]);
        var current = store.ReadStamp();
        Assert.NotEqual(Model.LegacyZone, current.Zone);
        Assert.NotEqual(current.Zone, sameAccountOtherStage.Zone);
        Assert.Throws<InvalidOperationException>(() => store.UpdateExistingBook(preCutover, BookB, [Unique]));
        Assert.Throws<InvalidOperationException>(() => store.UpdateExistingBook(current with { Zone = Model.LegacyZone }, BookB, [Unique]));
        Assert.Throws<InvalidOperationException>(() => store.UpdateExistingBook(current with { Zone = other.Zone }, BookB, [Unique]));
        Assert.True(store.IsTerminal(BookA));
        Assert.False(store.HasBook(BookA)); // Already-deleted legacy row is never reintroduced by copy.
        Assert.False(store.HasAsset(Unique));
    }

    [Fact]
    public void InterruptionsAreAtomicAndRetryCannotWidenTheSelection()
    {
        var store = Ready();
        var trashA = store.MoveToTrash(store.ReadStamp(), BookA);
        var trashB = store.MoveToTrash(store.ReadStamp(), BookB);
        var before = store.ReadStamp();
        Assert.Throws<IOException>(() => store.Retire(before, "op-a", [trashA], failBeforeCommit: true));
        Assert.Equal(before, store.ReadStamp());
        Assert.Contains(store.ReadTrash(before), entry => entry.Selection == trashA);
        Assert.False(store.IsTerminal(BookA));
        Assert.Throws<InvalidOperationException>(() => store.Plan(before, "op-a"));

        store.Retire(before, "op-a", [trashA]);
        var after = store.ReadStamp();
        store.Retire(after, "op-a", [trashA, trashA]);
        Assert.Equal(after, store.ReadStamp());
        Assert.Throws<InvalidOperationException>(() => store.Retire(after, "op-a", [trashA, trashB]));
        Assert.Throws<InvalidOperationException>(() =>
            store.CommitCleanup(new(after, "op-a", [Unique, Shared])));
        var plan = store.Plan(after, "op-a");
        Assert.Throws<IOException>(() => store.CommitCleanup(plan, failBeforeCommit: true));
        Assert.True(store.HasAsset(Unique));
        Assert.Equal(after, store.ReadStamp());
        store.CommitCleanup(plan);
        Assert.False(store.HasAsset(Unique));
        Assert.True(store.HasAsset(Shared));
    }

    [Fact]
    public void AssetRemainsUntilTheLastBookReferenceIsRetired()
    {
        var store = Ready();
        var trashA = store.MoveToTrash(store.ReadStamp(), BookA);
        store.Retire(store.ReadStamp(), "op-a", [trashA]);
        store.CommitCleanup(store.Plan(store.ReadStamp(), "op-a"));
        Assert.True(store.HasAsset(Shared));
        var trashB = store.MoveToTrash(store.ReadStamp(), BookB);
        store.Retire(store.ReadStamp(), "op-b", [trashB]);
        Assert.Equal([Shared, Other], store.Plan(store.ReadStamp(), "op-b").AssetIds);
        store.CommitCleanup(store.Plan(store.ReadStamp(), "op-b"));
        Assert.False(store.HasAsset(Shared));
    }

    [Fact]
    public void ReinstalledClientCanReadAndRestoreUnemptiedCloudTrashWithoutLocalMetadata()
    {
        var store = Ready();
        var oldDevice = store.ReadStamp();
        var original = store.MoveToTrash(oldDevice, BookA);
        Assert.False(store.HasBook(BookA));
        Assert.False(store.IsTerminal(BookA));
        // The new installation has no prior local SQLite/trash data. It reads
        // the durable cloud state with a fresh stamp, not an orphan object scan.
        var newInstallationStamp = store.ReadStamp();
        var recovered = Assert.Single(store.ReadTrash(newInstallationStamp));
        Assert.Equal(BookA, recovered.RestorableBook.Id);
        Assert.Equal(original, recovered.Selection);
        Assert.Equal(new[] { Unique, Shared }, recovered.RestorableBook.Assets);
        Assert.Equal("enc:fixture", recovered.RestorableBook.EncryptedManifest);
        Assert.Throws<InvalidOperationException>(() => store.RestoreFromTrash(oldDevice, original));
        store.RestoreFromTrash(newInstallationStamp, original);
        Assert.True(store.HasBook(BookA));
        Assert.Empty(store.ReadTrash(store.ReadStamp()));
        Assert.True(store.HasAsset(Unique));
    }

    [Fact]
    public void RestoredThenTrashedAgainRequiresNewConfirmationAndKeepsSharedTrashReferences()
    {
        var store = Ready();
        var stale = store.MoveToTrash(store.ReadStamp(), BookA);
        store.RestoreFromTrash(store.ReadStamp(), stale);
        var current = store.MoveToTrash(store.ReadStamp(), BookA);
        var trashB = store.MoveToTrash(store.ReadStamp(), BookB);
        Assert.NotEqual(stale, current);
        Assert.Throws<InvalidOperationException>(() => store.Retire(store.ReadStamp(), "stale-request", [stale]));
        store.Retire(store.ReadStamp(), "new-request", [current]);
        store.CommitCleanup(store.Plan(store.ReadStamp(), "new-request"));
        Assert.True(store.HasAsset(Shared)); // Live and restorable Trash refs are both strong.
        Assert.True(store.HasAsset(Other));
        Assert.False(store.HasAsset(Unique));
        Assert.Equal(trashB, Assert.Single(store.ReadTrash(store.ReadStamp())).Selection);
        Assert.Throws<InvalidOperationException>(() => store.RestoreFromTrash(store.ReadStamp(), current));
    }
}
