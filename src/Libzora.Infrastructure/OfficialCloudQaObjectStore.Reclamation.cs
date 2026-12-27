using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudQaObjectStore
{
    public bool SupportsSnapshotReferences => SupportsRevisionedCleanup;
    public async Task SetSnapshotReferencesAsync(string key, IReadOnlyList<string> references, IReadOnlyList<string[]> requiredGroups, bool compatible, CancellationToken token)
    {
        if (!SupportsRevisionedCleanup) return; // Old servers keep their existing read/write behavior, without GC.
        ValidateKey(key);
        if (!key.StartsWith(ObjectNamespace + "devices/", StringComparison.Ordinal) || !key.EndsWith("/snapshot.bin", StringComparison.Ordinal))
            throw InvalidWire();
        // Multiple namespaces can name identical content. Register only the actual objects,
        // never nonexistent aliases. Reservation and publication recheck these exact references.
        var existing = (await ListObjectsAsync(ObjectNamespace + "objects/", token)).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        if (requiredGroups.Any(group => !group.Any(existing.Contains)))
            throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
        var selected = references.Where(existing.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (selected.Length > 20000) throw InvalidWire();
        _snapshotReferences[key] = (selected, compatible);
    }

    private async Task RegisterSnapshotReferencesAsync(AccountChangeScope scope, string key, Guid uploadId, CancellationToken token)
    {
        if (!key.EndsWith("/snapshot.bin", StringComparison.Ordinal)) return; // recovery.bin is not a library snapshot.
        if (!_snapshotReferences.TryGetValue(key, out var references)) throw InvalidWire();
        using var content = ReclamationContent(new CloudReferencesWire(uploadId, references.References, references.Compatible), CloudReclamationJson.Default.CloudReferencesWire);
        using var response = await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin, HttpMethod.Post,
            "uploads/references", content, token, syncGeneration: _product ? _settings.OfficialCloudGeneration : null);
        RequireReclamationStatus(response);
    }

    public async Task<SyncVersionedListing> ListObjectsWithRevisionAsync(string prefix, CancellationToken token)
    {
        if (!SupportsRevisionedCleanup || prefix != ObjectNamespace) throw new SyncListingUnavailableException("Safe cloud reclamation is unavailable.", new NotSupportedException());
        var scope = await ScopeAsync(token, mutation: true);
        using var response = await FetchAsync(scope, HttpMethod.Get, "cleanup/list", token);
        RequireReclamationStatus(response);
        var wire = await ReadReclamationAsync(response, token);
        if (wire.Objects is null || wire.Objects.Length > 30000) throw InvalidWire();
        var rows = new List<SyncObjectMetadata>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in wire.Objects)
        {
            if (item.Key is not { } key || item.ModifiedAt is not { } modified || !key.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(key))
                throw InvalidWire();
            ValidateKey(key);
            var metadata = ValidateRemoteObject(item.Bytes, item.ETag);
            rows.Add(new(key, modified, metadata.Bytes) { ETag = metadata.ETag });
        }
        return new(wire.Revision!, rows);
    }

    public async Task<string> DeleteBatchIfRevisionAsync(IReadOnlyList<string> keys, string expectedRevision, CancellationToken token)
    {
        if (!SupportsRevisionedCleanup || keys.Count is < 1 or > 10000 || expectedRevision.Length != 64) throw InvalidWire();
        foreach (var key in keys) ValidateKey(key);
        var scope = await ScopeAsync(token, mutation: true);
        using var content = ReclamationContent(new CloudDeleteWire(expectedRevision, keys.ToArray()), CloudReclamationJson.Default.CloudDeleteWire);
        using var response = await _accounts.SendOfficialCloudUploadControlAsync(scope, _controlOrigin, HttpMethod.Post,
            "cleanup/delete", content, token, syncGeneration: _product ? _settings.OfficialCloudGeneration : null);
        RequireReclamationStatus(response);
        var result = await ReadReclamationAsync(response, token);
        foreach (var key in keys) { _observedVersions.TryRemove(key, out _); _observedObjects.TryRemove(key, out _); }
        _completeBlobListings.Clear();
        return result.Revision!;
    }

    private static void RequireReclamationStatus(HttpResponseMessage response)
    {
        var code = response.Headers.TryGetValues("X-Libzora-Error", out var values) ? values.FirstOrDefault() : null;
        if (code == "cloud_reclaim_conflict") throw new SyncConflictException(UiText.Get("云端引用或上传已变化，请重新同步后再回收。"));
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
        await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024).WaitAsync(deadline.Token);
        var result = await response.Content.ReadFromJsonAsync(CloudReclamationJson.Default.CloudReclamationWire, deadline.Token) ?? throw InvalidWire();
        if (result.Revision is not { Length: 64 } || !result.Revision.All(Uri.IsHexDigit)) throw InvalidWire();
        return result;
    }
}

internal sealed record CloudReferencesWire(Guid UploadId, string[] References, bool Compatible);
internal sealed record CloudDeleteWire(string Revision, string[] Keys);
internal sealed record CloudReclamationWire(string? Revision, OfficialCloudQaRow[]? Objects = null);
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CloudReferencesWire))]
[JsonSerializable(typeof(CloudDeleteWire))]
[JsonSerializable(typeof(CloudReclamationWire))]
internal sealed partial class CloudReclamationJson : JsonSerializerContext;
