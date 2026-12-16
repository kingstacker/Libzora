using System.Security.Cryptography;
using System.Text;

namespace Libzora.Platform.Common.Tests;

/// <summary>
/// Executable offline specification, deliberately not a shipping CloudKit adapter.
/// Each state mutation stands for one atomic custom-zone CKModifyRecordsOperation
/// that conditionally saves the same authoritative control-record change tag.
/// </summary>
internal sealed class CloudKitV2RetirementProtocolModel(string accountBoundary)
{
    internal const string LegacyZone = "_defaultZone";

    internal sealed record Stamp(string Zone, long Epoch, long Revision);
    internal sealed record CleanupPlan(Stamp Stamp, string JobId, IReadOnlyList<string> AssetIds);
    internal sealed record SnapshotBook(Guid Id, IReadOnlyList<string> Assets, string EncryptedManifest = "enc:fixture");
    internal sealed record TrashSelection(Guid BookId, long EntryVersion);
    internal sealed record TrashEntry(TrashSelection Selection, SnapshotBook RestorableBook);
    private sealed record RetireJob(TrashSelection[] Selection, string[] Candidates);

    internal string Zone { get; } = "lz-sync-v2-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountBoundary))).ToLowerInvariant();
    private long _epoch;
    private long _revision;
    private bool _active;
    private readonly Dictionary<Guid, SnapshotBook> _books = [];
    private readonly Dictionary<Guid, TrashEntry> _trash = [];
    private readonly HashSet<string> _assets = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _terminal = [];
    private readonly Dictionary<string, RetireJob> _jobs = new(StringComparer.Ordinal);
    internal Stamp ReadStamp() => new(Zone, _epoch, _revision);
    internal bool HasAsset(string id) => _assets.Contains(id);
    internal bool HasBook(Guid id) => _books.ContainsKey(id);
    internal bool IsTerminal(Guid id) => _terminal.Contains(id);
    internal IReadOnlyList<TrashEntry> ReadTrash(Stamp observed)
    {
        RequireCurrent(observed);
        return _trash.Values.Select(entry => entry with
        {
            RestorableBook = entry.RestorableBook with { Assets = entry.RestorableBook.Assets.ToArray() }
        }).OrderBy(entry => entry.Selection.BookId).ToArray();
    }

    // Migration is a copy into the separately addressed v2 zone only. Evidence
    // is encrypted, authoritative and complete for the accepted cutover baseline.
    // This operation does not read arbitrary v1 data or delete any v1 record.
    internal void ActivateFromVerifiedCopy(
        Stamp observed, string source, bool verifiedCompleteBaseline,
        IReadOnlyList<SnapshotBook> snapshot, IReadOnlyCollection<Guid> existingTerminal)
    {
        RequireCurrent(observed, allowInactive: true);
        if (_active || source != LegacyZone || !verifiedCompleteBaseline ||
            existingTerminal.Contains(Guid.Empty) || snapshot.GroupBy(b => b.Id).Any(group => group.Count() != 1))
            throw new InvalidOperationException("Migration has not safely formed the new baseline.");
        var terminal = existingTerminal.ToHashSet();
        var eligible = snapshot.Where(book => !terminal.Contains(book.Id))
            .ToDictionary(book => book.Id, book =>
            {
                if (book.Id == Guid.Empty || book.Assets.Any(asset => !OpaqueAsset(asset)) ||
                    string.IsNullOrWhiteSpace(book.EncryptedManifest))
                    throw new InvalidOperationException("Invalid manifest identity.");
                return book with { Assets = book.Assets.Distinct(StringComparer.Ordinal).ToArray() };
            });
        foreach (var pair in eligible) _books.Add(pair.Key, pair.Value);
        foreach (var asset in eligible.Values.SelectMany(book => book.Assets)) _assets.Add(asset);
        _terminal.UnionWith(terminal);
        _active = true;
        _epoch++; // pre-cutover writers never obtain a post-cutover stamp implicitly.
        _revision++;
    }

    internal TrashSelection MoveToTrash(Stamp observed, Guid id)
    {
        RequireCurrent(observed);
        if (!_books.TryGetValue(id, out var book) || _terminal.Contains(id))
            throw new InvalidOperationException("Only active books may enter Trash.");
        var selection = new TrashSelection(id, _revision + 1);
        _trash.Add(id, new(selection, book));
        _books.Remove(id);
        _revision++;
        return selection; // Same durable BookId and all referenced asset objects.
    }

