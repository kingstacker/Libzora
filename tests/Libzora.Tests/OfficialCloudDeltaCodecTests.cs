using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudDeltaCodecTests : IDisposable
{
    private const string EncryptionKey = "official-cloud-delta-offline-key";
    private const string Scope = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string DeviceId = "0123456789abcdef0123456789abcdef";
    private const string OtherDeviceId = "fedcba9876543210fedcba9876543210";
    private const string CheckpointId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string FirstDeltaId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string SecondDeltaId = "cccccccccccccccccccccccccccccccc";
    private const string ThirdDeltaId = "dddddddddddddddddddddddddddddddd";
    private const int DeltaTagOffset = 17 + 16 + 12;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private readonly string _root = TestHelpers.CreateTempDirectory();
    private readonly S3SyncService _service;

    public OfficialCloudDeltaCodecTests()
    {
        _service = new S3SyncService(new AppPaths(_root), new TestHelpers.PlaintextSecretProtector());
    }

    public void Dispose() => TestHelpers.TryDelete(_root);

    [Fact]
    public void CheckpointRoundTripsExactSnapshotWithAuthenticatedCiphertext()
    {
        var snapshot = CreateSnapshot();
        var first = _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope, string.Empty, CheckpointId);
        var second = _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope, string.Empty, CheckpointId);

        Assert.True(first.AsSpan().StartsWith("LIBZORA-SYNC3"u8));
        Assert.Equal("LZ7D", Encoding.ASCII.GetString(first.AsSpan(13, 4)));
        Assert.NotEqual(first, second);
        AssertNoPlaintext(first,
            "base-Book-0", "Secret note base", "/Users/secret-local-library",
            "futureBookField", "futureSnapshot", EncryptionKey, Scope, DeviceId, CheckpointId);

        var decoded = _service.DecodeCloudDelta(
            null, first, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId);
        var decodedSecond = _service.DecodeCloudDelta(
            null, second, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId);
        AssertSameSnapshot(snapshot, decoded);
        AssertSameSnapshot(decoded, decodedSecond);
        Assert.Equal(6, decoded.Version);
        Assert.Equal(5, decoded.MinimumReaderVersion);
        Assert.Empty(decoded.LocalFilePaths);
        Assert.Empty(decoded.LocalCoverPaths);
        Assert.Empty(decoded.LocalTrashFilePaths);
        Assert.Empty(decoded.LocalTrashCoverPaths);
        Assert.Empty(decoded.LocalDeletionTimes);
        Assert.Null(decoded.LocalMutationRevision);
        Assert.Null(decoded.LocalMutationEpoch);
        Assert.Null(decoded.DeferredProgressBookFileId);
        Assert.False(decoded.OnlyProgressChanged);
        Assert.All(decoded.Books, book => Assert.Null(book.LocalCoverPath));
    }

    [Fact]
    public void IncrementalDeltaTransmitsOnlyChangesAndReconstructsEveryCollection()
    {
        var checkpointBase = CreateSnapshot(60);
        var checkpoint = _service.EncodeCloudDelta(
            null, checkpointBase, EncryptionKey, Scope, string.Empty, CheckpointId);
        var previous = _service.DecodeCloudDelta(
            null, checkpoint, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId);
        AssertSameSnapshot(checkpointBase, previous);

        S3SyncSettingsSnapshot? savedSettings = null;
        (string Name, Action<S3SyncSnapshot> Mutate)[] mutations =
        [
            ("book-metadata", snapshot =>
            {
                var book = snapshot.Books[1];
                book.Title = "changed-book-title";
                book.Authors = "changed-author";
                book.IsFavorite = true;
                book.ReadingStatus = LibraryReadingStatus.Finished;
                book.Series = "changed-series";
                book.UpdatedAt = snapshot.CreatedAt;
                book.SyncVersion = "changed-book-version";
            }),
            ("progress", snapshot =>
            {
                var progress = snapshot.Progress[0];
                progress.ScrollPosition += 42;
                progress.ProgressPercent += 3.5;
                progress.ContentPositionJson = "{\"position\":999}";
                progress.UpdatedAt = snapshot.CreatedAt;
                progress.SyncVersion = "changed-progress-version";
            }),
            ("reading-stats", snapshot =>
            {
                var stats = snapshot.ReadingStats[0];
                stats.CumulativeSeconds += 600;
                stats.SecondsByDevice[DeviceId] += 600;
                stats.SecondsByDateByDevice["2026-12-20"][DeviceId] += 600;
                stats.ListeningSecondsByDevice[DeviceId] += 120;
                stats.ListeningSecondsByDateByDevice["2026-12-20"][DeviceId] += 120;
                stats.HasFinished = true;
                stats.UpdatedAt = snapshot.CreatedAt;
                stats.SyncVersion = "changed-stats-version";
            }),
            ("notes-and-layout", snapshot =>
            {
                snapshot.Annotations[0].Note = "changed annotation note";
                snapshot.Annotations[0].UpdatedAt = snapshot.CreatedAt;
                snapshot.BookReflections[0].Content = "changed reflection";
                snapshot.BookReflections[0].UpdatedAt = snapshot.CreatedAt;
                snapshot.Layouts[0].FontScale = 1.45;
                snapshot.Layouts[0].UpdatedAt = snapshot.CreatedAt;
                snapshot.Layouts[0].LayoutPartVersion = "layout-2";
                snapshot.Bookmarks[0].Title = "changed bookmark";
            }),
            ("bookshelf", snapshot =>
            {
                snapshot.Collections[0].Name = "Renamed Shelf";
                snapshot.Collections[0].UpdatedAt = snapshot.CreatedAt;
                snapshot.Collections.Add(new S3SyncCollection
                {
                    Id = Id(3099), Name = "New Shelf", CreatedAt = snapshot.CreatedAt,
                    UpdatedAt = snapshot.CreatedAt, SyncVersion = "new-collection"
                });
                snapshot.CollectionItems.RemoveAt(1);
                snapshot.CollectionItems.Insert(0, new S3SyncCollectionItem
                {
                    CollectionId = Id(3099), BookId = Id(1003),
                    AddedAt = snapshot.CreatedAt, SyncVersion = "new-item"
                });
            }),
            ("new-book-and-file", snapshot =>
            {
                var id = Id(1099);
                snapshot.Books.Insert(0, new S3SyncBook
                {
                    Id = id, Title = "Inserted at front", Authors = "New Author",
                    ReadingStatus = LibraryReadingStatus.Unread, UpdatedAt = snapshot.CreatedAt,
                    SyncVersion = "inserted-book", ExtensionData = new()
                    {
                        ["futureBookField"] = JsonSerializer.SerializeToElement("inserted-extra")
                    }
                });
                snapshot.Files.Add(new S3SyncBookFile
                {
                    Id = Id(2099), BookId = id, Format = "EPUB", FileName = "inserted.epub",
                    Size = 4321, Sha256 = Hash(99), ModifiedAt = snapshot.CreatedAt,
                    SyncVersion = "inserted-file"
                });
            }),
            ("settings-version-reset-salts", snapshot =>
            {
                snapshot.MinimumReaderVersion = 6;
                snapshot.TombstonesPrunedBefore = snapshot.CreatedAt.AddMinutes(-1);
                snapshot.BlobNamingSalts = [Salt('a'), Salt('c')];
                snapshot.ReadingDataReset = new ReadingDataReset(3, Id(901))
                {
                    ExtensionData = new() { ["futureReset"] = JsonSerializer.SerializeToElement("reset-2") }
                };
                snapshot.Settings!.App.UiLanguage = "zh-CN";
                snapshot.Settings.App.AutoBackupRetention = 14;
                snapshot.Settings.UpdatedAt = snapshot.CreatedAt;
                snapshot.Settings.ExtensionData = new()
                {
                    ["futureSettings"] = JsonSerializer.SerializeToElement("settings-2")
                };
                snapshot.ExtensionData = new()
                {
                    ["futureSnapshot"] = JsonSerializer.SerializeToElement("snapshot-2")
                };
                snapshot.ExtensionDataVersions = new(StringComparer.Ordinal)
                {
                    ["futureSnapshot"] = snapshot.CreatedAt.AddDays(-1)
                };
            }),
            ("deletions-and-tombstones", snapshot =>
            {
                snapshot.Files.RemoveAt(2);
                snapshot.Progress.RemoveAll(row => row.BookFileId == Id(2002));
                snapshot.ReadingStats.RemoveAll(row => row.BookFileId == Id(2002));
                snapshot.Annotations.RemoveAt(1);
                snapshot.Layouts.RemoveAt(1);
                snapshot.Bookmarks.Clear();
                snapshot.Collections.RemoveAt(2);
                snapshot.CollectionItems.RemoveAll(row => row.CollectionId == Id(3002));
                snapshot.Tombstones.RemoveAt(0);
                snapshot.Tombstones.Add(new S3SyncTombstone
                {
                    EntityType = "book", Key = Id(1099).ToString("N"),
                    DeletedAt = snapshot.CreatedAt, SyncVersion = "new-tombstone"
                });
            }),
            ("trash-and-purges", snapshot =>
            {
                var trash = snapshot.TrashItems![0];
                trash.Title = "changed trash title";
                trash.Book!.Title = "changed trashed book";
                trash.Files![0].Size = 9999;
                snapshot.TrashItems = [.. snapshot.TrashItems, new S3SyncTrashItem
                {
                    Id = Id(6001), Kind = LibraryTrashItemKind.File, BookId = Id(1002),
                    BookFileId = Id(2002), Title = "second trash", DeletedAt = snapshot.CreatedAt,
                    SyncVersion = "trash-2"
                }];
                snapshot.TerminalPurges![0].CandidateBlobHashes = [Hash(6), Hash(7)];
                snapshot.TerminalPurges = [.. snapshot.TerminalPurges, new S3SyncTerminalPurge
                {
                    EntityKey = "FILE:" + Hash(8), BookId = Id(1001), BookFileId = Id(2001),
                    PurgedAt = snapshot.CreatedAt, CandidateBlobHashes = [Hash(9)]
                }];
            }),
            ("record-order", snapshot =>
            {
                snapshot.Books.Reverse();
                snapshot.Files.Reverse();
                snapshot.Collections.Reverse();
                snapshot.CollectionItems.Reverse();
                snapshot.Progress.Reverse();
                snapshot.Layouts.Reverse();
                snapshot.ReadingStats.Reverse();
                snapshot.Tombstones.Reverse();
                snapshot.TrashItems = [.. snapshot.TrashItems!.Reverse()];
                snapshot.TerminalPurges = [.. snapshot.TerminalPurges!.Reverse()];
            }),
            ("settings-null-transition", snapshot =>
            {
                savedSettings = snapshot.Settings;
                snapshot.Settings = null;
            }),
            ("settings-restore-and-extension-clear", snapshot =>
            {
                snapshot.Settings = savedSettings;
                snapshot.ExtensionData = null;
                snapshot.ExtensionDataVersions = null;
            })
        ];

        var previousId = CheckpointId;
        for (var step = 0; step < mutations.Length; step++)
        {
            var next = DiskRoundtrip(previous);
            mutations[step].Mutate(next);
            next.CreatedAt = previous.CreatedAt.AddMinutes(step + 1);
            var id = (step + 1).ToString("x8").PadLeft(32, '0');
            var payload = _service.EncodeCloudDelta(
                previous, next, EncryptionKey, Scope, previousId, id);
            Assert.True(payload.Length < checkpoint.Length / 4,
                $"{mutations[step].Name} delta was {payload.Length} bytes for a "
                + $"{checkpoint.Length} byte checkpoint.");
            var decoded = _service.DecodeCloudDelta(
                previous, payload, EncryptionKey, Scope, DeviceId, previousId, id);
            AssertSameSnapshot(next, decoded);
            previous = decoded;
            previousId = id;
        }
    }

    [Fact]
    public void NullableCollectionsAndUnchangedDeltaRoundTripExactly()
    {
        var baseSnapshot = CreateSnapshot(4);
        var checkpoint = _service.EncodeCloudDelta(
            null, baseSnapshot, EncryptionKey, Scope, string.Empty, CheckpointId);
        var previous = _service.DecodeCloudDelta(
            null, checkpoint, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId);

        S3SyncTrashItem[]? savedTrash = null;
        S3SyncTerminalPurge[]? savedPurges = null;
        Action<S3SyncSnapshot>[] mutations =
        [
            snapshot =>
            {
                savedTrash = snapshot.TrashItems;
                savedPurges = snapshot.TerminalPurges;
                snapshot.TrashItems = null;
                snapshot.TerminalPurges = [];
                snapshot.CreatedAt = snapshot.CreatedAt.AddMinutes(1);
            },
            snapshot =>
            {
                snapshot.TrashItems = [];
                snapshot.TerminalPurges = [];
                snapshot.CreatedAt = snapshot.CreatedAt.AddMinutes(2);
            },
            snapshot =>
            {
                snapshot.TrashItems = savedTrash;
                snapshot.TerminalPurges = savedPurges;
                snapshot.CreatedAt = snapshot.CreatedAt.AddMinutes(3);
            }
        ];
        var previousId = CheckpointId;
        for (var step = 0; step < mutations.Length; step++)
        {
            var next = DiskRoundtrip(previous);
            mutations[step](next);
            var id = (step + 11).ToString("x8").PadLeft(32, '0');
            var payload = _service.EncodeCloudDelta(
                previous, next, EncryptionKey, Scope, previousId, id);
            var decoded = _service.DecodeCloudDelta(
                previous, payload, EncryptionKey, Scope, DeviceId, previousId, id);
            AssertSameSnapshot(next, decoded);
            previous = decoded;
            previousId = id;
        }

        var unchanged = DiskRoundtrip(previous);
        unchanged.CreatedAt = previous.CreatedAt.AddMinutes(1);
        var unchangedPayload = _service.EncodeCloudDelta(
            previous, unchanged, EncryptionKey, Scope, previousId, ThirdDeltaId);
        var unchangedDecoded = _service.DecodeCloudDelta(
            previous, unchangedPayload, EncryptionKey, Scope, DeviceId, previousId, ThirdDeltaId);
        AssertSameSnapshot(unchanged, unchangedDecoded);
        Assert.True(unchangedPayload.Length < checkpoint.Length / 4);
    }

    [Fact]
    public void DiskRestoredBaselineMatchesAndContentOrCreatedTimeChangesReject()
    {
        var original = CreateSnapshot(6);
        var current = DiskRoundtrip(original);
        current.Books[2].Title = "delta after restart";
        current.Settings!.App.UiLanguage = "zh-CN";
        current.CreatedAt = original.CreatedAt.AddHours(2);

        var payloadFromOriginal = _service.EncodeCloudDelta(
            original, current, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        var restoredBaseline = DiskRoundtrip(original);
        restoredBaseline.LocalFilePaths[Id(999)] = "/Users/should-not-matter";
        restoredBaseline.LocalMutationRevision = 123;
        var decoded = _service.DecodeCloudDelta(
            restoredBaseline, payloadFromOriginal, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId);
        AssertSameSnapshot(current, decoded);

        var payloadFromRestored = _service.EncodeCloudDelta(
            restoredBaseline, current, EncryptionKey, Scope, CheckpointId, SecondDeltaId);
        var decodedAgain = _service.DecodeCloudDelta(
            original, payloadFromRestored, EncryptionKey, Scope, DeviceId, CheckpointId, SecondDeltaId);
        AssertSameSnapshot(current, decodedAgain);

        var changedContent = DiskRoundtrip(original);
        changedContent.Books[0].Title = "wrong baseline";
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            changedContent, payloadFromOriginal, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId));

        var changedCreated = DiskRoundtrip(original);
        changedCreated.CreatedAt = original.CreatedAt.AddMinutes(5);
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            changedCreated, payloadFromOriginal, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId));

        var otherDevice = DiskRoundtrip(original);
        otherDevice.DeviceId = OtherDeviceId;
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            otherDevice, payloadFromOriginal, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.EncodeCloudDelta(
            otherDevice, current, EncryptionKey, Scope, CheckpointId, ThirdDeltaId));
    }

    [Fact]
    public void WrongKeyContextAndTamperedFramesFailClosed()
    {
        var baseline = CreateSnapshot(5);
        var current = DiskRoundtrip(baseline);
        current.Progress[0].ProgressPercent = 77;
        current.CreatedAt = baseline.CreatedAt.AddMinutes(1);
        var payload = _service.EncodeCloudDelta(
            baseline, current, EncryptionKey, Scope, CheckpointId, FirstDeltaId);

        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            baseline, payload, "wrong-key", Scope, DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            baseline, payload, EncryptionKey, Scope[..63] + "0", DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            baseline, payload, EncryptionKey, Scope, OtherDeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            baseline, payload, EncryptionKey, Scope, DeviceId, SecondDeltaId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            baseline, payload, EncryptionKey, Scope, DeviceId, CheckpointId, SecondDeltaId));

        string[] tamperModes =
        [
            "magic", "tag",
            "salt", "nonce", "tag-byte", "ciphertext", "truncated-header",
            "truncated-tag", "truncated-ciphertext", "trailing", "empty"
        ];
        foreach (var mode in tamperModes)
        {
            var tampered = MutatePayload(payload, mode);
            Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
                baseline, tampered, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId));
        }

        var checkpoint = _service.EncodeCloudDelta(
            null, baseline, EncryptionKey, Scope, string.Empty, CheckpointId);
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            baseline, checkpoint, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            null, payload, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            null, null!, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            null, checkpoint, string.Empty, Scope, DeviceId, string.Empty, CheckpointId));
    }

    [Fact]
    public void DeltaChainRejectsReplayWrongBaselineAndWrongPredecessor()
    {
        var first = CreateSnapshot(5);
        var second = DiskRoundtrip(first);
        second.Progress[0].ScrollPosition += 25;
        second.CreatedAt = first.CreatedAt.AddMinutes(1);
        var third = DiskRoundtrip(second);
        third.Books[0].Title = "third snapshot";
        third.CreatedAt = second.CreatedAt.AddMinutes(1);

        var checkpoint = _service.EncodeCloudDelta(
            null, first, EncryptionKey, Scope, string.Empty, CheckpointId);
        var deltaOne = _service.EncodeCloudDelta(
            first, second, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        var deltaTwo = _service.EncodeCloudDelta(
            second, third, EncryptionKey, Scope, FirstDeltaId, SecondDeltaId);

        var decodedFirst = _service.DecodeCloudDelta(
            null, checkpoint, EncryptionKey, Scope, DeviceId, string.Empty, CheckpointId);
        var decodedSecond = _service.DecodeCloudDelta(
            decodedFirst, deltaOne, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId);
        var decodedThird = _service.DecodeCloudDelta(
            decodedSecond, deltaTwo, EncryptionKey, Scope, DeviceId, FirstDeltaId, SecondDeltaId);
        AssertSameSnapshot(first, decodedFirst);
        AssertSameSnapshot(second, decodedSecond);
        AssertSameSnapshot(third, decodedThird);

        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            decodedFirst, deltaOne, EncryptionKey, Scope, DeviceId, CheckpointId, SecondDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            decodedSecond, deltaOne, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            decodedFirst, deltaTwo, EncryptionKey, Scope, DeviceId, FirstDeltaId, SecondDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            decodedSecond, deltaTwo, EncryptionKey, Scope, DeviceId, CheckpointId, SecondDeltaId));
    }

    [Fact]
    public void ValidationRejectsNonCanonicalContextAndUnsafeCheckpointTransitions()
    {
        var snapshot = CreateSnapshot(2);
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, string.Empty, Scope, string.Empty, CheckpointId));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope.ToUpperInvariant(), string.Empty, CheckpointId));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope[..63], string.Empty, CheckpointId));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope, FirstDeltaId, FirstDeltaId));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope, string.Empty, FirstDeltaId.ToUpperInvariant()));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope, string.Empty, FirstDeltaId[..31]));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, "z" + Scope[1..], string.Empty, CheckpointId));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, snapshot, EncryptionKey, Scope, FirstDeltaId, FirstDeltaId));
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            snapshot, snapshot, EncryptionKey, Scope, string.Empty, FirstDeltaId));

        var invalidDevice = DiskRoundtrip(snapshot);
        invalidDevice.DeviceId = OtherDeviceId.ToUpperInvariant();
        Assert.Throws<ArgumentException>(() => _service.EncodeCloudDelta(
            null, invalidDevice, EncryptionKey, Scope, string.Empty, CheckpointId));

        var payload = _service.EncodeCloudDelta(
            snapshot, snapshot, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            snapshot, payload, EncryptionKey, Scope.ToUpperInvariant(),
            DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            snapshot, payload, EncryptionKey, "z" + Scope[1..],
            DeviceId, CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            snapshot, payload, EncryptionKey, Scope, DeviceId.ToUpperInvariant(),
            CheckpointId, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            snapshot, payload, EncryptionKey, Scope, DeviceId, string.Empty, FirstDeltaId));
        Assert.Throws<InvalidDataException>(() => _service.DecodeCloudDelta(
            snapshot, payload, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId.ToUpperInvariant()));
    }

    [Fact]
    public void UnknownFieldsSurviveDeltaWhileUnsafeDocumentTransitionsReject()
    {
        var baseline = CreateSnapshot(3);
        var current = DiskRoundtrip(baseline);
        current.ExtensionData!["futureSnapshot"] = JsonSerializer.SerializeToElement(
            new { flag = false, text = "preserved", values = new[] { 1, 2, 3 } });
        current.ExtensionDataVersions!["futureSnapshot"] = baseline.CreatedAt.AddHours(12);
        current.Books[0].ExtensionData!["futureBookField"] =
            JsonSerializer.SerializeToElement("preserved-book");
        current.Books[0].ExtensionDataVersions!["futureBookField"] = baseline.CreatedAt.AddHours(11);
        current.Settings!.ExtensionData!["futureSettings"] =
            JsonSerializer.SerializeToElement(new[] { "a", "b" });
        current.Settings.App.ExtensionData!["futurePreference"] =
            JsonSerializer.SerializeToElement(42);
        current.ReadingDataReset!.ExtensionData!["futureReset"] =
            JsonSerializer.SerializeToElement("preserved-reset");
        current.Annotations[0].ExtensionData!["futureAnnotation"] =
            JsonSerializer.SerializeToElement(new { nested = true });
        current.ReadingStats[0].ExtensionData!["futureStats"] =
            JsonSerializer.SerializeToElement(987654321);
        current.Tombstones[1].ExtensionData!["futureTombstone"] =
            JsonSerializer.SerializeToElement("preserved-tombstone");
        current.TerminalPurges![0].ExtensionData!["futurePurge"] =
            JsonSerializer.SerializeToElement("preserved-purge");
        current.CreatedAt = baseline.CreatedAt.AddMinutes(1);

        var payload = _service.EncodeCloudDelta(
            baseline, current, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        var decoded = _service.DecodeCloudDelta(
            baseline, payload, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId);
        AssertSameSnapshot(current, decoded);
        Assert.Equal("preserved-book",
            decoded.Books[0].ExtensionData!["futureBookField"].GetString());
        Assert.Equal("a",
            decoded.Settings!.ExtensionData!["futureSettings"][0].GetString());
        Assert.Equal(987654321,
            decoded.ReadingStats[0].ExtensionData!["futureStats"].GetInt32());
        Assert.Equal("preserved-reset",
            decoded.ReadingDataReset!.ExtensionData!["futureReset"].GetString());

        var unknownCollection = NewDocument(changed: true);
        AddCollection(unknownCollection, "FutureCollection", NewCollection(false, 0));
        AssertApplyRejects(unknownCollection, null, isDelta: false);

        var nullNonNullable = NewDocument(changed: true);
        AddCollection(nullNonNullable, "Books", NewCollection(isNull: true, count: 0));
        AssertApplyRejects(nullNonNullable, null, isDelta: false);

        var book = current.Books[0];
        var bookValue = JsonSerializer.SerializeToElement(book, JsonOptions);
        var missingIndex = NewDocument(changed: false);
        AddCollection(missingIndex, "Books", NewCollection(false, 1, [
            NewRecord(book.Id.ToString("N"), bookValue, null)
        ]));
        AssertApplyRejects(missingIndex, baseline, isDelta: true);

        var mismatchedKey = NewDocument(changed: false);
        AddCollection(mismatchedKey, "Books", NewCollection(false, 1, [
            NewRecord(Id(5555).ToString("N"), bookValue, 0)
        ]));
        AssertApplyRejects(mismatchedKey, baseline, isDelta: true);
    }

    [Fact]
    public void SizeLimitsAreStrict()
    {
        const long limit = 256L * 1024 * 1024;
        S3SyncService.EnsureCloudDeltaSize(0);
        S3SyncService.EnsureCloudDeltaSize(limit);
        S3SyncService.EnsureCloudDeltaSize(100, 100);
        Assert.Throws<InvalidDataException>(() => S3SyncService.EnsureCloudDeltaSize(limit + 1));
        Assert.Throws<InvalidDataException>(() => S3SyncService.EnsureCloudDeltaSize(-1));
        Assert.Throws<InvalidDataException>(() => S3SyncService.EnsureCloudDeltaSize(101, 100));
    }

    [Theory]
    [InlineData(1000, 3)]
    [InlineData(10000, 5)]
    public void ProgressDeltaSizeDoesNotScaleWithUnchangedBooks(int count, int devices)
    {
        var baseline = new S3SyncSnapshot { DeviceId = DeviceId, MinimumReaderVersion = 6 };
        for (var index = 1; index <= count; index++)
        {
            baseline.Books.Add(new() { Id = Id(index), Title = $"Synthetic {index}" });
            baseline.Files.Add(new() { BookId = Id(index), Id = Id(index + count), Sha256 = Hash(index), FileName = $"{index}.epub" });
        }
        var current = DiskRoundtrip(baseline);
        current.Progress.Add(new() { BookId = Id(1), BookFileId = Id(count + 1), ProgressPercent = 17 });
        var checkpoint = _service.EncodeCloudDelta(null, baseline, EncryptionKey, Scope, "", CheckpointId);
        var delta = _service.EncodeCloudDelta(baseline, current, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        AssertNoPlaintext(delta, Scope, DeviceId, CheckpointId, FirstDeltaId);
        Assert.True(delta.Length < 4096 && delta.Length * 8 < checkpoint.Length);
        for (var i = 1; i < devices; i++)
        {
            var replica = _service.DecodeCloudDelta(null, checkpoint, EncryptionKey, Scope, DeviceId, "", CheckpointId);
            var synced = _service.DecodeCloudDelta(replica, delta, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId);
            Assert.Equal(count, synced.Books.Count);
            Assert.Equal(17, Assert.Single(synced.Progress).ProgressPercent);
        }
    }
}
