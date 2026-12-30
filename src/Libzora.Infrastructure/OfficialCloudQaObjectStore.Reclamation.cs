using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudQaObjectStore
{
    internal const int MaxSnapshotReferences = 20_016;
    internal static void CheckSnapshotReferenceCount(int count)
    {
        if (count > MaxSnapshotReferences)
            throw new InvalidOperationException(UiText.Get("官方云单个快照最多可引用 {0} 个对象。书籍文件、封面、回收站文件和同步数据段均计入上限，请减少同步文件后重试。", MaxSnapshotReferences));
    }

    private readonly HashSet<string> _suggestedReferences = new(StringComparer.Ordinal);

    public void SuggestSnapshotReferences(IEnumerable<string> keys)
    {
        if (!_product || _exportOnly is not null || !SupportsRevisionedCleanup) return;
        _suggestedReferences.Clear();
        foreach (var key in keys)
            if (IsImmutableBlob(key) && IsDirectObjectReference(key)) _suggestedReferences.Add(key);
    }

    public bool SupportsSnapshotReferences => SupportsRevisionedCleanup;
    public async Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references, IReadOnlyList<string[]> requiredGroups, bool compatible, CancellationToken token)
    {
        if (_exportOnly is not null) return;
        if (!SupportsRevisionedCleanup) return; // Old servers keep their existing read/write behavior, without GC.
        ValidateSnapshotKey(key);
        _snapshotReferences.TryRemove(key, out _);
        var scope = await ScopeAsync(token);
        if (!SupportsRevisionedCleanup) return;
        // Multiple namespaces can name identical content. Register only the actual objects,
        // never nonexistent aliases. Reservation and publication recheck these exact references.
        var selected = TryResolveKnownSnapshotReferences(references, requiredGroups);
        if (selected is null)
        {
            // Probe a bounded number of missing observations. The atomic
            // registration and completion checks remain authoritative.
            var unknown = references.Concat(requiredGroups.SelectMany(group => group))
                .Distinct(StringComparer.Ordinal).Where(key => !IsKnownObjectReference(key)).Take(5).ToArray();
            if (unknown.Length <= 4 && unknown.All(IsDirectObjectReference))
            {
                try
                {
                    foreach (var candidate in unknown)
                        if (await HeadAsync(scope, candidate, token) is null) break;
                    selected = TryResolveKnownSnapshotReferences(references, requiredGroups);
                }
                catch (IOException error) when (OfficialCloudWorkerUpload.IsTransientServiceError(error)) { }
            }
        }
        // A stale local presence hint is not proof that a second alias still
        // exists. Verify over-limit selections before rejecting publication.
        if (selected is null || selected.Length > MaxSnapshotReferences && selected.Any(_suggestedReferences.Contains))
        {
            var existing = (await ListObjectsAsync(ObjectNamespace + "objects/", token)).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
            if (requiredGroups.Any(group => !group.Any(existing.Contains)))
                throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
            selected = references.Where(existing.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        CheckSnapshotReferenceCount(selected.Length);
        _snapshotReferences[key] = (selected, compatible);
    }

    private string[]? TryResolveKnownSnapshotReferences(
        IReadOnlyList<string> references, IReadOnlyList<string[]> requiredGroups)
    {
        var candidates = references.Concat(requiredGroups.SelectMany(group => group))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (requiredGroups.Any(group => group.Length == 0)
            || candidates.Any(candidate => !IsKnownObjectReference(candidate)))
            return null;
        return references.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private bool IsKnownObjectReference(string key)
    {
        if (!IsDirectObjectReference(key)) return false;
        if (_confirmedBlobKeys.ContainsKey(key)) return true;
        if (LatestCompleteBlobListing(key) is { } listed) return listed.Contains(key);
        return _observedObjects.ContainsKey(key) || _suggestedReferences.Contains(key);
    }

    private static bool IsDirectObjectReference(string key)
    {
        if (!key.StartsWith(ObjectNamespace + "objects/", StringComparison.Ordinal)) return false;
        try
        {
            ValidateKey(key);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private async Task RegisterSnapshotReferencesAsync(AccountChangeScope scope, string key, Guid uploadId, string? deltaCommit, CancellationToken token)
    {
        if (!key.EndsWith("/snapshot.bin", StringComparison.Ordinal)) return; // recovery.bin is not a library snapshot.
        if (!_snapshotReferences.TryGetValue(key, out var references)) throw InvalidWire();
        var protocol = VerifiedDeltaProtocol();
        if (protocol == 7 && !IsLowerHex32(deltaCommit))
            throw new InvalidDataException("Official cloud delta commit was not staged.");
        var commitId = protocol == 7 ? deltaCommit : null;
        using var content = ReclamationContent(new CloudReferencesWire(uploadId, references.References, references.Compatible,
            protocol == 7 ? 7 : null, commitId, RestoreEpoch == 0 ? null : RestoreEpoch,
            _restoreCursor, _restoreSource), CloudReclamationJson.Default.CloudReferencesWire);
        using var response = await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin, HttpMethod.Post,
            "uploads/references", content, token, syncGeneration: _product ? _settings.OfficialCloudGeneration : null);
        // Older checkpoints have no local commit binding. Only this precise
        // registration failure permits rebuilding the encrypted delta in place.
        if (protocol == 7 && response.StatusCode == HttpStatusCode.Conflict
            && response.Headers.TryGetValues("X-Libzora-Error", out var codes) && codes.FirstOrDefault() == "cloud_delta_commit_conflict")
            throw DeltaCommitConflict();
        RequireReclamationStatus(response);
    }

    internal sealed class DeltaCommitAlreadyUsedException() : Exception("Cloud delta commit ID already bound to another upload.");

    private static SyncConflictException DeltaCommitConflict() =>
        new(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"), new DeltaCommitAlreadyUsedException());

    public async Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken token)
    {
        if (!SupportsRevisionedCleanup || prefix != ObjectNamespace) throw new SyncListingUnavailableException("Safe cloud reclamation is unavailable.", new NotSupportedException());
        var scope = await ScopeAsync(token, mutation: true);
        using var response = await FetchAsync(scope, HttpMethod.Get, "cleanup/list", token);
        RequireReclamationStatus(response);
        var wire = await ReadReclamationAsync(response, token);
        if (wire.Objects is null || wire.Objects.Length > 50_000) throw InvalidWire();
        var rows = new List<SyncObjectMetadata>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in wire.Objects)
        {
            if (item.Key is not { } key || item.ModifiedAt is not { } modified || !key.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(key))
                throw InvalidWire();
            ValidateKey(key);
            var metadata = ValidateRemoteObject(item.Bytes, item.ETag);
            rows.Add(new(key, modified, metadata.Bytes) { ETag = metadata.ETag, Protected = item.Protected });
        }
        return new(wire.Revision!, rows);
    }

    public async Task<string> DeleteBatchIfRevisionAsync(IReadOnlyList<string> keys, string expectedRevision, CancellationToken token)
    {
        if (!SupportsRevisionedCleanup || keys.Count is < 1 or > 10000 || expectedRevision.Length != 64) throw InvalidWire();
        foreach (var key in keys) ValidateKey(key);
        var scope = await ScopeAsync(token, mutation: true);
        var protocol = VerifiedDeltaProtocol();
        using var content = ReclamationContent(new CloudDeleteWire(expectedRevision, keys.ToArray(),
            protocol == 7 ? 7 : null), CloudReclamationJson.Default.CloudDeleteWire);
        using var response = await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin, HttpMethod.Post,
            "cleanup/delete", content, token, syncGeneration: _product ? _settings.OfficialCloudGeneration : null);
        RequireReclamationStatus(response);
        var result = await ReadReclamationAsync(response, token);
        foreach (var key in keys)
        {
            _observedVersions.TryRemove(key, out _);
            _observedObjects.TryRemove(key, out _);
            _confirmedBlobKeys.TryRemove(key, out _);
            _deltaCommits.TryRemove(key, out _);
        }
        _completeBlobListings.Clear();
        return result.Revision!;
    }

    private static void RequireReclamationStatus(HttpResponseMessage response)
    {
        var code = response.Headers.TryGetValues("X-Libzora-Error", out var values) ? values.FirstOrDefault() : null;
        if (code is "cloud_reclaim_conflict" or "cloud_delta_commit_conflict") throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
        if (code == "cloud_reclaim_unsupported")
            throw new IOException(UiText.Get("云端包含旧版或未知快照，请先更新相关设备并完成同步后再回收。"));
        OfficialCloudWorkerUpload.RequireStatus(response);
    }

    private static HttpContent ReclamationContent<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> metadata)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, metadata);
        if (bytes.Length > 8 * 1024 * 1024) throw InvalidWire();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static async Task<CloudReclamationWire> ReadReclamationAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await response.Content.LoadIntoBufferAsync(40 * 1024 * 1024).WaitAsync(deadline.Token);
        var result = await response.Content.ReadFromJsonAsync(CloudReclamationJson.Default.CloudReclamationWire, deadline.Token) ?? throw InvalidWire();
        if (result.Revision is not { Length: 64 } || !result.Revision.All(Uri.IsHexDigit)) throw InvalidWire();
        return result;
    }
}

internal sealed record CloudReferencesWire(Guid UploadId, string[] References, bool Compatible,
    int? Protocol = null, string? CommitId = null, long? Epoch = null, long? RestoreCursor = null, Guid? RestoreSource = null);
internal sealed record CloudDeleteWire(string Revision, string[] Keys, int? Protocol = null);
internal sealed record CloudReclamationWire(string? Revision, OfficialCloudQaRow[]? Objects = null);
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CloudHistoryView))]
[JsonSerializable(typeof(CloudHistoryAction))]
[JsonSerializable(typeof(CloudReferencesWire))]
[JsonSerializable(typeof(CloudDeleteWire))]
[JsonSerializable(typeof(CloudReclamationWire))]
internal sealed partial class CloudReclamationJson : JsonSerializerContext;
