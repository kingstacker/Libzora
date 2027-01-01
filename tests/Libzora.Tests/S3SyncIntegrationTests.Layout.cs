using System.Reflection;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    private static readonly ReaderLayoutSettings BookTypography = new(
        FontScale: 1.25, LineHeight: 2.1, MaxWidth: 940, BodyPadding: 34,
        FontFamily: "Serif", FlowMode: 1, TwoPageMode: true)
    {
        ParagraphIndent = true, TypographyMode = ReaderTypographyMode.Original,
        ParagraphSpacing = 0.75, AlignLeft = true
    };

    private static readonly ReaderAppearanceSettings BookAppearance = new()
    {
        Theme = ReaderTheme.Green, PaperEnabled = true, PaperStrength = 0.62, FibersEnabled = true
    };

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task DuplicateFileRetainsPositionAndIndependentLayoutAndProfile(bool existing, bool sourceLayoutWins)
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        var target = await device.AddBookAsync(time.AddMinutes(1));
        var source = await device.AddBookAsync(time);
        string PathFor(Guid id) => Path.Combine(device.Paths.Library, id.ToString("N"), "book.epub");
        File.Copy(PathFor(target.BookId), PathFor(source.BookId), overwrite: true);
        // The SQLite unique index is case-sensitive. Legacy copies can carry
        // the same digest with different casing and must be consolidated.
        await device.SqlAsync("UPDATE BookFiles SET Sha256=$hash WHERE Id=$source;",
            ("$hash", target.Hash.ToUpperInvariant()), ("$source", source.FileId.ToString()));

        var layoutTime = time.AddMinutes(2);
        var profileTime = time.AddMinutes(3);
        const string position = "{\"chapter\":\"precise\",\"offset\":843}";
        async Task SaveRow(Guid bookId, Guid fileId, bool isSource)
        {
            var layoutWins = !existing || isSource == sourceLayoutWins;
            var profileWins = !existing || !layoutWins;
            await device.Reader.SaveBookLayoutProfileAsync(new(bookId, fileId, profileWins,
                layoutWins ? BookTypography : new(), profileWins ? BookAppearance : new()));
            await device.SqlAsync("""
                UPDATE ReaderLayoutSettings SET LayoutUpdatedAt=$layout, ProfileUpdatedAt=$profile, UpdatedAt=$updated
                WHERE BookFileId=$file;
                INSERT INTO ReaderProgress(BookId, BookFileId, ChapterPath, ContentPositionJson, UpdatedAt)
                VALUES ($book, $file, 'chapter.xhtml', $position, $progress);
                """, ("$layout", (layoutWins ? layoutTime : time).ToString("O")),
                ("$profile", (profileWins ? profileTime : time).ToString("O")),
                ("$updated", (profileWins ? profileTime : layoutTime).ToString("O")),
                ("$file", fileId.ToString()), ("$book", bookId.ToString()),
                ("$position", layoutWins ? position : "{}"), ("$progress", (layoutWins ? layoutTime : time).ToString("O")));
        }
        if (existing) await SaveRow(target.BookId, target.FileId, false);
        await SaveRow(source.BookId, source.FileId, true);
        Assert.False((await device.SyncAsync()).IsPartial);
        Assert.Equal(1, await device.BookCountAsync());
        var snapshot = bucket.Snapshot(device.SnapshotKey);
        var layout = Assert.Single(snapshot.Layouts);
        Assert.Equal(target.BookId, layout.BookId);
        Assert.Equal(target.FileId, layout.BookFileId);
        Assert.Equal(layoutTime, layout.LayoutUpdatedAt);
        Assert.Equal(profileTime, layout.ProfileUpdatedAt);
        Assert.Equal(profileTime, layout.UpdatedAt);
        var progress = Assert.Single(snapshot.Progress);
        Assert.Equal(target.FileId, progress.BookFileId);
        Assert.Equal(position, progress.ContentPositionJson);
        Assert.Equal(new ReaderBookLayoutProfile(target.BookId, target.FileId, true, BookTypography, BookAppearance),
            await device.Reader.GetBookLayoutProfileAsync(target.BookId, target.FileId));
    }

    [Fact]
    public async Task TypographyRoundTripsAndExplicitDefaultsResetWithoutChangingProfileVersion()
    {
        var bucket = new MemoryBucket();
        await using var writer = await Device.CreateAsync(bucket);
        await using var reader = await Device.CreateAsync(bucket);
        var book = await writer.AddBookAsync();
        var original = new ReaderBookLayoutProfile(book.BookId, book.FileId, true, BookTypography, BookAppearance);
        await writer.Reader.SaveBookLayoutProfileAsync(original);
        await writer.SyncAsync();
        var before = Assert.Single(bucket.Snapshot(writer.SnapshotKey).Layouts);
        Assert.Equal(ReaderTypographyMode.Original, before.TypographyMode);
        Assert.Equal(0.75, before.ParagraphSpacing);
        Assert.True(before.AlignLeft);
        await reader.SyncAsync();
        Assert.Equal(original, await reader.Reader.GetBookLayoutProfileAsync(book.BookId, book.FileId));

        var reset = BookTypography with { TypographyMode = ReaderTypographyMode.Smart, ParagraphSpacing = 0, AlignLeft = false };
        await writer.Reader.SaveLayoutSettingsAsync(book.BookId, book.FileId, reset);
        await writer.SyncAsync();
        var after = Assert.Single(bucket.Snapshot(writer.SnapshotKey).Layouts);
        Assert.Equal(ReaderTypographyMode.Smart, after.TypographyMode);
        Assert.Equal(0d, after.ParagraphSpacing);
        Assert.False(after.AlignLeft);
        Assert.NotEqual(before.LayoutPartVersion, after.LayoutPartVersion);
        Assert.Equal(before.ProfilePartVersion, after.ProfilePartVersion);
        await reader.SyncAsync();
        Assert.Equal(original with { Layout = reset }, await reader.Reader.GetBookLayoutProfileAsync(book.BookId, book.FileId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyLayoutEditKeepsLocalTypographyAndNewerAppearanceAndForwardsUnknownFields(bool forwarded)
    {
        var bucket = new MemoryBucket();
        await using var peer = await Device.CreateAsync(bucket);
        await using var local = await Device.CreateAsync(bucket);
        var book = await peer.AddBookAsync();
        await peer.Reader.SaveLayoutSettingsAsync(book.BookId, book.FileId, new());
        await peer.SyncAsync();
        await local.SyncAsync();
        await local.Reader.SaveBookLayoutProfileAsync(new(book.BookId, book.FileId, true, BookTypography, BookAppearance));
        var legacy = bucket.Snapshot(peer.SnapshotKey);
        var row = Assert.Single(legacy.Layouts);
        row.LayoutPartVersion = null;
        row.LayoutUpdatedAt = row.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        row.FontScale = 1.6;
        if (forwarded)
        {
            var originalTime = row.UpdatedAt.AddDays(-1);
            row.ExtensionDataVersions = new()
            {
                [nameof(row.TypographyMode)] = originalTime, [nameof(row.ParagraphSpacing)] = originalTime,
                [nameof(row.AlignLeft)] = originalTime
            };
        }
        else
        {
            row.TypographyMode = null;
            row.ParagraphSpacing = null;
            row.AlignLeft = null;
        }
        row.ExtensionData = new() { ["FutureGrid"] = JsonSerializer.SerializeToElement(42) };
        bucket.Objects[peer.SnapshotKey] = MemoryBucket.Encode(legacy);
        await local.SyncAsync();
        var updated = await local.Reader.GetBookLayoutProfileAsync(book.BookId, book.FileId);
        Assert.NotNull(updated);
        Assert.True(updated.UseBookOverride);
        Assert.Equal(BookAppearance, updated.Appearance);
        Assert.Equal(1.6, updated.Layout.FontScale);
        Assert.Equal(ReaderTypographyMode.Original, updated.Layout.TypographyMode);
        Assert.Equal(0.75, updated.Layout.ParagraphSpacing);
        Assert.True(updated.Layout.AlignLeft);
        var published = Assert.Single(bucket.Snapshot(local.SnapshotKey).Layouts);
        Assert.Equal(42, published.ExtensionData!["FutureGrid"].GetInt32());
        Assert.Equal(row.UpdatedAt, published.ExtensionDataVersions!["FutureGrid"]);
    }

    [Fact]
    public async Task NewDeviceMergesPartialTypographyByLayoutTimeIndependentlyOfProfileTime()
    {
        var bucket = new MemoryBucket();
        await using var first = await Device.CreateAsync(bucket);
        await using var second = await Device.CreateAsync(bucket);
        await using var reader = await Device.CreateAsync(bucket);
        var book = await first.AddBookAsync();
        await first.Reader.SaveBookLayoutProfileAsync(new(book.BookId, book.FileId, true, BookTypography, BookAppearance));
        await first.SyncAsync();
        var snapshot = bucket.Snapshot(first.SnapshotKey);
        var row = Assert.Single(snapshot.Layouts);
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        row.LayoutPartVersion = row.ProfilePartVersion = null;
        row.LayoutUpdatedAt = time;
        row.ProfileUpdatedAt = row.UpdatedAt = time.AddMinutes(3);
        bucket.Objects[first.SnapshotKey] = MemoryBucket.Encode(snapshot);
        snapshot.DeviceId = second.Id;
        row.LayoutUpdatedAt = row.UpdatedAt = time.AddMinutes(2);
        row.ProfileUpdatedAt = time;
        row.UseBookOverride = false;
        row.AppearanceTheme = ReaderTheme.Classic;
        row.FontScale = 1.1;
        row.TypographyMode = null;
        row.ParagraphSpacing = 0;
        row.AlignLeft = null;
        bucket.Objects[second.SnapshotKey] = MemoryBucket.Encode(snapshot);
        await reader.SyncAsync();
        Assert.Equal(new ReaderBookLayoutProfile(book.BookId, book.FileId, true,
            BookTypography with { FontScale = 1.1, ParagraphSpacing = 0 }, BookAppearance),
            await reader.Reader.GetBookLayoutProfileAsync(book.BookId, book.FileId));
    }

    [Fact]
    public async Task PreUpgradeIncrementalBaselineRefreshesUnchangedTypographyAndVersionsOnlyTheEditedPart()
    {
        await using var device = await Device.CreateAsync(new MemoryBucket());
        var book = await device.AddBookAsync();
        await device.Reader.SaveBookLayoutProfileAsync(new(book.BookId, book.FileId, true, BookTypography, BookAppearance));
        var method = typeof(S3SyncService).GetMethod("CaptureSnapshotWithBaselineAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<S3SyncSnapshot> Capture(S3SyncSnapshot? baseline) => (Task<S3SyncSnapshot>)method.Invoke(device.Service,
            [device.Id, Array.Empty<S3SyncTombstone>(), CancellationToken.None, baseline, baseline?.CreatedAt, false])!;
        var baseline = await Capture(null);
        var old = Assert.Single(baseline.Layouts);
        old.TypographyMode = null;
        old.ParagraphSpacing = null;
        old.AlignLeft = null;
        var upgraded = await Capture(baseline);
        var refreshed = Assert.Single(upgraded.Layouts);
        Assert.Equal(ReaderTypographyMode.Original, refreshed.TypographyMode);
        Assert.Equal(0.75, refreshed.ParagraphSpacing);
        Assert.True(refreshed.AlignLeft);
        Assert.Equal(old.LayoutPartVersion, refreshed.LayoutPartVersion);
        Assert.Equal(old.ProfilePartVersion, refreshed.ProfilePartVersion);

        // Re-read a layout-only change with unchanged timestamps. Its content
        // must invalidate the layout clock even when no other column changed.
        await device.SqlAsync("UPDATE ReaderLayoutSettings SET ParagraphSpacing=1.25;");
        upgraded.CreatedAt = DateTimeOffset.UnixEpoch;
        var changed = Assert.Single((await Capture(upgraded)).Layouts);
        Assert.Equal(1.25, changed.ParagraphSpacing);
        Assert.NotEqual(refreshed.LayoutPartVersion, changed.LayoutPartVersion);
        Assert.Equal(refreshed.ProfilePartVersion, changed.ProfilePartVersion);
    }
}
