using System.Text.Json;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class WidgetSnapshotPublisherTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"libzora-widget-group-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ContinueWidgetsFollowReaderSwitchesBeforeProgressIsSaved()
    {
        var paths = new AppPaths(_root);
        var library = new SqliteBookLibraryService(paths, new BookMetadataService());
        await library.InitializeAsync();
        var reader = new ReaderDataService(paths);
        await reader.InitializeAsync();
        for (var i = 0; i < 6; i++)
        {
            var source = Path.Combine(_root, $"Book {i}.txt");
            await File.WriteAllTextAsync(source, $"Chapter One\nBook number {i}.");
            Assert.True(Assert.Single((await library.ImportAsync([source])).Items).Succeeded);
        }
        var books = (await library.SearchAsync()).ToArray();
        Assert.Equal(6, books.Length);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < books.Length; i++)
            await reader.AddReadingTimeAsync(books[i].Id, books[i].Files[0].Id, 0,
                i == 5 ? 100 : 10 + i, 1, 10, 0, [], now.AddMinutes(-i));

        var shared = Path.Combine(_root, "widgets");
        async Task CheckAsync(Guid? active, params int[] order)
        {
            await WidgetSnapshotPublisher.PublishAsync(paths, library, reader, false, 0, shared,
                activeReaderBookId: active);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(shared, WidgetSnapshotPublisher.SnapshotFileName)));
            var first = json.RootElement.GetProperty("continueReading");
            Assert.Equal(books[order[0]].Id, first.GetProperty("id").GetGuid());
            Assert.Equal(10 + order[0], first.GetProperty("progress").GetDouble());
            var columns = json.RootElement.GetProperty("continueBooks").EnumerateArray();
            Assert.Equal(order.Select(i => books[i].Id), columns.Select(item => item.GetProperty("id").GetGuid()));
        }

        await CheckAsync(null, 0, 1, 2, 3);
        await CheckAsync(books[2].Id, 2, 0, 1, 3);
        await CheckAsync(books[4].Id, 4, 0, 1, 2);
        await CheckAsync(books[5].Id, 0, 1, 2, 3); // Already finished.
        await CheckAsync(Guid.NewGuid(), 0, 1, 2, 3);
    }

    [Fact]
    public void ResolveMacAppGroupIdentifierReadsSingleArchAndUniversalBundles()
    {
        var singleMacOs = Path.Combine(_root, "Single", "Libzora.app", "Contents", "MacOS");
        Directory.CreateDirectory(singleMacOs);
        File.WriteAllText(
            Path.Combine(_root, "Single", "Libzora.app", "Contents", "Info.plist"),
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>CFBundleIdentifier</key><string>io.github.kingstacker.libzora</string>
              <key>LibzoraWidgetAppGroup</key><string>TEAM123456.group.com.kingstacker.libzora</string>
            </dict>
            </plist>
            """);

        Assert.Equal(
            "TEAM123456.group.com.kingstacker.libzora",
            WidgetSnapshotPublisher.ResolveMacAppGroupIdentifier(singleMacOs));

        var universalArch = Path.Combine(_root, "Universal", "Libzora.app", "Contents", "MacOS", "arm64");
        Directory.CreateDirectory(universalArch);
        File.WriteAllText(
            Path.Combine(_root, "Universal", "Libzora.app", "Contents", "Info.plist"),
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>LibzoraWidgetAppGroup</key><string>UNIV987654.group.com.kingstacker.libzora</string>
            </dict>
            </plist>
            """);

        Assert.Equal(
            "UNIV987654.group.com.kingstacker.libzora",
            WidgetSnapshotPublisher.ResolveMacAppGroupIdentifier(universalArch));
    }

    [Fact]
    public void ResolveMacAppGroupIdentifierFallsBackWhenKeyOrBundleMissing()
    {
        var missingKeyMacOs = Path.Combine(_root, "NoKey", "Libzora.app", "Contents", "MacOS");
        Directory.CreateDirectory(missingKeyMacOs);
        File.WriteAllText(
            Path.Combine(_root, "NoKey", "Libzora.app", "Contents", "Info.plist"),
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>CFBundleIdentifier</key><string>io.github.kingstacker.libzora</string>
            </dict>
            </plist>
            """);

        Assert.Equal(
            WidgetSnapshotPublisher.AppGroupIdentifier,
            WidgetSnapshotPublisher.ResolveMacAppGroupIdentifier(missingKeyMacOs));

        Assert.Equal(
            WidgetSnapshotPublisher.AppGroupIdentifier,
            WidgetSnapshotPublisher.ResolveMacAppGroupIdentifier(Path.Combine(_root, "PlainDir")));
        Assert.Equal(
            WidgetSnapshotPublisher.AppGroupIdentifier,
            WidgetSnapshotPublisher.ResolveMacAppGroupIdentifier(null));
    }

    [Fact]
    public void ResolveFolderNameSeparatesBetaAndProductionWidgets()
    {
        Assert.Equal(WidgetSnapshotPublisher.FolderName, WidgetSnapshotPublisher.ResolveFolderName(false));
        Assert.Equal(WidgetSnapshotPublisher.BetaFolderName, WidgetSnapshotPublisher.ResolveFolderName(true));
    }

    [Fact]
    public void CompanionSelectionAndPerksDeadlineRoundTripAndCleanUp()
    {
        var sharedRoot = Path.Combine(_root, "shared");
        Assert.Equal("tree", WidgetSnapshotPublisher.ReadCompanionSelection(sharedRoot));

        WidgetSnapshotPublisher.WriteCompanionSelection(sharedRoot, "fox");
        Assert.Equal("fox", WidgetSnapshotPublisher.ReadCompanionSelection(sharedRoot));
        Assert.Equal("fox", File.ReadAllText(Path.Combine(sharedRoot, WidgetSnapshotPublisher.CompanionFileName)));

        var deadline = new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.True(WidgetSnapshotPublisher.WriteCompanionPerksDeadline(sharedRoot, deadline));
        Assert.False(WidgetSnapshotPublisher.WriteCompanionPerksDeadline(sharedRoot, deadline));
        Assert.Equal(
            deadline.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            File.ReadAllText(Path.Combine(sharedRoot, WidgetSnapshotPublisher.CompanionPerksFileName)));

        Assert.True(WidgetSnapshotPublisher.WriteCompanionPerksDeadline(sharedRoot, null));
        Assert.False(WidgetSnapshotPublisher.WriteCompanionPerksDeadline(sharedRoot, null));
        Assert.False(File.Exists(Path.Combine(sharedRoot, WidgetSnapshotPublisher.CompanionPerksFileName)));
    }
}