    internal void RestoreFromTrash(Stamp observed, TrashSelection selection)
    {
        RequireCurrent(observed);
        if (!_trash.TryGetValue(selection.BookId, out var entry) || entry.Selection != selection ||
            _terminal.Contains(selection.BookId))
            throw new InvalidOperationException("Only the exact, current, restorable Trash entry can be restored.");
        _books.Add(selection.BookId, entry.RestorableBook);
        _trash.Remove(selection.BookId);
        _revision++;
    }

    internal void Retire(Stamp observed, string jobId, IEnumerable<TrashSelection> confirmed, bool failBeforeCommit = false)
    {
        RequireCurrent(observed);
        var selection = confirmed.Distinct().OrderBy(item => item.BookId).ToArray();
        if (selection.Length is < 1 or > 16 || selection.Any(item => item.BookId == Guid.Empty) ||
            selection.Select(item => item.BookId).Distinct().Count() != selection.Length || string.IsNullOrWhiteSpace(jobId))
            throw new InvalidOperationException("A bounded exact confirmed Trash list is required.");
        if (_jobs.TryGetValue(jobId, out var previous))
        {
            if (!selection.SequenceEqual(previous.Selection))
                throw new InvalidOperationException("A retry cannot change the confirmed selection.");
            return; // No duplicate mutation by a verified replay.
        }
        if (selection.Any(item => !_trash.TryGetValue(item.BookId, out var entry) || entry.Selection != item))
            throw new InvalidOperationException("All confirmed entries must retain their exact Trash generation.");
        var candidates = selection.SelectMany(item => _trash[item.BookId].RestorableBook.Assets).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        if (candidates.Length > 32) throw new InvalidOperationException("Unsafe atomic batch size.");
        if (failBeforeCommit) throw new IOException("Synthetic precommit interruption.");
        foreach (var item in selection)
        {
            _terminal.Add(item.BookId);
            _trash.Remove(item.BookId);
        }
        _jobs.Add(jobId, new(selection, candidates));
        _revision++; // Terminal, Trash removal, durable job, and revision are indivisible.
    }

    internal void UpdateExistingBook(Stamp observed, Guid id, IEnumerable<string> assets)
    {
        RequireCurrent(observed);
        if (_terminal.Contains(id) || !_books.ContainsKey(id))
            throw new InvalidOperationException("No automatic import or resurrection from an old snapshot.");
        var replacement = assets.ToHashSet(StringComparer.Ordinal);
        if (replacement.Any(asset => !OpaqueAsset(asset)))
            throw new InvalidOperationException("Invalid scoped asset reference.");
        _books[id] = _books[id] with { Assets = replacement.Order(StringComparer.Ordinal).ToArray() };
        _assets.UnionWith(replacement);
        _revision++;
    }

    internal CleanupPlan Plan(Stamp observed, string jobId)
    {
        RequireCurrent(observed);
        if (!_jobs.TryGetValue(jobId, out var job))
            throw new InvalidOperationException("No durable local terminal operation for this selection.");
        var referenced = _books.Values.SelectMany(book => book.Assets)
            .Concat(_trash.Values.SelectMany(entry => entry.RestorableBook.Assets))
            .ToHashSet(StringComparer.Ordinal);
        return new(observed, jobId, job.Candidates.Where(id => !referenced.Contains(id) && _assets.Contains(id)).ToArray());
    }

    // The plan does not grant standalone delete permission. The authoritative
    // revision, account/zone, job and exact unshared key set are checked again.
    internal void CommitCleanup(CleanupPlan plan, bool failBeforeCommit = false)
    {
        var actual = Plan(plan.Stamp, plan.JobId);
        if (!actual.AssetIds.SequenceEqual(plan.AssetIds, StringComparer.Ordinal))
            throw new InvalidOperationException("GC may not extend the reviewed asset set.");
        if (failBeforeCommit) throw new IOException("Synthetic precommit interruption.");
        if (actual.AssetIds.Count == 0) return;
        foreach (var id in actual.AssetIds) _assets.Remove(id);
        _revision++;
    }

    private void RequireCurrent(Stamp stamp, bool allowInactive = false)
    {
        if ((!_active && !allowInactive) || stamp != ReadStamp())
            throw new InvalidOperationException("Wrong account/zone, stale writer generation or stale revision.");
    }

    private static bool OpaqueAsset(string id) =>
        id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
