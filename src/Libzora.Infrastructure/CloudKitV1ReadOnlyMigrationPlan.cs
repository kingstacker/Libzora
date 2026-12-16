namespace Libzora.Infrastructure;

// Planner for an offline, authenticated inventory only. V1 cannot currently
// produce a trustworthy frozen inventory on its own. No stores, reads by
// guessed key, upload actions, cleanup actions or activation decisions here.
internal static class CloudKitV1ReadOnlyMigrationPlan
{
    internal enum Blocker { None, NoFreeze, IncompleteHeads, UnsupportedHistory, InvalidInventory, AmbiguousBook, UnverifiedObject }

    internal sealed record Head(string Device, string ArtifactFingerprint);
    internal sealed record Asset(string KeyFingerprint, string ContentFingerprint);
    internal sealed record Book(Guid Id, string ManifestFingerprint, Asset[] Assets);
    internal sealed record VerifiedSnapshot(Head Head, Book[] Active, Guid[] Tombstones, bool HasUnmappedHistory);
    internal sealed record ReadOnlyReview(Blocker Why, Book[] Candidates, Guid[] Retired);

    // The caller may construct this from synthetic fixtures. It is not a V1
    // freeze mechanism and a blocked old-zone object must never be erased.
    internal static ReadOnlyReview Review(bool independentlyVerifiedFreeze, IReadOnlyList<Head> expectedHeads,
        IReadOnlyList<VerifiedSnapshot> snapshots, IReadOnlySet<Asset> exactVerifiedObjects)
    {
        ReadOnlyReview Block(Blocker why) => new(why, [], []);
        if (!independentlyVerifiedFreeze) return Block(Blocker.NoFreeze);
        if (expectedHeads.Count == 0 || expectedHeads.Any(head => !Valid(head.Device) || !Valid(head.ArtifactFingerprint))
            || expectedHeads.Select(head => head.Device).Distinct().Count() != expectedHeads.Count
            || snapshots.Count != expectedHeads.Count
            || !snapshots.Select(snapshot => snapshot.Head).ToHashSet().SetEquals(expectedHeads))
            return Block(Blocker.IncompleteHeads);

        if (snapshots.Any(snapshot => snapshot.HasUnmappedHistory))
            return Block(Blocker.UnsupportedHistory); // do not silently drop annotations, formats, trash or read history

        var tombstones = snapshots.SelectMany(snapshot => snapshot.Tombstones).ToHashSet();
        if (tombstones.Contains(Guid.Empty)) return Block(Blocker.InvalidInventory);
        var active = snapshots.SelectMany(snapshot => snapshot.Active).ToArray();
        if (active.Any(book => book.Id == Guid.Empty || !Valid(book.ManifestFingerprint)
            || book.Assets.Length < 1 || book.Assets.Any(asset =>
                !Valid(asset.KeyFingerprint) || !Valid(asset.ContentFingerprint))
            || book.Assets.Select(asset => asset.KeyFingerprint).Distinct().Count() != book.Assets.Length))
            return Block(Blocker.InvalidInventory);

        var candidates = new List<Book>();
        foreach (var versions in active.GroupBy(book => book.Id))
        {
            // A logical tombstone plus a different device's live copy isn't
            // enough to prove permanent removal or authorized restoration.
            if (tombstones.Contains(versions.Key)) return Block(Blocker.AmbiguousBook);
            var first = versions.First();
            if (versions.Any(book => book.ManifestFingerprint != first.ManifestFingerprint
                || !book.Assets.ToHashSet().SetEquals(first.Assets)))
                return Block(Blocker.AmbiguousBook);
            if (first.Assets.Any(file => !exactVerifiedObjects.Contains(file)))
                return Block(Blocker.UnverifiedObject);
            candidates.Add(first);
        }
        return new ReadOnlyReview(Blocker.None, candidates.OrderBy(book => book.Id).ToArray(), tombstones.Order().ToArray());
    }

    private static bool Valid(string value) => value is { Length: 64 }
        && value.All(c => char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c));
}
