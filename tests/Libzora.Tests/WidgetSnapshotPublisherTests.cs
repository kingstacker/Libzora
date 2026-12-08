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
}
