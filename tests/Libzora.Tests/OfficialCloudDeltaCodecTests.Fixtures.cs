using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudDeltaCodecTests
{
    private static S3SyncSnapshot CreateSnapshot(int bookCount = 3, string revision = "base")
    {
        var created = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var snapshot = new S3SyncSnapshot
        {
            Version = 6,
            MinimumReaderVersion = 5,
            DeviceId = DeviceId,
            CreatedAt = created,
            TombstonesPrunedBefore = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            ReadingDataReset = new ReadingDataReset(2, Id(900))
            {
                ExtensionData = new(StringComparer.Ordinal)
                {
                    ["futureReset"] = JsonSerializer.SerializeToElement("preserve-reset")
                }
            },
            BlobNamingSalts = [Salt('a'), Salt('b')],
            Settings = new S3SyncSettingsSnapshot
            {
                UpdatedAt = created.AddMinutes(-5),
                AppUpdatedAt = created.AddMinutes(-4),
                App = new S3SyncAppSettings
                {
                    UiLanguage = "en-US",
                    AutoBackupEnabled = true,
                    AutoBackupRetention = 7,
                    DefaultReaderLayout = new ReaderLayoutSettings(FontScale: 1.25),
                    ExtensionData = new(StringComparer.Ordinal)
                    {
                        ["futurePreference"] = JsonSerializer.SerializeToElement("keep-me")
                    },
                    ExtensionDataVersions = new(StringComparer.Ordinal)
                    {
                        ["futurePreference"] = created.AddDays(-3)
                    }
                },
                AppFieldVersions = new(StringComparer.Ordinal)
                {
                    ["UiLanguage"] = new S3AppSettingStamp("v1", Hash(77))
                },
                ExtensionData = new(StringComparer.Ordinal)
                {
                    ["futureSettings"] = JsonSerializer.SerializeToElement("keep-settings")
                },
                ExtensionDataVersions = new(StringComparer.Ordinal)
                {
                    ["futureSettings"] = created.AddDays(-1)
                }
            },
            ExtensionData = new(StringComparer.Ordinal)
            {
                ["futureSnapshot"] = JsonSerializer.SerializeToElement(new { flag = true, count = 3 })
            },
            ExtensionDataVersions = new(StringComparer.Ordinal)
            {
                ["futureSnapshot"] = created.AddDays(-2)
            }
        };

        for (var i = 0; i < bookCount; i++)
        {
            var bookId = Id(1000 + i);
            var fileId = Id(2000 + i);
            snapshot.Books.Add(new S3SyncBook
            {
                Id = bookId,
                Title = $"{revision}-Book-{i}-{Hash(1000 + i)}",
                Authors = $"Author {i}",
                Series = i % 3 == 0 ? $"Series {i}" : null,
                SeriesIndex = i % 3 == 0 ? i + 0.5 : null,
                Description = $"Distinct description {i} {Hash(2000 + i)}",
                Publisher = $"Publisher {i}",
                PublishDate = $"2020-01-{(i % 28) + 1:D2}",
                Isbn = $"978000000{i:D4}",
                PageCount = $"{100 + i}",
                Binding = "Paperback",
                OnlineRating = 4.25,
                OnlineRatingCount = 10 + i,
                Tags = $"tag-{i},shared",
                Category = $"Category {i % 4}",
                IsFavorite = i % 2 == 0,
                ReadingStatus = (LibraryReadingStatus)(i % 3),
                CreatedAt = created.AddDays(-10 - i),
                UpdatedAt = created.AddMinutes(i),
                CoverHash = Hash(3000 + i),
                CoverFileName = $"cover-{i}.jpg",
                SyncVersion = $"{i:D6}-0001",
                LocalCoverPath = $"/Users/secret-local-cover-{i}.jpg",
                ExtensionData = i == 0
                    ? new(StringComparer.Ordinal)
                    {
                        ["futureBookField"] = JsonSerializer.SerializeToElement($"extra-{revision}")
                    }
                    : null,
                ExtensionDataVersions = i == 0
                    ? new(StringComparer.Ordinal)
                    {
                        ["futureBookField"] = created.AddHours(-3)
                    }
                    : null
            });
            snapshot.Files.Add(new S3SyncBookFile
            {
                Id = fileId,
                BookId = bookId,
                Format = "EPUB",
                FileName = $"book-{i}.epub",
                Size = 1000 + i,
                Sha256 = Hash(4000 + i),
                ModifiedAt = created.AddMinutes(i),
                SyncVersion = $"{i:D6}-0002"
            });
            snapshot.Progress.Add(new S3SyncProgress
            {
                BookId = bookId,
                BookFileId = fileId,
                ChapterPath = "chapter.xhtml",
                Fragment = $"frag-{i}",
                ChapterIndex = i,
                ScrollPosition = 10 + i,
                ProgressPercent = 12.5 + i,
                FlowMode = 0,
                ContentPositionJson = $"{{\"position\":{i}}}",
                UpdatedAt = created.AddMinutes(i),
                SyncVersion = $"{i:D6}-0003",
                ExtensionData = i == 0
                    ? new(StringComparer.Ordinal)
                    {
                        ["futureProgress"] = JsonSerializer.SerializeToElement(7)
                    }
                    : null
            });
            snapshot.ReadingStats.Add(CreateStats(i, created));
            snapshot.Layouts.Add(new S3SyncLayout
            {
                BookId = bookId,
                BookFileId = fileId,
                FontScale = 1.25,
                LineHeight = 1.6,
                MaxWidth = 720,
                BodyPadding = 24,
                FontFamily = "Serif",
                AppearanceTheme = ReaderTheme.Classic,
                UpdatedAt = created.AddMinutes(i),
                LayoutUpdatedAt = created.AddMinutes(i),
                ProfileUpdatedAt = created.AddMinutes(i),
                LayoutPartVersion = "layout-1",
                ProfilePartVersion = "profile-1",
                SyncVersion = $"{i:D6}-0004"
            });
        }

        snapshot.ReadingMaterialBooks.Add(new S3SyncBook
        {
            Id = Id(1500),
            Title = "Reading Material " + revision,
            Authors = "Material Author",
            ReadingStatus = LibraryReadingStatus.Reading,
            UpdatedAt = created,
            SyncVersion = "rm-1",
            LocalCoverPath = "/Users/secret-local-material.jpg"
        });
        snapshot.Collections.AddRange([
            new S3SyncCollection
            {
                Id = Id(3000), Name = "Shelf A", CreatedAt = created.AddHours(-5),
                UpdatedAt = created.AddHours(-5), SyncVersion = "c-1"
            },
            new S3SyncCollection
            {
                Id = Id(3001), Name = "Shelf B", CreatedAt = created.AddHours(-4),
                UpdatedAt = created.AddHours(-4), SyncVersion = "c-2"
            },
            new S3SyncCollection
            {
                Id = Id(3002), Name = "Shelf C", CreatedAt = created.AddHours(-3),
                UpdatedAt = created.AddHours(-3), SyncVersion = "c-3"
            }
        ]);
        for (var i = 0; i < Math.Min(bookCount, 3); i++)
        {
            snapshot.CollectionItems.Add(new S3SyncCollectionItem
            {
                CollectionId = Id(3000 + i), BookId = Id(1000 + i),
                AddedAt = created.AddMinutes(-10 - i), SyncVersion = $"ci-{i}"
            });
        }
        snapshot.Annotations.Add(new S3SyncAnnotation
        {
            Id = Id(4000),
            BookId = Id(1000),
            BookFileId = Id(2000),
            ChapterPath = "chapter.xhtml",
            Fragment = "frag-0",
            SelectedText = "selected text",
            Prefix = "pre",
            Suffix = "suf",
            StartOffset = 10,
            EndOffset = 20,
            Color = "#ffcc00",
            UnderlineStyle = "solid",
            Note = $"Secret note {revision}",
            CreatedAt = created,
            UpdatedAt = created,
            SyncVersion = "a-1",
            ExtensionData = new(StringComparer.Ordinal)
            {
                ["futureAnnotation"] = JsonSerializer.SerializeToElement("note-extra")
            }
        });
        if (bookCount > 1)
        {
            snapshot.Annotations.Add(new S3SyncAnnotation
            {
                Id = Id(4001), BookId = Id(1001), BookFileId = Id(2001),
                ChapterPath = "chapter.xhtml", SelectedText = "second", StartOffset = 0,
                EndOffset = 1, CreatedAt = created, UpdatedAt = created, SyncVersion = "a-2"
            });
            snapshot.BookReflections.Add(new S3SyncBookReflection
            {
                BookId = Id(1000), Content = $"Reflection {revision}",
                CreatedAt = created, UpdatedAt = created, SyncVersion = "r-1"
            });
            snapshot.Bookmarks.Add(new S3SyncBookmark
            {
                Id = Id(5000), BookId = Id(1000), BookFileId = Id(2000),
                ChapterPath = "chapter.xhtml", ChapterIndex = 1, ScrollPosition = 100,
                Title = "Bookmark", Quote = "quote", CreatedAt = created, SyncVersion = "b-1"
            });
        }
        snapshot.TrashItems = [
            new S3SyncTrashItem
            {
                Id = Id(6000),
                Kind = LibraryTrashItemKind.Book,
                BookId = Id(1000),
                Title = "Deleted book",
                DeletedAt = created.AddDays(-1),
                Book = new S3SyncBook
                {
                    Id = Id(1000), Title = "Deleted book", UpdatedAt = created.AddDays(-1),
                    ExtensionData = new(StringComparer.Ordinal)
                    {
                        ["futureTrashBook"] = JsonSerializer.SerializeToElement(true)
                    }
                },
                Files = [
                    new S3SyncBookFile
                    {
                        Id = Id(2000), BookId = Id(1000), Sha256 = Hash(4000),
                        ModifiedAt = created.AddDays(-1)
                    }
                ],
                CollectionIds = [Id(3000)],
                CoverHash = Hash(1),
                CoverFileName = "deleted.jpg",
                SyncVersion = "t-1"
            }
        ];
        snapshot.TerminalPurges = [
            new S3SyncTerminalPurge
            {
                EntityKey = " BOOK:" + Hash(3),
                BookId = Id(1000),
                BookFileId = Id(2000),
                PurgedAt = created.AddHours(-12),
                CandidateBlobHashes = [Hash(5)],
                ExtensionData = new(StringComparer.Ordinal)
                {
                    ["futurePurge"] = JsonSerializer.SerializeToElement("purge-extra")
                }
            }
        ];
        snapshot.Tombstones.AddRange([
            new S3SyncTombstone
            {
                EntityType = "book", Key = Id(1000).ToString("N"),
                DeletedAt = created.AddHours(-6), SyncVersion = "tb-1"
            },
            new S3SyncTombstone
            {
                EntityType = "progress", Key = Id(2000).ToString("N"),
                DeletedAt = created.AddHours(-5), ReadingDataResetId = Id(900),
                SyncVersion = "tb-2",
                ExtensionData = new(StringComparer.Ordinal)
                {
                    ["futureTombstone"] = JsonSerializer.SerializeToElement(false)
                }
            },
            new S3SyncTombstone
            {
                EntityType = "collection-item",
                Key = $"{Id(3000):N}|{Id(1000):N}",
                DeletedAt = created.AddHours(-4),
                SyncVersion = "tb-3"
            }
        ]);

        snapshot.LocalFilePaths[Id(2000)] = "/Users/secret-local-library/book.epub";
        snapshot.LocalCoverPaths[Id(1000)] = "/Users/secret-local-library/cover.jpg";
        snapshot.LocalTrashFilePaths["trash"] = "/Users/secret-local-library/trash.epub";
        snapshot.LocalTrashCoverPaths[Id(6000)] = "/Users/secret-local-library/trash.jpg";
        snapshot.LocalDeletionTimes["book"] = created.AddDays(-2);
        snapshot.LocalMutationRevision = 42;
        snapshot.LocalMutationEpoch = "local-epoch-secret";
        snapshot.DeferredProgressBookFileId = Id(2000);
        snapshot.OnlyProgressChanged = true;
        return snapshot;
    }

    private static S3SyncReadingStats CreateStats(int index, DateTimeOffset created) => new()
    {
        BookId = Id(1000 + index),
        BookFileId = Id(2000 + index),
        BookTitle = $"Stats book {index}",
        FileSha256 = Hash(4000 + index),
        CumulativeSeconds = 1000 + index,
        SecondsByDevice = new(StringComparer.Ordinal)
        {
            [DeviceId] = 600 + index,
            [OtherDeviceId] = 400
        },
        SecondsByDateByDevice = new(StringComparer.Ordinal)
        {
            ["2026-12-20"] = new(StringComparer.Ordinal) { [DeviceId] = 600 + index }
        },
        ListeningSecondsByDevice = new(StringComparer.Ordinal) { [DeviceId] = 60 + index },
        ListeningSecondsByDateByDevice = new(StringComparer.Ordinal)
        {
            ["2026-12-20"] = new(StringComparer.Ordinal) { [DeviceId] = 60 + index }
        },
        HasFinished = index % 2 == 0,
        ProgressPercent = 30.5 + index,
        CompletedChapters = 2,
        TotalChapters = 10,
        UpdatedAt = created.AddMinutes(index),
        SyncVersion = $"{index:D6}-0005",
        ExtensionData = index == 0
            ? new(StringComparer.Ordinal)
            {
                ["futureStats"] = JsonSerializer.SerializeToElement(123)
            }
            : null
    };

    private static S3SyncSnapshot DiskRoundtrip(S3SyncSnapshot snapshot)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        return JsonSerializer.Deserialize<S3SyncSnapshot>(bytes, JsonOptions)!;
    }

    private static void AssertSameSnapshot(S3SyncSnapshot expected, S3SyncSnapshot actual)
    {
        Assert.Equal(
            JsonSerializer.Serialize(expected, JsonOptions),
            JsonSerializer.Serialize(actual, JsonOptions));
    }

    private static byte[] MutatePayload(byte[] payload, string mode)
    {
        if (mode == "empty") return [];
        if (mode == "trailing") return [.. payload, 0x42];
        if (mode == "truncated-header") return payload[..16];
        if (mode == "truncated-tag") return payload[..DeltaTagOffset];
        if (mode == "truncated-ciphertext") return payload[..^1];
        var tampered = payload.ToArray();
        switch (mode)
        {
            case "magic": tampered[0] ^= 1; break;
            case "tag": tampered[13] ^= 1; break;
            case "salt": tampered[17] ^= 1; break;
            case "nonce": tampered[33] ^= 1; break;
            case "tag-byte": tampered[DeltaTagOffset] ^= 1; break;
            case "ciphertext": tampered[^1] ^= 1; break;
            default: throw new InvalidOperationException(mode);
        }
        return tampered;
    }


    private static void AssertNoPlaintext(byte[] payload, params string[] forbidden)
    {
        foreach (var text in forbidden)
            Assert.True(payload.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) < 0,
                $"Ciphertext leaked plaintext '{text}'.");
    }

    private static object NewDocument(bool changed)
    {
        var type = typeof(S3SyncService).GetNestedType(
            "CloudDeltaDocument", BindingFlags.NonPublic)!;
        var document = Activator.CreateInstance(type)!;
        SetProperty(type, document, "Format", 7);
        SetProperty(type, document, "SnapshotVersion", 6);
        SetProperty(type, document, "MinimumReaderVersion", 6);
        SetProperty(type, document, "DeviceId", DeviceId);
        SetProperty(type, document, "CreatedAt",
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        SetProperty(type, document, "TombstonesPrunedBefore", null);
        SetProperty(type, document, "ReadingDataReset", null);
        SetProperty(type, document, "BlobNamingSalts", null);
        SetProperty(type, document, "SettingsChanged", changed);
        SetProperty(type, document, "Settings", null);
        SetProperty(type, document, "ExtensionDataChanged", changed);
        SetProperty(type, document, "ExtensionData", null);
        SetProperty(type, document, "ExtensionDataVersionsChanged", changed);
        SetProperty(type, document, "ExtensionDataVersions", null);
        return document;
    }

    private static object NewCollection(
        bool isNull,
        int count,
        IEnumerable<object>? upserts = null,
        IEnumerable<string>? deletes = null,
        IEnumerable<string>? order = null)
    {
        var type = typeof(S3SyncService).GetNestedType(
            "CloudDeltaCollection", BindingFlags.NonPublic)!;
        var collection = Activator.CreateInstance(type)!;
        SetProperty(type, collection, "Null", isNull);
        SetProperty(type, collection, "Count", count);
        var upsertList = (IList)type.GetProperty("Upserts")!.GetValue(collection)!;
        foreach (var upsert in upserts ?? []) upsertList.Add(upsert);
        var deleteList = (IList)type.GetProperty("Deletes")!.GetValue(collection)!;
        foreach (var delete in deletes ?? []) deleteList.Add(delete);
        SetProperty(type, collection, "Order", order is null ? null : order.ToList());
        return collection;
    }

    private static object NewRecord(string key, JsonElement value, int? index)
    {
        var type = typeof(S3SyncService).GetNestedType(
            "CloudDeltaRecord", BindingFlags.NonPublic)!;
        var record = Activator.CreateInstance(type)!;
        SetProperty(type, record, "Key", key);
        SetProperty(type, record, "Value", value);
        SetProperty(type, record, "Index", index);
        return record;
    }

    private static void AddCollection(object document, string name, object collection)
    {
        var collections = (IDictionary)document.GetType()
            .GetProperty("Collections")!.GetValue(document)!;
        collections[name] = collection;
    }

    private static void SetProperty(Type type, object target, string name, object? value)
    {
        type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic)!.SetValue(target, value);
    }

    private static void AssertApplyRejects(
        object document,
        S3SyncSnapshot? previous,
        bool isDelta)
    {
        var method = typeof(S3SyncService).GetMethod(
            "ApplyCloudDeltaDocument", BindingFlags.Static | BindingFlags.NonPublic)!;
        var exception = Assert.Throws<TargetInvocationException>(
            () => method.Invoke(null, [previous, document, DeviceId, isDelta]));
        Assert.IsType<InvalidDataException>(exception.InnerException);
    }

    private static Guid Id(int value) =>
        Guid.Parse($"00000000-0000-0000-0000-{value:D12}");

    private static string Hash(int value) =>
        $"{value:x8}".PadLeft(64, '0');

    private static string Salt(char value) => new(value, 64);
}
