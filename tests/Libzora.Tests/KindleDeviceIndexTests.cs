using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class KindleDeviceIndexTests
{
    [Theory]
    [InlineData("foo.azw3", "documents", "documents/foo.azw3")]
    [InlineData(@"documents\sub\foo.azw3", "documents", "documents/sub/foo.azw3")]
    [InlineData("documents/foo.azw3", "documents", "documents/foo.azw3")]
    [InlineData("/documents/foo.azw3", "documents/", "documents/foo.azw3")]
    [InlineData("book.epub", "", "book.epub")]
    public void NormalizeKeyUnifiesTransportPaths(string relativePath, string booksDirectory, string expected)
    {
        Assert.Equal(expected, KindleDeviceIndex.NormalizeKey(relativePath, booksDirectory));
    }

    [Fact]
    public void EntryMatchesAllowsFatAndMtpTimestampToleranceAndRejectsSizeOrLargeDrift()
    {
        var baseTime = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var entry = new KindleDeviceIndexEntry
        {
            RelativePath = "documents/book.azw3",
            Size = 1024,
            ModifiedAt = baseTime
        };

        Assert.True(entry.Matches(1024, baseTime));
        Assert.True(entry.Matches(1024, baseTime.AddSeconds(2)));
        Assert.True(entry.Matches(1024, baseTime.AddSeconds(-2.5)));
        Assert.True(entry.Matches(1024, baseTime.AddHours(1)));
        Assert.True(entry.Matches(1024, baseTime.AddHours(8)));
        Assert.True(entry.Matches(1024, baseTime.AddHours(-8)));
        Assert.True(entry.Matches(1024, baseTime.AddHours(16)));
        Assert.True(entry.Matches(1024, baseTime.AddMinutes(330)));
        Assert.True(entry.Matches(1024, baseTime.AddMinutes(345)));
        Assert.True(entry.Matches(1024, baseTime.AddHours(28)));
        Assert.False(entry.Matches(1024, baseTime.AddSeconds(3)));
        Assert.False(entry.Matches(1024, baseTime.AddMinutes(5)));
        Assert.False(entry.Matches(1024, baseTime.AddMinutes(14)));
        Assert.False(entry.Matches(1024, baseTime.AddHours(29)));
        Assert.False(entry.Matches(1025, baseTime));
        Assert.False(entry.Matches(1024, null));

        var nullTimeEntry = new KindleDeviceIndexEntry { Size = 1024, ModifiedAt = null };
        Assert.True(nullTimeEntry.Matches(1024, null));
        Assert.False(nullTimeEntry.Matches(1024, baseTime));
    }

    [Fact]
    public void BuildUpdatedDetectsChangesPreservesDeviceIdAndOmitsSensitiveFields()
    {
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var entries = new[]
        {
            new KindleScanCacheEntry
            {
                DeviceIdentity = "SN-123",
                RelativePath = @"alpha.azw3",
                Size = 2048,
                ModifiedAt = now,
                Format = "azw3",
                Sha256 = "hash-alpha",
                Title = "Alpha Book",
                Authors = "Author A",
                CoverPath = @"C:\Users\secret\covers\alpha.jpg",
                ThumbnailFileName = "thumbnail_ASIN1_EBOK_portrait.jpg",
                IsDictionary = false
            }
        };

        var (firstDoc, firstChanged) = KindleDeviceIndex.BuildUpdated(null, entries, "documents");
        Assert.True(firstChanged);
        Assert.False(string.IsNullOrWhiteSpace(firstDoc.DeviceId));
        var indexed = Assert.Single(firstDoc.Entries);
        Assert.Equal("documents/alpha.azw3", indexed.RelativePath);
        Assert.Equal("thumbnail_ASIN1_EBOK_portrait.jpg", indexed.ThumbnailFileName);

        var json = KindleDeviceIndex.Serialize(firstDoc);
        Assert.DoesNotContain("CoverPath", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SN-123", json, StringComparison.OrdinalIgnoreCase);

        // Identical scan with different slash/prefix style must report Changed == false.
        var sameScanFromMassStorage = new[]
        {
            new KindleScanCacheEntry
            {
                DeviceIdentity = "DRIVE-E",
                RelativePath = @"documents\alpha.azw3",
                Size = 2048,
                ModifiedAt = now.AddSeconds(1.5),
                Format = "azw3",
                Sha256 = "hash-alpha",
                Title = "Alpha Book",
                Authors = "Author A",
                ThumbnailFileName = "thumbnail_ASIN1_EBOK_portrait.jpg",
                HasEmbeddedCover = true,
                IsDictionary = false
            }
        };
        var (unchangedDoc, secondChanged) = KindleDeviceIndex.BuildUpdated(firstDoc, sameScanFromMassStorage, "documents");
        Assert.False(secondChanged);
        Assert.Equal(firstDoc.DeviceId, unchangedDoc.DeviceId);

        // Adding a book flips Changed == true while preserving DeviceId.
        var addedScan = sameScanFromMassStorage.Append(new KindleScanCacheEntry
        {
            RelativePath = "documents/beta.epub",
            Size = 512,
            ModifiedAt = now,
            Format = "epub",
            Sha256 = "hash-beta",
            Title = "Beta Book",
            Authors = "Author B"
        });
        var (updatedDoc, thirdChanged) = KindleDeviceIndex.BuildUpdated(firstDoc, addedScan, "documents");
        Assert.True(thirdChanged);
        Assert.Equal(firstDoc.DeviceId, updatedDoc.DeviceId);
        Assert.Equal(2, updatedDoc.Entries.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not valid json")]
    [InlineData("{\"Version\":99,\"Entries\":[]}")]
    public void TryParseRejectsCorruptOrUnsupportedIndex(string? payload)
    {
        Assert.Null(KindleDeviceIndex.TryParse(payload));
    }

    private static readonly KindleReadingBaseline Baseline = new(42, new string('A', 64), new string('B', 64), 2,
        new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero), 37.125);

    private static KindleScanCacheEntry ScanEntry(string path = "book.azw3") => new()
    {
        DeviceIdentity = "private-hardware-id", RelativePath = path, Format = "azw3", Size = 321,
        Sha256 = new string('c', 64), ModifiedAt = Baseline.LastSyncedAt, Title = "Book"
    };

    private static KindleBook Book(Guid id, string path = "documents/book.azw3") => new()
    {
        ReadingDeviceId = id, RelativePath = path, Format = "AZW3", Size = 321,
        Sha256 = new string('C', 64), ModifiedAt = Baseline.LastSyncedAt.AddHours(8)
    };

    [Fact]
    public void MetadataRebuildCarriesOnlyValidSameBookBaselinesAndNeverCopiesBookContent()
    {
        var entry = ScanEntry();
        var (index, _) = KindleDeviceIndex.BuildUpdated(null, [entry], "documents");
        Assert.DoesNotContain("ReadingSync", KindleDeviceIndex.Serialize(index));
        var book = Book(Guid.Parse(index.DeviceId));
        book.Title = "excerpt-private";
        Assert.True(KindleDeviceIndex.TryApplyUpdates(index, "documents", [new(book, null, Baseline)]));
        var json = KindleDeviceIndex.Serialize(index);
        Assert.DoesNotContain("excerpt-private", json);
        Assert.DoesNotContain("private-hardware-id", json);
        using var tree = JsonDocument.Parse(json);
        var fields = tree.RootElement.GetProperty("Entries")[0].GetProperty("ReadingSync");
        Assert.Equal(["Edition", "KindlePosition", "LastSyncedAt", "LibzoraPositionFingerprint", "ProgressPercent", "SyncRevision"],
            fields.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var parsed = KindleDeviceIndex.TryParse(json)!;
        var (same, changed) = KindleDeviceIndex.BuildUpdated(parsed, [entry], "documents");
        Assert.False(changed);
        Assert.Equal(Baseline, Assert.Single(same.Entries).ReadingSync);
        entry.Title = "Retitled";
        var (rebuilt, _) = KindleDeviceIndex.BuildUpdated(parsed, [entry], "documents");
        Assert.Equal(Baseline, Assert.Single(rebuilt.Entries).ReadingSync);
        var (partial, _) = KindleDeviceIndex.BuildUpdated(parsed, [], "documents", [book]);
        Assert.Equal(Baseline, Assert.Single(partial.Entries).ReadingSync);
        entry.Sha256 = new string('d', 64);
        var (replaced, _) = KindleDeviceIndex.BuildUpdated(parsed, [entry], "documents");
        Assert.Null(Assert.Single(replaced.Entries).ReadingSync);
        book.Sha256 = entry.Sha256;
        KindleDeviceIndex.ApplyReadingIndex(parsed, [book], "documents");
        Assert.Null(book.ReadingSync);
        Assert.Empty(KindleDeviceIndex.BuildUpdated(parsed, [], "documents", [book]).Document.Entries);
        parsed.Version++;
        var (unknown, _) = KindleDeviceIndex.BuildUpdated(parsed, [ScanEntry()], "documents");
        Assert.Null(Assert.Single(unknown.Entries).ReadingSync);
        Assert.NotEqual(parsed.DeviceId, unknown.DeviceId);
    }

    [Fact]
    public void InvalidValuesAndStaleBatchesLeaveEveryEntryAlone()
    {
        var (index, _) = KindleDeviceIndex.BuildUpdated(null, [ScanEntry(), ScanEntry("second.azw3")], "documents");
        var id = Guid.Parse(index.DeviceId);
        var first = Book(id);
        var second = Book(id, "second.azw3");
        index.Entries[1].ReadingSync = Baseline;
        var before = KindleDeviceIndex.Serialize(index);
        foreach (var invalid in new[]
        {
            Baseline with { KindlePosition = -1 }, Baseline with { ProgressPercent = double.NaN },
            Baseline with { ProgressPercent = 101 }, Baseline with { SyncRevision = 0 },
            Baseline with { LastSyncedAt = default }, Baseline with { Edition = new string('b', 64) },
            Baseline with { LibzoraPositionFingerprint = "private-quote" }
        })
            Assert.False(KindleDeviceIndex.TryApplyUpdates(index, "documents", [new(first, null, invalid)]));
        foreach (var invalid in new KindleReadingIndexUpdate[]
        {
            new(second, null, Baseline), new(second, Baseline, Baseline), new(Book(Guid.NewGuid()), null, Baseline),
            new(Book(id, "missing.azw3"), null, Baseline), new(Book(id, "BOOK.AZW3"), null, Baseline)
        })
            Assert.False(KindleDeviceIndex.TryApplyUpdates(index, "documents", [new(first, null, Baseline), invalid]));
        Assert.Equal(before, KindleDeviceIndex.Serialize(index));
    }

    [Theory]
    [InlineData(KindleTransport.Mtp, "documents/book.azw3")]
    [InlineData(KindleTransport.Wpd, "book.azw3")]
    public void PortableBatchCommitsOnceAndRejectsStaleOrMalformedRecords(KindleTransport transport, string path)
    {
        var device = new KindleDevice { Transport = transport };
        var (index, _) = KindleDeviceIndex.BuildUpdated(null, [ScanEntry(), ScanEntry("second.azw3")], "documents");
        var store = new PortableIndex(index);
        var book = Book(Guid.Parse(index.DeviceId), path);
        var second = Book(book.ReadingDeviceId, "second.azw3");
        var other = Baseline with { KindlePosition = 20 };
        Assert.True(store.SaveReading(device, [new(book, null, Baseline), new(second, null, other)], default));
        Assert.Single(store.Files);
        Assert.Equal(1, store.Commits);
        Assert.False(store.SaveReading(device, [new(book, null, Baseline)], default));
        var parsed = store.Read(default)!;
        KindleDeviceIndex.ApplyReadingIndex(parsed, [book, second], "documents");
        Assert.Equal(Baseline, book.ReadingSync);
        Assert.Equal(other, second.ReadingSync);
        store.SetText(KindleDeviceIndex.Serialize(parsed).Replace("\"KindlePosition\":42", "\"Unknown\":42"));
        KindleDeviceIndex.ApplyReadingIndex(store.Read(default), [book, second], "documents");
        Assert.Null(book.ReadingSync);
        Assert.Equal(other, second.ReadingSync);
        Assert.False(store.SaveReading(device, [new(book, null, Baseline)], default));
        Assert.Equal(1, store.Commits);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    public void PortableCannotReplaceAnAmbiguousRootObject(string failure)
    {
        var (index, _) = KindleDeviceIndex.BuildUpdated(null, [ScanEntry()], "documents");
        var book = Book(Guid.Parse(index.DeviceId));
        var store = new PortableIndex(index) { Failure = failure };
        if (failure == "duplicate") store.Files.Add(KindleDeviceIndex.FileName.ToUpperInvariant(), [1]);
        var original = store.Files[KindleDeviceIndex.FileName];
        Assert.False(store.SaveReading(new KindleDevice { Transport = KindleTransport.Wpd },
            [new(book, null, Baseline)], default));
        Assert.Same(original, store.Files[KindleDeviceIndex.FileName]);
        Assert.Equal(0, store.Commits);
    }

    [Fact]
    public void DelayedMetadataScanCannotEraseAnotherClientsBaseline()
    {
        var device = new KindleDevice { Transport = KindleTransport.Mtp };
        var (index, _) = KindleDeviceIndex.BuildUpdated(null, [ScanEntry()], "documents");
        var book = Book(Guid.Parse(index.DeviceId));
        var store = new PortableIndex(index);
        var observed = store.Read(default);
        index.Entries[0].ReadingSync = Baseline;
        store.SetText(KindleDeviceIndex.Serialize(index));
        var enriched = ScanEntry();
        enriched.Title = "Updated metadata";
        store.FinishScan(device, observed, [enriched], [book], [book], default);
        Assert.Equal(0, store.Commits);
        Assert.Equal(Baseline, book.ReadingSync);
        Assert.Equal(Baseline, Assert.Single(store.Read(default)!.Entries).ReadingSync);
        Assert.Single(store.Files);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("corrupt")]
    [InlineData("interrupted")]
    public void PortableVerifiesStagingAndFinalBytesAndRecoversOriginal(string failure)
    {
        var device = new KindleDevice { Transport = KindleTransport.Wpd };
        var (index, _) = KindleDeviceIndex.BuildUpdated(null, [ScanEntry()], "documents");
        var book = Book(Guid.Parse(index.DeviceId));
        var store = new PortableIndex(index) { Failure = failure };
        var expected = store.Files[KindleDeviceIndex.FileName];
        Assert.False(store.SaveReading(device, [new(book, null, Baseline)], default));
        Assert.Single(store.Files);
        if (failure == "stale")
        {
            Assert.Equal(0, store.Commits);
            Assert.Equal("concurrent edit", Assert.Single(store.Read(default)!.Entries).Title);
        }
        else Assert.Equal(expected, store.Files[KindleDeviceIndex.FileName]);
    }

    private sealed class PortableIndex(KindleDeviceIndexDocument initial) : KindleDeviceIndex.Portable<string>
    {
        public string? Failure { get; init; }
        public int Commits { get; private set; }
        public Dictionary<string, byte[]> Files { get; } = new()
        {
            [KindleDeviceIndex.FileName] = System.Text.Encoding.UTF8.GetBytes(KindleDeviceIndex.Serialize(initial))
        };

        public void SetText(string text) => Files[KindleDeviceIndex.FileName] = System.Text.Encoding.UTF8.GetBytes(text);
        protected override IEnumerable<Entry> Root(CancellationToken token) => Files.Select(pair =>
            new Entry(pair.Key, pair.Key, pair.Key,
                Failure == "oversized" ? KindleDeviceIndex.MaximumIndexBytes + 1 : pair.Value.Length, Failure == "folder"));
        protected override void Delete(string file) => Files.Remove(file);
        protected override void Download(string file, string destination, CancellationToken token) =>
            File.WriteAllBytes(destination, Files[file]);

        protected override void Upload(string source, string name, CancellationToken token)
        {
            var bytes = File.ReadAllBytes(source);
            if (name != KindleDeviceIndex.FileName && Failure == "stale")
            {
                initial.Entries[0].Title = "concurrent edit";
                SetText(KindleDeviceIndex.Serialize(initial));
            }
            if (name == KindleDeviceIndex.FileName && ++Commits == 1)
            {
                if (Failure == "interrupted") throw new IOException();
                if (Failure == "corrupt") bytes[0] = 0;
            }
            Files.Add(name, bytes);
        }
    }

    [Fact]
    public void ProfileHelpersExposeRootIndexAndDirectorySkippingRules()
    {
        Assert.True(ReaderDeviceProfiles.Kindle.SupportsRootIndex);
        Assert.False(ReaderDeviceProfiles.Kobo.SupportsRootIndex);

        Assert.True(ReaderDeviceProfiles.Kindle.ShouldSkipBookDirectory("Book.sdr", isRootLevel: true));
        Assert.True(ReaderDeviceProfiles.Kindle.ShouldSkipBookDirectory(".hidden", isRootLevel: true));
        Assert.True(ReaderDeviceProfiles.Kindle.ShouldSkipBookDirectory("system", isRootLevel: false));
        Assert.True(ReaderDeviceProfiles.Kindle.ShouldSkipBookDirectory("fonts", isRootLevel: true));
        Assert.True(ReaderDeviceProfiles.Kindle.ShouldSkipBookDirectory("dictionaries", isRootLevel: true));
        Assert.False(ReaderDeviceProfiles.Kindle.ShouldSkipBookDirectory("Fiction", isRootLevel: true));
    }

    [Fact]
    public void AnnotationReadCacheHitsOnMatchingFingerprintAndInvalidatesDevice()
    {
        var cache = new KindleAnnotationReadCache();
        var fp1 = KindleAnnotationReadCache.BuildFingerprint(
            "DEV-1",
            100,
            [("system/ksdk/.annotations/amzn1.account.A/ksdk_annotation_v1.db", 4096, 1000L)],
            ["book.sdr"]);
        var fp2 = KindleAnnotationReadCache.BuildFingerprint(
            "DEV-1",
            100,
            [("system/ksdk/.annotations/amzn1.account.A/ksdk_annotation_v1.db", 4096, 2000L)],
            ["book.sdr"]);

        IReadOnlyList<KindleClipping> notes = [new KindleClipping { Id = "k1", BookTitle = "Test" }];
        cache.Set("DEV-1", fp1, notes);

        Assert.True(cache.TryGet("DEV-1", fp1, out var hit));
        Assert.Single(hit);
        Assert.False(cache.TryGet("DEV-1", fp2, out _));
        Assert.False(cache.TryGet("DEV-2", fp1, out _));

        cache.InvalidateDevice("DEV-1");
        Assert.False(cache.TryGet("DEV-1", fp1, out _));
    }

    [Fact]
    public void BuildUpdatedPreservesMissingEnrichedEntriesStillPresentOnDeviceAndDropsDeleted()
    {
        var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var existing = new KindleDeviceIndexDocument
        {
            Version = KindleDeviceIndex.CurrentVersion,
            DeviceId = "DEV-ID",
            UpdatedAt = now.AddMinutes(-10),
            Entries =
            [
                new KindleDeviceIndexEntry
                {
                    RelativePath = "documents/timed-out.azw3",
                    Size = 1000,
                    ModifiedAt = now,
                    Format = "azw3",
                    Sha256 = "hash-timed-out",
                    Title = "Timed Out Book",
                    Authors = "Author",
                    HasEmbeddedCover = true
                },
                new KindleDeviceIndexEntry
                {
                    RelativePath = "documents/deleted.azw3",
                    Size = 2000,
                    ModifiedAt = now,
                    Format = "azw3",
                    Sha256 = "hash-deleted",
                    Title = "Deleted Book",
                    Authors = "Author"
                }
            ]
        };

        var enumerated = new[]
        {
            new KindleBook { RelativePath = "documents/timed-out.azw3", Size = 1000, ModifiedAt = now },
            new KindleBook { RelativePath = "documents/new.azw3", Size = 3000, ModifiedAt = now }
        };
        var currentEntries = new[]
        {
            new KindleScanCacheEntry
            {
                RelativePath = "documents/new.azw3",
                Size = 3000,
                ModifiedAt = now,
                Format = "azw3",
                Sha256 = "hash-new",
                Title = "New Book",
                Authors = "Author",
                HasEmbeddedCover = true
            }
        };

        var (updated, changed) = KindleDeviceIndex.BuildUpdated(existing, currentEntries, "documents", enumerated);
        Assert.True(changed);
        Assert.Equal("DEV-ID", updated.DeviceId);
        Assert.Equal(2, updated.Entries.Count);
        var preserved = Assert.Single(updated.Entries, e => e.RelativePath == "documents/timed-out.azw3");
        Assert.Equal("hash-timed-out", preserved.Sha256);
        Assert.True(preserved.HasEmbeddedCover);
        Assert.DoesNotContain(updated.Entries, e => e.RelativePath == "documents/deleted.azw3");
        Assert.Contains(updated.Entries, e => e.RelativePath == "documents/new.azw3" && e.HasEmbeddedCover);
    }
}
