using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudPresenceOptimizationTests
{
    [Fact]
    public async Task HistoryRestoresBookTypographyFromJournalAndKeepsProfile()
    {
        var device = await NewCloud();
        var book = Assert.Single(await device.Library.SearchAsync());
        var file = Assert.Single(book.Files);
        var profile = new ReaderBookLayoutProfile(book.Id, file.Id, true,
            new ReaderLayoutSettings { TypographyMode = ReaderTypographyMode.Original, ParagraphSpacing = 1.5, AlignLeft = true },
            new ReaderAppearanceSettings { Theme = ReaderTheme.Ink });
        var captures = device.Engine.JournalCaptureCount;
        await device.Reader.SaveBookLayoutProfileAsync(profile);
        Assert.False((await device.Sync()).IsPartial);
        Assert.True(device.Engine.JournalCaptureCount > captures);
        device.Store.TrackHistory = true;
        await device.Reader.SaveLayoutSettingsAsync(book.Id, file.Id, new());
        Assert.False((await device.Sync()).IsPartial);
        var target = new S3SyncStoredSettings(device.Device, device.Settings);
        var versions = await device.Engine.CloudVersionsAsync(target);
        var version = Assert.Single(versions.Items);
        var archive = Path.Combine(_root, "restore-layout.libzora");
        await device.Engine.PrepareCloudRestoreAsync(target, version.Id, versions.Cursor, versions.Epoch,
            CloudRestoreMode.Replace, null, archive);
        var protector = new TestHelpers.PlaintextSecretProtector();
        await new S3SyncSettingsStore(device.Paths, protector).SaveAsync(device.Device, device.Settings);
        await device.Engine.ImportPreparedCloudRestoreAsync(new AppBackupService(device.Paths, protector), archive);
        Assert.Equal(profile, await device.Reader.GetBookLayoutProfileAsync(book.Id, file.Id));
        Assert.False((await device.Sync()).IsPartial);
        Assert.Equal(profile, await device.Reader.GetBookLayoutProfileAsync(book.Id, file.Id));
    }
}
