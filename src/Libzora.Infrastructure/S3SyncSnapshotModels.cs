using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

// These types are deliberately separate from the live SQLite rows. Relative
// paths and device-local secrets never cross the sync boundary; book files are
// identified by their content hash and reader rows refer to portable IDs.
internal sealed class S3SyncSnapshot : S3SyncExtensibleData
{
    public int Version { get; set; } = 6;
    // Missing on legacy snapshots: their Version is the required reader version.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MinimumReaderVersion { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    // Custom encrypted stores retain all immutable random naming salts here.
    // This transport metadata is encrypted with the snapshot and merged as a
    // set, so concurrent first syncs never replace another device's namespace.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? BlobNamingSalts { get; set; }
    public S3SyncSettingsSnapshot? Settings { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReadingDataReset? ReadingDataReset { get; set; }
    public List<S3SyncBook> Books { get; set; } = [];
    public List<S3SyncBook> ReadingMaterialBooks { get; set; } = [];
    public List<S3SyncBookFile> Files { get; set; } = [];
    public List<S3SyncCollection> Collections { get; set; } = [];
    public List<S3SyncCollectionItem> CollectionItems { get; set; } = [];
    public List<S3SyncAnnotation> Annotations { get; set; } = [];
    // Separate identity space, same merge fields. For a tab Note holds only its title.
    // Omitting the empty collection preserves legacy checkpoint hashes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyOrder(100)]
    [JsonConverter(typeof(PageTabRowsConverter))]
    public List<S3SyncAnnotation>? PageTabs { get; set; }
    public List<S3SyncBookReflection> BookReflections { get; set; } = [];
    public List<S3SyncProgress> Progress { get; set; } = [];
    public List<S3SyncBookmark> Bookmarks { get; set; } = [];
    public List<S3SyncLayout> Layouts { get; set; } = [];
    public List<S3SyncReadingStats> ReadingStats { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public S3SyncTrashItem[]? TrashItems { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public S3SyncTerminalPurge[]? TerminalPurges { get; set; }
    public List<S3SyncTombstone> Tombstones { get; set; } = [];
    public DateTimeOffset? TombstonesPrunedBefore { get; set; }

    // These maps are populated only while capturing the local snapshot. They
    // are deliberately excluded from the wire format: relative paths are
    // local implementation details and must not be leaked to other devices.
    [JsonIgnore]
    public Dictionary<Guid, string> LocalFilePaths { get; } = [];

    [JsonIgnore]
    public Dictionary<Guid, string> LocalCoverPaths { get; } = [];

    [JsonIgnore]
    public Dictionary<string, string> LocalTrashFilePaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public Dictionary<Guid, string> LocalTrashCoverPaths { get; } = [];

    // Captured in the same SQLite transaction as the reset generation and
    // reader rows, so a concurrent reset cannot re-label an old deletion.
    [JsonIgnore]
    public Dictionary<string, DateTimeOffset> LocalDeletionTimes { get; set; } = [];

    // SQLite trigger revision observed inside the capture transaction. A
    // write after this transaction commits bumps the stored revision and
    // prevents the next idle pass from trusting this capture.
    [JsonIgnore]
    public long? LocalMutationRevision { get; set; }
    [JsonIgnore]
    public string? LocalMutationEpoch { get; set; }
    [JsonIgnore]
    public Guid? DeferredProgressBookFileId { get; set; }
    [JsonIgnore]
    public bool OnlyProgressChanged { get; set; }
    [JsonIgnore]
    public CloudDeltaHead? PublishedDeltaHead { get; set; }
}

// v7 authenticates the exact preceding JSON. An older reader serializes the
// unknown array through JsonElement, which escapes the plus in UTC timestamps.
// Write the same bytes without changing the encoding of existing collections.
internal sealed class PageTabRowsConverter : JsonConverter<List<S3SyncAnnotation>>
{
    public override List<S3SyncAnnotation>? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize(ref reader, PageTabJsonContext.Default.SyncPageTabs);

    public override void Write(Utf8JsonWriter writer, List<S3SyncAnnotation> value, JsonSerializerOptions options) =>
        JsonSerializer.SerializeToElement(value, PageTabJsonContext.Default.SyncPageTabs).WriteTo(writer);
}

internal sealed class S3SyncBook : S3SyncVersionedData
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Authors { get; set; } = string.Empty;
    public string? Series { get; set; }
    public double? SeriesIndex { get; set; }
    public string? Description { get; set; }
    public string? Publisher { get; set; }
    public string? PublishDate { get; set; }
    public string? Isbn { get; set; }
    public string? PageCount { get; set; }
    public string? Binding { get; set; }
    public double? OnlineRating { get; set; }
    public int? OnlineRatingCount { get; set; }
    public string Tags { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public bool IsFavorite { get; set; }
    public LibraryReadingStatus ReadingStatus { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? CoverHash { get; set; }
    public string? CoverFileName { get; set; }

    // Populated for a locally captured snapshot only; see S3SyncSnapshot's
    // non-serialized path maps. Older/remote snapshots leave this null.
    [JsonIgnore]
    public string? LocalCoverPath { get; set; }
}

internal sealed class S3SyncBookFile : S3SyncVersionedData
{
    public Guid Id { get; set; }
    public Guid BookId { get; set; }
    public string Format { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset ModifiedAt { get; set; }
}

internal sealed class S3SyncCollection : S3SyncVersionedData
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class S3SyncCollectionItem : S3SyncVersionedData
{
    public Guid CollectionId { get; set; }
    public Guid BookId { get; set; }
    public DateTimeOffset AddedAt { get; set; }
}

internal sealed class S3SyncAnnotation : S3SyncVersionedData
{
    public Guid Id { get; set; }
    public Guid BookId { get; set; }
    public Guid BookFileId { get; set; }
    public string ChapterPath { get; set; } = string.Empty;
    public string? Fragment { get; set; }
    public int StartOffset { get; set; }
    public int EndOffset { get; set; }
    public string SelectedText { get; set; } = string.Empty;
    public string Prefix { get; set; } = string.Empty;
    public string Suffix { get; set; } = string.Empty;
    public string Color { get; set; } = string.Empty;
    public string UnderlineStyle { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class S3SyncBookReflection : S3SyncVersionedData
{
    public Guid BookId { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class S3SyncProgress : S3SyncVersionedData
{
    public Guid BookId { get; set; }
    public Guid BookFileId { get; set; }
    public string ChapterPath { get; set; } = string.Empty;
    public string? Fragment { get; set; }
    public int ChapterIndex { get; set; }
    public int ScrollPosition { get; set; }
    public double ProgressPercent { get; set; }
    public int FlowMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentPositionJson { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class S3SyncBookmark : S3SyncVersionedData
{
    public Guid Id { get; set; }
    public Guid BookId { get; set; }
    public Guid BookFileId { get; set; }
    public string ChapterPath { get; set; } = string.Empty;
    public string? Fragment { get; set; }
    public int ChapterIndex { get; set; }
    public int? ScrollPosition { get; set; }
    public int FlowMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentPositionJson { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Quote { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class S3SyncLayout : S3SyncVersionedData
{
    public Guid BookId { get; set; }
    public Guid BookFileId { get; set; }
    public double FontScale { get; set; }
    public double LineHeight { get; set; }
    public double MaxWidth { get; set; }
    public double BodyPadding { get; set; }
    public string? FontFamily { get; set; }
    public int FlowMode { get; set; }
    public bool VerticalWriting { get; set; }
    public bool TwoPageMode { get; set; }
    public bool ParagraphIndent { get; set; }
    public bool UseBookOverride { get; set; }
    public ReaderTheme AppearanceTheme { get; set; } = ReaderTheme.Classic;
    public bool AppearancePaperEnabled { get; set; }
    public double AppearancePaperStrength { get; set; } = ReaderAppearanceSettings.DefaultPaperStrength;
    public bool AppearanceFibersEnabled { get; set; }
    public DateTimeOffset? ProfileUpdatedAt { get; set; }
    public DateTimeOffset? LayoutUpdatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    // The layout grid and the appearance profile are edited independently, so
    // each half has its own hybrid-clock version. Older clients ignore these
    // fields and keep using the two UpdatedAt values above.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayoutPartVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfilePartVersion { get; set; }

    // Missing v6 fields carry no edit. Emit explicit zero/false resets, after the
    // inherited fields so v7 readers treating them as extension data hash the same JSON.
    [JsonPropertyOrder(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReaderTypographyMode? TypographyMode { get; set; }
    [JsonPropertyOrder(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ParagraphSpacing { get; set; }
    [JsonPropertyOrder(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AlignLeft { get; set; }

    internal bool NeedsTypographyCapture => TypographyMode is null || ParagraphSpacing is null || AlignLeft is null;
}

internal sealed class S3SyncReadingStats : S3SyncVersionedData
{
    public Guid BookId { get; set; }
    public Guid BookFileId { get; set; }
    public string BookTitle { get; set; } = string.Empty;
    public string FileSha256 { get; set; } = string.Empty;
    public long CumulativeSeconds { get; set; }
    public Dictionary<string, long> SecondsByDevice { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, long>> SecondsByDateByDevice { get; set; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, long> ListeningSecondsByDevice { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, long>> ListeningSecondsByDateByDevice { get; set; } = new(StringComparer.Ordinal);
    public bool HasFinished { get; set; }
    public double ProgressPercent { get; set; }
    public int CompletedChapters { get; set; }
    public int TotalChapters { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    [JsonPropertyOrder(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, S3SyncPaceCounter>? PaceByDevice { get; set; }

    // A counter update can advance SyncVersion without editing progress.
    // An older client can retain this field opaquely while changing UpdatedAt.
    [JsonPropertyOrder(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public S3SyncReadingProgressStamp? ProgressStamp { get; set; }

    internal string? EffectiveProgressVersion => ProgressStamp is { } stamp && stamp.UpdatedAt == UpdatedAt
        ? stamp.Version : SyncVersion;
}

internal readonly record struct S3SyncReadingProgressStamp(DateTimeOffset UpdatedAt, string? Version);

internal readonly record struct S3SyncPaceCounter(
    long TotalWords, long SampleMilliseconds, long SampleWords, long KindleMilliseconds);

internal sealed class S3SyncTombstone : S3SyncVersionedData
{
    public string EntityType { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset DeletedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReadingDataResetId { get; set; }
}

internal sealed class S3SyncSettingsSnapshot : S3SyncExtensibleData
{
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? AppUpdatedAt { get; set; }
    public DateTimeOffset? AiUpdatedAt { get; set; }
    public DateTimeOffset? KindleEmailUpdatedAt { get; set; }
    public S3SyncAppSettings App { get; set; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, S3AppSettingStamp>? AppFieldVersions { get; set; }
    // Known only for decoding legacy v6 data; never constructed for new captures.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public S3SyncAiSettings? Ai { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public S3SyncKindleEmailSettings? KindleEmail { get; set; }
}

// Missing fields in a pre-upgrade snapshot mean "no opinion", not a
// request to replace newer preferences with CLR defaults. Captures are full.
internal sealed class S3SyncAppSettings : S3SyncExtensibleData
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UiLanguage { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreferredOpenFormat { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoBackupEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoGenerateEpubAndAzw3OnImport { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CollectionsMutuallyExclusive { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AutoBackupRetention { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AiEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoUpdateCheckEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DevelopmentUpdateCheckEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CompareKindleLibraryEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GridGalleryDisplay { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowSyncStatusIcon { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowLibraryPresenceIcon { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowUnearnedReadingMedals { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReadingMaterialsCollapsedByDefault { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PinyinContextMenuEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PinyinLocalOnly { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PinyinEngineId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReaderLayoutSettings? DefaultReaderLayout { get; set; }
}

internal sealed class S3SyncAiSettings : S3SyncExtensibleData
{
    public string Provider { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
}

internal sealed class S3SyncKindleEmailSettings : S3SyncExtensibleData
{
    public string KindleEmailAddress { get; set; } = string.Empty;
    public string SenderEmailAddress { get; set; } = string.Empty;
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public string SmtpUsername { get; set; } = string.Empty;
    public bool EnableSsl { get; set; } = true;
}

internal sealed class S3SyncState
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DeltaCursor { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeltaHeadETag { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CloudDeltaHead? DeltaHead { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? DeltaHeadSeal { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string StorageIdentity { get; set; } = string.Empty;
    public DateTimeOffset? LastSyncAt { get; set; }
    // Derived, device-local knowledge for this exact storage identity only.
    public HashSet<string> KnownUploadedBlobKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset? LastRemoteCleanupAt { get; set; }
    public S3SyncSnapshot? LastUploadedSnapshot { get; set; }
    // Device-local retry state, not a successful baseline. Keeps encrypted
    // uploads addressable before the first snapshot publishes their random salt.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? PendingBlobNamingSalts { get; set; }
    // Provenance of a merge applied to disk before snapshot publication.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, S3AppSettingStamp>? PendingAppVersions { get; set; }
    public List<S3SyncTombstone> Tombstones { get; set; } = [];
    // Local-only knowledge used by the lazy book-file download flow. These
    // fields are intentionally kept out of S3SyncSnapshot: the wire format
    // remains a portable metadata view and the download state is device-local.
    public List<string> RemoteBookIds { get; set; } = [];
    public List<string> RemoteOnlyFileHashes { get; set; } = [];
    // Incremental capture watermark: the start time of the capture that produced
    // LastUploadedSnapshot. Rows updated after this instant are re-read next
    // time; older rows are reused from the baseline.
    public DateTimeOffset? SnapshotWatermark { get; set; }
    // SHA-256 of the compressed baseline file. The baseline itself lives in a
    // separate gzipped file and is skipped when unchanged.
    public string? BaselineHash { get; set; }
    public Dictionary<Guid, string> LocalFilePaths { get; set; } = [];
    public Dictionary<Guid, string> LocalCoverPaths { get; set; } = [];
    public Dictionary<string, DateTimeOffset> LocalDeletionTimes { get; set; } = [];
    // Hash of the last published snapshot with CreatedAt cleared, and when it was published. An unchanged
    // snapshot is not re-uploaded, so other devices do not download it again (official cloud traffic is metered).
    public string? LastSnapshotContentHash { get; set; }
    public DateTimeOffset? LastSnapshotUploadAt { get; set; }
    // Only a read-back that matched the published content can attest an S3 LIST version.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VerifiedOwnSnapshotVersion { get; set; }
    // Fingerprint of all remote peer snapshot objects (key + LastModified + size) after the last clean sync.
    // When both remote peers and local snapshot are unchanged, OfficialCloud syncs can short-circuit cleanly.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastRemoteSnapshotsFingerprint { get; set; }
    // Device-local proof that the SQLite rows, projected synced settings and
    // upload-relevant files still match LastUploadedSnapshot. Older state
    // files omit it and therefore use the full sync path once. It never
    // crosses the sync boundary.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public S3SyncLocalProof? LocalProof { get; set; }
    public long? LocalSnapshotRevision { get; set; }
    public string? LocalSnapshotEpoch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DeferredProgressBookFileId { get; set; }
    public Dictionary<Guid, string> LocalReadingMaterialCoverPaths { get; set; } = [];
    public Dictionary<string, string> LocalTrashFilePaths { get; set; } = [];
    public Dictionary<Guid, string> LocalTrashCoverPaths { get; set; } = [];
}

internal sealed class S3SyncLocalProof
{
    public int Version { get; set; } = 1;
    public string DeviceId { get; set; } = string.Empty;
    public string StorageIdentity { get; set; } = string.Empty;
    public long DatabaseRevision { get; set; }
    public string DatabaseEpoch { get; set; } = string.Empty;
    public string SettingsDigest { get; set; } = string.Empty;
    public string SnapshotContentHash { get; set; } = string.Empty;
    public string BaselineHash { get; set; } = string.Empty;
    public List<S3SyncLocalFileProof> Files { get; set; } = [];

    [JsonIgnore]
    public bool BindBaselineOnSave { get; set; }
}

internal sealed class S3SyncLocalFileProof
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public bool Exists { get; set; }
    public string? ChangeStamp { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

// Hybrid logical clock version for a portable row or tombstone. Older clients
// preserve it through JsonExtensionData but keep using UpdatedAt internally;
// newer clients use it as the conflict ordering source.
internal abstract class S3SyncVersionedData : S3SyncExtensibleData, ISyncVersionedRow
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SyncVersion { get; set; }
}

internal interface ISyncVersionedRow
{
    string? SyncVersion { get; set; }
}

// Unknown optional fields survive capture, baseline persistence and re-upload.
internal abstract class S3SyncExtensibleData
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    // Preserve the original field clock when an older client republishes it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, DateTimeOffset>? ExtensionDataVersions { get; set; }
}

internal sealed class S3SyncTrashItem : S3SyncVersionedData
{
    public Guid Id { get; set; }
    public LibraryTrashItemKind Kind { get; set; }
    public Guid BookId { get; set; }
    public Guid? BookFileId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Format { get; set; }
    public long Size { get; set; }
    public DateTimeOffset DeletedAt { get; set; }
    public S3SyncBook? Book { get; set; }
    public List<S3SyncBookFile>? Files { get; set; }
    public List<Guid>? CollectionIds { get; set; }
    public S3SyncBookFile? File { get; set; }
    public string? CoverHash { get; set; }
    public string? CoverFileName { get; set; }
}

internal sealed class S3SyncTerminalPurge : S3SyncExtensibleData
{
    public string EntityKey { get; set; } = string.Empty;
    public Guid BookId { get; set; }
    public Guid? BookFileId { get; set; }
    public DateTimeOffset PurgedAt { get; set; }
    public List<string> CandidateBlobHashes { get; set; } = [];
}
