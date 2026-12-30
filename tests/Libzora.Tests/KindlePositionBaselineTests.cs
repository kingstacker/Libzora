using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class KindleAnnotationSyncServiceTests
{
    private static async Task<ReaderProgressRow> AtOffsetAsync(string root, Scenario s, ReaderProgressRow origin,
        int offset, DateTimeOffset timestamp)
    {
        var body = await NativeBody(root, s, origin.ChapterPath);
        return origin with
        {
            UpdatedAt = timestamp,
            ContentPosition = new ReaderContentPosition { TextOffset = origin.ContentPosition!.TextOffset + offset }
                .WithTextAnchor(body.Text)
        };
    }

    private static KindleReadingPlan Choose(KindleReadingPlan plan, KindleProgressChoice choice) =>
        plan.Resolve(new Dictionary<Guid, KindleProgressChoice> { [plan.Books.Single().BookId] = choice });

    [Theory]
    [InlineData(KindleProgressChoice.Skip)]
    [InlineData(KindleProgressChoice.UseComputer)]
    [InlineData(KindleProgressChoice.UseKindle)]
    public async Task FirstPairWithDifferentPositionsRequiresAChoiceAndStillImportsTime(KindleProgressChoice choice)
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var service = Fake(s, []);
            var start = DeviceHighlight(s).Start;
            var old = DateTimeOffset.UtcNow.AddDays(-2);
            service.ReadingState = Sidecar(start, old);
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            var original = (await Preview()).Books.Single().Import!;
            var local = await AtOffsetAsync(root, s, original, 1, old.AddHours(1));
            await s.Reader.SaveProgressAsync(local);
            var conflict = await Preview();
            var detail = Assert.Single(conflict.Books);
            Assert.True(detail.IsConflict);
            Assert.Null(detail.BaselinePercent);
            Assert.True(detail.CanUseComputer);
            Assert.NotNull(detail.KindleProgress);
            Assert.Equal(0, conflict.Exported + conflict.Imported);
            Assert.Null(s.DeviceBook.ReadingSync);
            Assert.Equal(0, service.BaselineWrites);
            var resolved = Choose(conflict, choice);
            Assert.Equal(0, resolved.Conflicts);
            var result = await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, resolved, []);
            Assert.Equal(60_123, result.Milliseconds);
            Assert.Equal(450, (await s.Reader.GetReadingPaceAsync()).TotalWords);
            var saved = await s.Reader.GetProgressAsync(s.File.Id);
            var current = Assert.IsType<KindleReadingSidecar>(KindleReadingSidecar.Parse(service.ReadingState));
            Assert.Equal(choice == KindleProgressChoice.UseComputer ? start + 3 : start, current.Position);
            Assert.Equal(choice == KindleProgressChoice.UseKindle ? original.ContentPosition : local.ContentPosition, saved!.ContentPosition);
            if (choice == KindleProgressChoice.Skip)
            {
                Assert.Null(s.DeviceBook.ReadingSync);
                var repeat = await Preview();
                Assert.Equal(1, repeat.Conflicts);
                Assert.Equal(0, repeat.Milliseconds);
            }
            else
            {
                Assert.Equal(1, service.BaselineWrites);
                Assert.Equal(1, s.DeviceBook.ReadingSync!.SyncRevision);
                Assert.Empty((await Preview()).Books);
                if (choice == KindleProgressChoice.UseKindle)
                    Assert.Null((await s.Reader.GetSyncedPositionMarkerAsync(s.File.Id))!.PreviousLocalProgress);
            }
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PositionNotClockDecidesSkewedPushBackwardPullAndSimultaneousEdits()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var service = Fake(s, []);
            var start = DeviceHighlight(s).Start;
            var at = DateTimeOffset.UtcNow.AddHours(-2);
            service.ReadingState = Sidecar(start, at);
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            Task<KindleReadingPlan> Apply(KindleReadingPlan reviewed) => s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, reviewed, []);
            Assert.Equal(1, (await Apply(await Preview())).Imported);
            var original = (await s.Reader.GetProgressAsync(s.File.Id))!;
            // Merely touching either checkpoint, including a radically different device clock,
            // is not a turn. The portable copy must not contain an excerpt.
            await s.Reader.SaveProgressAsync(original with { UpdatedAt = at.AddMinutes(1), ScrollPosition = 34 });
            service.ReadingState = Sidecar(start, at.AddDays(1));
            Assert.Empty((await Preview()).Books);
            Assert.DoesNotContain("你好", System.Text.Json.JsonSerializer.Serialize(s.DeviceBook.ReadingSync));
            var moved = await AtOffsetAsync(root, s, original, 1, at.AddMinutes(2));
            await s.Reader.SaveProgressAsync(moved);
            var push = await Preview();
            Assert.Equal(1, push.Exported);
            Assert.Equal(1, (await Apply(push)).Exported);
            Assert.Equal(start + 3, KindleReadingSidecar.Parse(service.ReadingState)!.Position);
            Assert.Equal(2, s.DeviceBook.ReadingSync!.SyncRevision);
            service.ReadingState = Sidecar(start, at.AddDays(-4));
            var pull = await Preview();
            Assert.Equal(1, pull.Imported);
            Assert.Equal(1, (await Apply(pull)).Imported);
            Assert.Equal(original.ContentPosition, (await s.Reader.GetProgressAsync(s.File.Id))!.ContentPosition);
            Assert.Equal(3, s.DeviceBook.ReadingSync!.SyncRevision);
            await s.Reader.SaveProgressAsync(moved with { UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1) });
            service.ReadingState = Sidecar(start + 6, at.AddDays(-5));
            var both = await Preview();
            Assert.Equal(1, both.Conflicts);
            Assert.NotNull(both.Books.Single().BaselinePercent);
            var skipped = await Apply(both);
            Assert.Equal(1, skipped.Skipped);
            Assert.Equal(3, s.DeviceBook.ReadingSync!.SyncRevision);
            Assert.Equal(1, service.PositionWrites);
            // Both independently arrived at the same point: only advance the baseline.
            service.ReadingState = Sidecar(start + 3, at.AddDays(-5));
            var same = await Preview();
            Assert.Equal(1, same.Baselines);
            Assert.Equal(0, same.Exported + same.Imported + same.Conflicts);
            await Apply(same);
            Assert.Equal(4, s.DeviceBook.ReadingSync!.SyncRevision);
            Assert.Equal(1, service.PositionWrites);
            Assert.Empty((await Preview()).Books);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task PortableBaselineWorksWithoutLocalHistoryButCannotCrossEditions()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var service = Fake(s, []);
            var start = DeviceHighlight(s).Start;
            var time = DateTimeOffset.UtcNow.AddDays(-2);
            service.ReadingState = Sidecar(start, time);
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, await Preview(), []);
            var row = (await s.Reader.GetProgressAsync(s.File.Id))!;
            var indexed = Assert.IsType<KindleReadingBaseline>(s.DeviceBook.ReadingSync);
            await s.Reader.ResetReadingDataAsync();
            await s.Reader.SaveProgressAsync(row with { UpdatedAt = DateTimeOffset.UtcNow });
            service.ReadingState = Sidecar(start + 3, time.AddDays(-3));
            var otherHost = await Preview();
            Assert.Equal(1, otherHost.Imported);
            Assert.Equal(0, otherHost.Conflicts);
            Assert.Equal(60_123, otherHost.Milliseconds);
            s.DeviceBook.ReadingSync = indexed with { Edition = new string('A', 64) };
            var otherEdition = await Preview();
            Assert.Equal(1, otherEdition.Conflicts);
            Assert.Null(Assert.Single(otherEdition.Books).BaselinePercent);
            var stale = await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, otherHost, []);
            Assert.Equal(1, stale.Skipped);
            Assert.Equal(0, stale.Milliseconds);
            Assert.Equal(row.ContentPosition, (await s.Reader.GetProgressAsync(s.File.Id))!.ContentPosition);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ExtraTimeAloneNeverMovesEitherPointOrAdvancesBaseline()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var service = Fake(s, []);
            var start = DeviceHighlight(s).Start;
            service.ReadingState = Sidecar(start, DateTimeOffset.UtcNow.AddDays(-1));
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, await Preview(), []);
            var before = await s.Reader.GetProgressAsync(s.File.Id);
            service.ReadingState = Sidecar(start, DateTimeOffset.UtcNow, 65_123, 480);
            var plan = await Preview();
            Assert.Equal(0, plan.Exported + plan.Imported + plan.Baselines + plan.Conflicts);
            var result = await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, plan, []);
            Assert.Equal(5000, result.Milliseconds);
            Assert.Equal(1, service.BaselineWrites);
            Assert.Equal(0, service.PositionWrites);
            Assert.Equal(before, await s.Reader.GetProgressAsync(s.File.Id));
            Assert.Equal(480, (await s.Reader.GetReadingPaceAsync()).TotalWords);
            Assert.Empty((await Preview()).Books);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task DistinctIndexedDevicesUsingSameMountPointDoNotShareCountersOrProgressBaselines()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            var mount = new KindleDevice { RootPath = root, VolumeSerial = root };
            var service = Fake(s, []);
            var start = DeviceHighlight(s).Start;
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            service.ReadingState = Sidecar(start, DateTimeOffset.UtcNow.AddHours(-1));
            var plan = await s.Sync.AnalyzeReadingAsync(mount, [s.DeviceBook], service);
            await s.Sync.SynchronizeReadingAsync(mount, [s.DeviceBook], service, plan, []);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            s.DeviceBook.ReadingSync = null;
            service.ReadingState = Sidecar(start + 3, DateTimeOffset.UtcNow.AddHours(-2));
            var other = await s.Sync.AnalyzeReadingAsync(mount, [s.DeviceBook], service);
            Assert.Equal(1, other.Conflicts);
            Assert.Equal(60_123, other.Milliseconds);
            Assert.Null(other.Books.Single().BaselinePercent);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task LostIndexRecoversLocalBaselineAndCountersAndFailedDeviceWriteCannotAdvanceIt()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var service = Fake(s, []);
            var start = DeviceHighlight(s).Start;
            service.ReadingState = Sidecar(start, DateTimeOffset.UtcNow.AddHours(-3));
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            Task<KindleReadingPlan> Apply(KindleReadingPlan plan) => s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, plan, []);
            service.FailIndex = true;
            Assert.True((await Apply(await Preview())).IndexWriteFailed);
            Assert.Null(s.DeviceBook.ReadingSync);
            service.FailIndex = false;
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var retry = await Preview();
            Assert.Equal(1, retry.Baselines);
            Assert.Equal(0, retry.Milliseconds);
            await Apply(retry);
            var baseline = s.DeviceBook.ReadingSync!;
            var original = (await s.Reader.GetProgressAsync(s.File.Id))!;
            var moved = await AtOffsetAsync(root, s, original, 1, DateTimeOffset.UtcNow);
            await s.Reader.SaveProgressAsync(moved);
            service.DiscardWrite = true;
            var push = await Preview();
            Assert.Equal(1, push.Exported);
            await Assert.ThrowsAsync<IOException>(() => Apply(push));
            Assert.Same(baseline, s.DeviceBook.ReadingSync);
            Assert.Equal(1, (await Preview()).Exported);
            service.DiscardWrite = false;
            s.DeviceBook.ReadingSync = baseline with { SyncRevision = baseline.SyncRevision + 1 };
            Assert.Equal(1, (await Apply(push)).Skipped);
            Assert.Equal(1, service.PositionWrites);
            Assert.Equal(60, (await s.Reader.GetReadingDashboardAsync()).TotalSeconds);
        }
        finally { TestHelpers.TryDelete(root); }
    }
}
