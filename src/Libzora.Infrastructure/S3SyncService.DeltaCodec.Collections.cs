using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    private sealed class CloudDeltaDocument
    {
        [JsonRequired]
        public int Format { get; set; }
        [JsonRequired]
        public int SnapshotVersion { get; set; }
        [JsonRequired]
        public int? MinimumReaderVersion { get; set; }
        [JsonRequired]
        public string DeviceId { get; set; } = string.Empty;
        [JsonRequired]
        public DateTimeOffset CreatedAt { get; set; }
        [JsonRequired]
        public DateTimeOffset? TombstonesPrunedBefore { get; set; }
        [JsonRequired]
        public JsonElement? ReadingDataReset { get; set; }
        [JsonRequired]
        public string[]? BlobNamingSalts { get; set; }
        [JsonRequired]
        public bool SettingsChanged { get; set; }
        [JsonRequired]
        public JsonElement? Settings { get; set; }
        [JsonRequired]
        public bool ExtensionDataChanged { get; set; }
        [JsonRequired]
        public JsonElement? ExtensionData { get; set; }
        [JsonRequired]
        public bool ExtensionDataVersionsChanged { get; set; }
        [JsonRequired]
        public JsonElement? ExtensionDataVersions { get; set; }
        [JsonRequired]
        public Dictionary<string, CloudDeltaCollection> Collections { get; set; } =
            new(StringComparer.Ordinal);
    }

    private sealed class CloudDeltaCollection
    {
        [JsonRequired]
        public bool Null { get; set; }
        [JsonRequired]
        public int Count { get; set; }
        [JsonRequired]
        public List<CloudDeltaRecord> Upserts { get; set; } = [];
        [JsonRequired]
        public List<string> Deletes { get; set; } = [];
        [JsonRequired]
        public List<string>? Order { get; set; }
    }

    private sealed class CloudDeltaRecord
    {
        [JsonRequired]
        public string Key { get; set; } = string.Empty;
        [JsonRequired]
        public JsonElement Value { get; set; }
        [JsonRequired]
        public int? Index { get; set; }
    }

    private abstract class CloudDeltaCollectionAdapter
    {
        protected CloudDeltaCollectionAdapter(string name, bool nullable)
        {
            Name = name;
            Nullable = nullable;
        }

        public string Name { get; }
        public bool Nullable { get; }
        public abstract CloudDeltaCollection? Build(S3SyncSnapshot? previous, S3SyncSnapshot current);
        public abstract void Apply(S3SyncSnapshot target, CloudDeltaCollection delta);
        public abstract void Validate(S3SyncSnapshot snapshot);
    }

    private sealed class CloudDeltaCollectionAdapter<T> : CloudDeltaCollectionAdapter where T : class
    {
        private readonly Func<S3SyncSnapshot, IReadOnlyList<T>?> _get;
        private readonly Action<S3SyncSnapshot, List<T>?> _set;
        private readonly Func<T, string> _key;

        public CloudDeltaCollectionAdapter(
            string name,
            Func<S3SyncSnapshot, IReadOnlyList<T>?> get,
            Action<S3SyncSnapshot, List<T>?> set,
            Func<T, string> key,
            bool nullable)
            : base(name, nullable)
        {
            _get = get;
            _set = set;
            _key = key;
        }

        public override CloudDeltaCollection? Build(S3SyncSnapshot? previous, S3SyncSnapshot current)
        {
            IReadOnlyList<T>? previousRows;
            if (previous is null)
            {
                previousRows = Nullable ? null : Array.Empty<T>();
            }
            else
            {
                previousRows = RequireCloudDeltaRows<T>(previous, Name);
            }
            var currentRows = RequireCloudDeltaRows<T>(current, Name);
            if (previousRows is null && currentRows is null) return null;

            var delta = new CloudDeltaCollection { Count = currentRows?.Count ?? 0 };
            if (currentRows is null)
            {
                delta.Null = true;
                return delta;
            }

            IndexCloudDeltaRows<T>(previousRows ?? Array.Empty<T>(), _key, out var previousByKey,
                out var previousKeys);
            IndexCloudDeltaRows<T>(currentRows, _key, out var currentByKey, out var currentKeys);
            var currentKeySet = currentKeys.ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < currentRows.Count; index++)
            {
                var row = currentRows[index];
                var key = currentKeys[index];
                if (previousByKey.TryGetValue(key, out var oldRow))
                {
                    if (!CloudDeltaRowsEqual<T>(oldRow, row))
                        delta.Upserts.Add(new CloudDeltaRecord
                        {
                            Key = key,
                            Value = JsonSerializer.SerializeToElement(row, JsonOptions)
                        });
                }
                else
                {
                    delta.Upserts.Add(new CloudDeltaRecord
                    {
                        Key = key,
                        Value = JsonSerializer.SerializeToElement(row, JsonOptions),
                        Index = index
                    });
                }
            }
            delta.Deletes = previousKeys
                .Where(key => !currentKeySet.Contains(key))
                .Order(StringComparer.Ordinal)
                .ToList();
            var retainedPrevious = previousKeys.Where(currentKeySet.Contains).ToArray();
            var retainedCurrent = currentKeys.Where(previousByKey.ContainsKey).ToArray();
            if (!retainedPrevious.AsSpan().SequenceEqual(retainedCurrent))
                delta.Order = currentKeys.ToList();

            if ((previousRows is null) == (currentRows is null)
                && delta.Upserts.Count == 0
                && delta.Deletes.Count == 0
                && delta.Order is null)
                return null;
            return delta;
        }

        public IReadOnlyList<T>? GetRows(S3SyncSnapshot snapshot) => _get(snapshot);

        public override void Apply(S3SyncSnapshot target, CloudDeltaCollection delta)
        {
            if (delta.Upserts is null || delta.Deletes is null)
                throw new InvalidDataException("Cloud delta collection lists are invalid.");
            if (delta.Count < 0)
                throw new InvalidDataException("Cloud delta collection count is invalid.");
            var currentRows = RequireCloudDeltaRows<T>(target, Name);
            IndexCloudDeltaRows<T>(currentRows ?? Array.Empty<T>(), _key, out var previousByKey,
                out var previousKeys);
            if (delta.Null)
            {
                if (!Nullable || delta.Count != 0 || delta.Order is not null
                    || delta.Upserts.Count != 0 || delta.Deletes.Count != 0)
                    throw new InvalidDataException("Cloud delta cannot null this collection.");
                _set(target, null);
                return;
            }

            var deleteKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in delta.Deletes)
            {
                if (string.IsNullOrEmpty(key)
                    || !deleteKeys.Add(key)
                    || !previousByKey.ContainsKey(key))
                    throw new InvalidDataException("Cloud delta contains an invalid collection deletion.");
            }
            var retainedKeys = previousKeys.Where(key => !deleteKeys.Contains(key)).ToList();
            var rowsByKey = new Dictionary<string, T>(previousByKey, StringComparer.Ordinal);
            foreach (var key in deleteKeys) rowsByKey.Remove(key);
            var upsertKeys = new HashSet<string>(StringComparer.Ordinal);
            var newRows = new List<(int Index, string Key)>();
            foreach (var upsert in delta.Upserts)
            {
                if (upsert is null
                    || string.IsNullOrEmpty(upsert.Key)
                    || !upsertKeys.Add(upsert.Key)
                    || deleteKeys.Contains(upsert.Key))
                    throw new InvalidDataException("Cloud delta contains an invalid collection upsert.");
                var row = DeserializeCloudDeltaRow<T>(upsert, _key);
                if (previousByKey.ContainsKey(upsert.Key))
                {
                    if (upsert.Index.HasValue)
                        throw new InvalidDataException("Existing cloud delta rows cannot be reinserted.");
                    rowsByKey[upsert.Key] = row;
                }
                else
                {
                    if (!upsert.Index.HasValue)
                        throw new InvalidDataException("New cloud delta rows require an index.");
                    rowsByKey[upsert.Key] = row;
                    newRows.Add((upsert.Index.Value, upsert.Key));
                }
            }

            List<string> finalKeys;
            if (delta.Order is { } order)
            {
                if (order.Count != delta.Count || order.Distinct(StringComparer.Ordinal).Count() != order.Count)
                    throw new InvalidDataException("Cloud delta collection order is invalid.");
                var invalid = false;
                foreach (var key in order)
                    if (string.IsNullOrEmpty(key) || !rowsByKey.ContainsKey(key))
                    {
                        invalid = true;
                        break;
                    }
                if (invalid || order.Count != rowsByKey.Count)
                    throw new InvalidDataException("Cloud delta collection order does not match its rows.");
                var positions = order.Select((key, index) => (key, index))
                    .ToDictionary(item => item.key, item => item.index, StringComparer.Ordinal);
                foreach (var row in newRows)
                    if (!positions.TryGetValue(row.Key, out var position) || position != row.Index)
                        throw new InvalidDataException("Cloud delta inserted row index is invalid.");
                finalKeys = order;
            }
            else
            {
                var orderedNewRows = newRows.OrderBy(row => row.Index).ToArray();
                var seenIndices = new HashSet<int>();
                foreach (var row in orderedNewRows)
                {
                    if (row.Index < 0 || row.Index >= delta.Count || !seenIndices.Add(row.Index)
                        || row.Index > retainedKeys.Count)
                        throw new InvalidDataException("Cloud delta inserted row index is invalid.");
                    retainedKeys.Insert(row.Index, row.Key);
                }
                if (retainedKeys.Count != delta.Count)
                    throw new InvalidDataException("Cloud delta collection count does not match its rows.");
                finalKeys = retainedKeys;
                var positions = finalKeys.Select((key, index) => (key, index))
                    .ToDictionary(item => item.key, item => item.index, StringComparer.Ordinal);
                foreach (var row in newRows)
                    if (!positions.TryGetValue(row.Key, out var position) || position != row.Index)
                        throw new InvalidDataException("Cloud delta inserted row index is invalid.");
            }

            var rows = new List<T>(finalKeys.Count);
            foreach (var key in finalKeys)
                rows.Add(rowsByKey[key]);
            _set(target, rows);
        }

        public override void Validate(S3SyncSnapshot snapshot)
        {
            var rows = RequireCloudDeltaRows<T>(snapshot, Name);
            if (rows is not null) IndexCloudDeltaRows<T>(rows, _key, out _, out _);
        }
    }

    private static readonly CloudDeltaCollectionAdapter[] CloudDeltaCollections =
    [
        new CloudDeltaCollectionAdapter<S3SyncBook>(
            nameof(S3SyncSnapshot.Books),
            snapshot => snapshot.Books,
            (snapshot, rows) => snapshot.Books = rows ?? [],
            row => row.Id.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncBook>(
            nameof(S3SyncSnapshot.ReadingMaterialBooks),
            snapshot => snapshot.ReadingMaterialBooks,
            (snapshot, rows) => snapshot.ReadingMaterialBooks = rows ?? [],
            row => row.Id.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncBookFile>(
            nameof(S3SyncSnapshot.Files),
            snapshot => snapshot.Files,
            (snapshot, rows) => snapshot.Files = rows ?? [],
            row => row.Id.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncCollection>(
            nameof(S3SyncSnapshot.Collections),
            snapshot => snapshot.Collections,
            (snapshot, rows) => snapshot.Collections = rows ?? [],
            row => row.Id.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncCollectionItem>(
            nameof(S3SyncSnapshot.CollectionItems),
            snapshot => snapshot.CollectionItems,
            (snapshot, rows) => snapshot.CollectionItems = rows ?? [],
            row => CompositeKey(row.CollectionId, row.BookId), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncAnnotation>(
            nameof(S3SyncSnapshot.Annotations),
            snapshot => snapshot.Annotations,
            (snapshot, rows) => snapshot.Annotations = rows ?? [],
            row => row.Id.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncBookReflection>(
            nameof(S3SyncSnapshot.BookReflections),
            snapshot => snapshot.BookReflections,
            (snapshot, rows) => snapshot.BookReflections = rows ?? [],
            row => row.BookId.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncProgress>(
            nameof(S3SyncSnapshot.Progress),
            snapshot => snapshot.Progress,
            (snapshot, rows) => snapshot.Progress = rows ?? [],
            row => row.BookFileId.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncBookmark>(
            nameof(S3SyncSnapshot.Bookmarks),
            snapshot => snapshot.Bookmarks,
            (snapshot, rows) => snapshot.Bookmarks = rows ?? [],
            row => row.Id.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncLayout>(
            nameof(S3SyncSnapshot.Layouts),
            snapshot => snapshot.Layouts,
            (snapshot, rows) => snapshot.Layouts = rows ?? [],
            row => row.BookFileId.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncReadingStats>(
            nameof(S3SyncSnapshot.ReadingStats),
            snapshot => snapshot.ReadingStats,
            (snapshot, rows) => snapshot.ReadingStats = rows ?? [],
            row => row.BookFileId.ToString("N"), nullable: false),
        new CloudDeltaCollectionAdapter<S3SyncTrashItem>(
            nameof(S3SyncSnapshot.TrashItems),
            snapshot => snapshot.TrashItems,
            (snapshot, rows) => snapshot.TrashItems = rows?.ToArray(),
            row => row.Id.ToString("N"), nullable: true),
        new CloudDeltaCollectionAdapter<S3SyncTerminalPurge>(
            nameof(S3SyncSnapshot.TerminalPurges),
            snapshot => snapshot.TerminalPurges,
            (snapshot, rows) => snapshot.TerminalPurges = rows?.ToArray(),
            row => CloudDeltaTerminalPurgeKey(row), nullable: true),
        new CloudDeltaCollectionAdapter<S3SyncTombstone>(
            nameof(S3SyncSnapshot.Tombstones),
            snapshot => snapshot.Tombstones,
            (snapshot, rows) => snapshot.Tombstones = rows ?? [],
            row => CloudDeltaTombstoneKey(row), nullable: false)
    ];

    private static readonly Dictionary<string, CloudDeltaCollectionAdapter> CloudDeltaCollectionsByName =
        CloudDeltaCollections.ToDictionary(adapter => adapter.Name, StringComparer.Ordinal);

    private static CloudDeltaDocument BuildCloudDeltaDocument(
        S3SyncSnapshot? previous,
        S3SyncSnapshot current)
    {
        var previousSettings = SerializeCloudDeltaOptional(previous?.Settings);
        var currentSettings = SerializeCloudDeltaOptional(current.Settings);
        var previousExtension = SerializeCloudDeltaOptional(previous?.ExtensionData);
        var currentExtension = SerializeCloudDeltaOptional(current.ExtensionData);
        var previousExtensionVersions = SerializeCloudDeltaOptional(previous?.ExtensionDataVersions);
        var currentExtensionVersions = SerializeCloudDeltaOptional(current.ExtensionDataVersions);
        var settingsChanged = previous is null
            || !CloudDeltaJsonEqual(previousSettings, currentSettings);
        var extensionChanged = previous is null
            || !CloudDeltaJsonEqual(previousExtension, currentExtension);
        var extensionVersionsChanged = previous is null
            || !CloudDeltaJsonEqual(previousExtensionVersions, currentExtensionVersions);
        var document = new CloudDeltaDocument
        {
            Format = CloudDeltaFormatVersion,
            SnapshotVersion = current.Version,
            MinimumReaderVersion = current.MinimumReaderVersion,
            DeviceId = current.DeviceId,
            CreatedAt = current.CreatedAt,
            TombstonesPrunedBefore = current.TombstonesPrunedBefore,
            ReadingDataReset = SerializeCloudDeltaOptional(current.ReadingDataReset),
            BlobNamingSalts = current.BlobNamingSalts?.ToArray(),
            SettingsChanged = settingsChanged,
            Settings = settingsChanged ? currentSettings : null,
            ExtensionDataChanged = extensionChanged,
            ExtensionData = extensionChanged ? currentExtension : null,
            ExtensionDataVersionsChanged = extensionVersionsChanged,
            ExtensionDataVersions = extensionVersionsChanged ? currentExtensionVersions : null
        };
        foreach (var collection in CloudDeltaCollections)
        {
            var delta = collection.Build(previous, current);
            if (delta is not null) document.Collections.Add(collection.Name, delta);
        }
        return document;
    }

    private static S3SyncSnapshot ApplyCloudDeltaDocument(
        S3SyncSnapshot? previous,
        CloudDeltaDocument document,
        string deviceId,
        bool isDelta)
    {
        if (document.Format != CloudDeltaFormatVersion
            || !IsCanonicalCloudDeltaHex(document.DeviceId, CloudDeltaDeviceIdLength)
            || !string.Equals(document.DeviceId, deviceId, StringComparison.Ordinal)
            || document.Collections is null)
            throw new InvalidDataException("Cloud delta document metadata is invalid.");
        if (!isDelta && previous is not null || isDelta && previous is null)
            throw new InvalidDataException("Cloud delta document mode is invalid.");
        if (!document.SettingsChanged && previous is null
            || !document.ExtensionDataChanged && previous is null
            || !document.ExtensionDataVersionsChanged && previous is null)
            throw new InvalidDataException("Cloud delta checkpoint is incomplete.");
        if (!document.SettingsChanged && !IsCloudDeltaJsonNull(document.Settings)
            || !document.ExtensionDataChanged && !IsCloudDeltaJsonNull(document.ExtensionData)
            || !document.ExtensionDataVersionsChanged && !IsCloudDeltaJsonNull(document.ExtensionDataVersions))
            throw new InvalidDataException("Cloud delta contains unexpected unchanged fields.");

        foreach (var name in document.Collections.Keys)
            if (!CloudDeltaCollectionsByName.ContainsKey(name))
                throw new InvalidDataException("Cloud delta document contains an unknown collection.");

        var target = previous is null ? new S3SyncSnapshot() : CloneCloudDeltaSnapshot(previous);
        target.Version = document.SnapshotVersion;
        target.MinimumReaderVersion = document.MinimumReaderVersion;
        target.DeviceId = document.DeviceId;
        target.CreatedAt = document.CreatedAt;
        target.TombstonesPrunedBefore = document.TombstonesPrunedBefore;
        target.ReadingDataReset = DeserializeCloudDeltaOptional<ReadingDataReset>(
            document.ReadingDataReset);
        target.BlobNamingSalts = document.BlobNamingSalts?.ToArray();
        if (document.SettingsChanged)
            target.Settings = DeserializeCloudDeltaOptional<S3SyncSettingsSnapshot>(document.Settings);
        if (document.ExtensionDataChanged)
            target.ExtensionData = DeserializeCloudDeltaOptional<Dictionary<string, JsonElement>>(
                document.ExtensionData);
        if (document.ExtensionDataVersionsChanged)
            target.ExtensionDataVersions =
                DeserializeCloudDeltaOptional<Dictionary<string, DateTimeOffset>>(
                    document.ExtensionDataVersions);

        foreach (var collection in CloudDeltaCollections)
        {
            if (document.Collections.TryGetValue(collection.Name, out var delta))
            {
                if (delta is null)
                    throw new InvalidDataException("Cloud delta collection is null.");
                collection.Apply(target, delta);
            }
        }
        ValidateCloudDeltaSnapshot(target);
        return target;
    }

    private static S3SyncSnapshot CloneCloudDeltaSnapshot(S3SyncSnapshot previous)
    {
        byte[]? bytes = null;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(previous, JsonOptions);
            return JsonSerializer.Deserialize<S3SyncSnapshot>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Cloud delta baseline is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Cloud delta baseline is invalid.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidDataException("Cloud delta baseline is invalid.", exception);
        }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void ValidateCloudDeltaSnapshot(S3SyncSnapshot snapshot)
    {
        ValidateSnapshotCompatibility(snapshot);
        ReaderReadingDataReset.Validate(snapshot.ReadingDataReset);
        if (snapshot.BlobNamingSalts is { Length: > MaximumBlobNamingSalts } salts
            || snapshot.BlobNamingSalts is { } values && values.Any(value => !IsSha256(value)))
            throw new InvalidDataException("Cloud delta blob naming salts are invalid.");
        foreach (var collection in CloudDeltaCollections)
            collection.Validate(snapshot);
    }

    private static IReadOnlyList<T>? RequireCloudDeltaRows<T>(
        S3SyncSnapshot snapshot,
        string name)
        where T : class
    {
        var collection = CloudDeltaCollectionsByName[name];
        var rows = ((CloudDeltaCollectionAdapter<T>)collection).GetRows(snapshot);
        if (!collection.Nullable && rows is null)
            throw new InvalidDataException($"Cloud delta collection {name} is null.");
        return rows;
    }

    private static void IndexCloudDeltaRows<T>(
        IReadOnlyList<T> rows,
        Func<T, string> key,
        out Dictionary<string, T> byKey,
        out List<string> keys)
        where T : class
    {
        byKey = new Dictionary<string, T>(rows.Count, StringComparer.Ordinal);
        keys = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            if (row is null)
                throw new InvalidDataException("Cloud delta collection contains a null row.");
            var value = key(row);
            if (string.IsNullOrEmpty(value))
                throw new InvalidDataException("Cloud delta row key is empty.");
            if (!byKey.TryAdd(value, row))
                throw new InvalidDataException("Cloud delta collection contains a duplicate key.");
            keys.Add(value);
        }
    }

    private static bool CloudDeltaRowsEqual<T>(T left, T right)
        where T : class
    {
        var leftBytes = JsonSerializer.SerializeToUtf8Bytes(left, JsonOptions);
        var rightBytes = JsonSerializer.SerializeToUtf8Bytes(right, JsonOptions);
        return leftBytes.AsSpan().SequenceEqual(rightBytes);
    }

    private static T DeserializeCloudDeltaRow<T>(
        CloudDeltaRecord record,
        Func<T, string> key)
        where T : class
    {
        if (record.Value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Cloud delta row is not an object.");
        T? row;
        try
        {
            row = record.Value.Deserialize<T>(JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Cloud delta row is invalid.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidDataException("Cloud delta row is invalid.", exception);
        }
        if (row is null || !string.Equals(key(row), record.Key, StringComparison.Ordinal))
            throw new InvalidDataException("Cloud delta row key does not match its content.");
        return row;
    }

    private static string CloudDeltaTerminalPurgeKey(S3SyncTerminalPurge purge)
    {
        var key = (purge.EntityKey ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0)
            throw new InvalidDataException("Cloud delta terminal purge key is empty.");
        return key;
    }

    private static string CloudDeltaTombstoneKey(S3SyncTombstone tombstone)
    {
        var type = NormalizeTombstoneEntityType(tombstone.EntityType);
        var key = NormalizeTombstoneKey(tombstone.EntityType, tombstone.Key);
        if (type.Length == 0 || key.Length == 0)
            throw new InvalidDataException("Cloud delta tombstone key is empty.");
        var identity = VersionKey(type, key);
        return IsResetReadingEntity(type) && tombstone.ReadingDataResetId is { } resetId
            ? identity + ":" + resetId.ToString("N")
            : identity;
    }

    private static JsonElement? SerializeCloudDeltaOptional(object? value)
    {
        if (value is null) return null;
        return JsonSerializer.SerializeToElement(value, value.GetType(), JsonOptions);
    }

    private static bool CloudDeltaJsonEqual(JsonElement? left, JsonElement? right)
    {
        if (!left.HasValue || !right.HasValue) return left.HasValue == right.HasValue;
        return left.Value.ValueKind == right.Value.ValueKind
            && string.Equals(left.Value.GetRawText(), right.Value.GetRawText(), StringComparison.Ordinal);
    }

    private static bool IsCloudDeltaJsonNull(JsonElement? value) =>
        !value.HasValue || value.Value.ValueKind == JsonValueKind.Null;

    private static T? DeserializeCloudDeltaOptional<T>(JsonElement? value)
        where T : class
    {
        if (IsCloudDeltaJsonNull(value)) return null;
        try
        {
            return value!.Value.Deserialize<T>(JsonOptions)
                ?? throw new InvalidDataException("Cloud delta optional value is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Cloud delta optional value is invalid.", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidDataException("Cloud delta optional value is invalid.", exception);
        }
    }
}
