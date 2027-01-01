namespace Libzora.Infrastructure;

// The capability comes from the authenticated, generation-bound status response.
// A cursor is a transport hint, never evidence that an encrypted head is valid.
internal interface IOfficialCloudDeltaStore
{
    int DeltaProtocol { get; }
    long DeltaCursor { get; }
    long RestoreEpoch => 0;
    long WriteEpoch => RestoreEpoch;
    void PrepareRestore(Guid source, long cursor) => throw new NotSupportedException();
    Task<CloudHistoryView> HistoryAsync(CloudHistoryAction? action, CancellationToken token) => throw new NotSupportedException();
    // Only for reference registration. Never authorize a read or suppress
    // an upload based on these hints; the server rechecks each reference.
    void SuggestSnapshotReferences(IEnumerable<string> keys) { }
    string? SnapshotVersionTag(string key);
    void SetDeltaCommit(string key, string commitId);
    Task<CloudDeltaPage> ReadDeltaChangesAsync(long after, CancellationToken token);
}

internal sealed record CloudDeltaPage(long Cursor, bool ResetRequired, CloudDeltaChange[] Changes);
internal sealed record CloudDeltaChange(long Sequence, string Key, bool Deleted, string? CommitId);
