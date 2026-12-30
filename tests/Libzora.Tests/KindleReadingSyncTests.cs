using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class KindleAnnotationSyncServiceTests
{
    private static byte[] Sidecar(long position, DateTimeOffset at, long ms = 60_123, long words = 450)
    {
        using var stream = new MemoryStream();
        void Key(string name)
        {
            stream.Write([0xfe, 0, 0, (byte)name.Length]);
            stream.Write(Encoding.ASCII.GetBytes(name));
        }
        void Integer(long value)
        {
            Span<byte> number = stackalloc byte[9];
            number[0] = 2;
            BinaryPrimitives.WriteInt64BigEndian(number[1..], value);
            stream.Write(number);
        }
        stream.Write(Convert.FromHexString("00000000001AB1260200000000000000010100000005"));
        Key("timer.model"); Integer(0); Integer(ms); Integer(words);
        stream.Write([4, 0, 0, 0, 0, 0, 0, 0, 0]);
        Key("timer.average.calculator"); stream.Write([1, 0, 0, 0, 0, 0xff, 0xff]);
        Key("fpr"); stream.Write([3, 0, 0, 2, 57, 57]); Integer(-1); Integer(-1); stream.Write([3, 1, 3, 1, 0xff]);
        Key("book.info.store"); Integer(100); stream.Write([4, 0, 0, 0, 0, 0, 0, 0, 0, 0xff]);
        Key("page.history.store"); stream.Write([1, 0, 0, 0, 0, 0xff]);
        Key("lpr");
        var digits = Encoding.ASCII.GetBytes(position.ToString(CultureInfo.InvariantCulture));
        stream.Write([7, 2, 3, 0, 0, (byte)digits.Length]);
        stream.Write(digits); Integer(at.ToUnixTimeMilliseconds()); stream.WriteByte(0xff);
        return stream.ToArray();
    }

    [Fact]
    public void KindlePositionReplacesOnlyLastPointAndTimestamp()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_764_100_301_123);
        var data = Sidecar(7, now);
        var state = Assert.IsType<KindleReadingSidecar>(KindleReadingSidecar.Parse(data));
        Assert.Equal(60_123, state.Milliseconds);
        Assert.Equal(450, state.Words);
        var updated = state.ReplacePosition(data, 1234567, now.AddDays(1));
        Assert.Equal(Sidecar(1234567, now.AddDays(1)), updated);
        Assert.Equal(Sidecar(7, now), data);
        Assert.Throws<InvalidDataException>(() => state.ReplacePosition(data, 4, now));
        for (var n = 0; n < data.Length; n++) Assert.Null(KindleReadingSidecar.Parse(data.AsSpan(0, n)));
        foreach (var n in new[] { 0, 6, 17, 22, state.LengthOffset - 1, state.LengthOffset + 2, data.Length - 10, data.Length - 1 })
        {
            var corrupt = data.ToArray();
            corrupt[n] ^= 1;
            Assert.Null(KindleReadingSidecar.Parse(corrupt));
        }
        Assert.Null(KindleReadingSidecar.Parse(Sidecar(-1, now)));
        Assert.Null(KindleReadingSidecar.Parse(Sidecar(1, now, -1)));
        Assert.Null(KindleReadingSidecar.Parse([.. data, .. data]));
    }

    [Fact]
    public async Task ReadingPositionsRoundTripWithoutAnnotationDbAndTimeOnlyTravelsInward()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            var service = new FakeKindleService(new("", "", []), s.Azw3) { SnapshotUnavailable = true };
            var highlight = DeviceHighlight(s);
            var at = DateTimeOffset.FromUnixTimeMilliseconds(highlight.CreatedTime);
            service.ReadingState = Sidecar(highlight.Start, at);
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            Task<KindleReadingPlan> Apply(KindleReadingPlan plan) => s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, plan, []);
            var preview = await Preview();
            Assert.Equal(1, preview.Imported);
            Assert.Equal(60_123, preview.Milliseconds);
            Assert.Null(await s.Reader.GetProgressAsync(s.File.Id));
            Assert.Equal(0, (await s.Reader.GetReadingPaceAsync()).TotalWords);
            var result = await Apply(preview);
            Assert.Equal(1, result.Imported);
            var local = Assert.IsType<ReaderProgressRow>(await s.Reader.GetProgressAsync(s.File.Id));
            Assert.Equal(at, local.UpdatedAt);
            var body = await NativeBody(root, s, local.ChapterPath);
            Assert.StartsWith("你好，世界。", body.Text[local.ContentPosition!.TextOffset..]);
            Assert.NotNull(await s.Reader.GetSyncedPositionMarkerAsync(s.File.Id));
            Assert.Equal(60, (await s.Reader.GetReadingDashboardAsync()).TotalSeconds);
            Assert.Equal(450, (await s.Reader.GetReadingPaceAsync()).TotalWords);
            Assert.False((await Preview()).HasChanges);
            Assert.Equal(0, service.PositionWrites);

            var updatedAt = at.AddMinutes(2);
            var offset = local.ContentPosition.TextOffset + 1;
            var moved = new ReaderContentPosition { TextOffset = offset }.WithTextAnchor(body.Text);
            await s.Reader.SaveProgressAsync(local with { UpdatedAt = updatedAt, ContentPosition = moved });
            var push = await Preview();
            Assert.Equal(1, push.Exported);
            Assert.Equal(1, (await Apply(push)).Exported);
            Assert.Equal(1, service.PositionWrites);
            Assert.Equal(Sidecar(highlight.Start + Encoding.UTF8.GetByteCount("你"), updatedAt), service.ReadingState);
            Assert.False((await Preview()).HasChanges);
            service.ReadingState = Sidecar(highlight.Start, updatedAt.AddMinutes(1), 89_900, 650);
            var pull = await Apply(await Preview());
            Assert.Equal(29_777, pull.Milliseconds);
            Assert.Equal(89, (await s.Reader.GetReadingDashboardAsync()).TotalSeconds);
            Assert.Equal(650, (await s.Reader.GetReadingPaceAsync()).TotalWords);
            var marker = Assert.IsType<ReaderSyncedPositionMarker>(await s.Reader.GetSyncedPositionMarkerAsync(s.File.Id));
            Assert.Null(marker.PreviousLocalProgress);
            Assert.Equal(local.ContentPosition, marker.ContentPosition);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task SameIndexedDeviceDoesNotDoubleCountWhenChangedFromWpdToMtp()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            s.DeviceBook.ReadingDeviceId = Guid.NewGuid();
            var service = Fake(s, []);
            service.ReadingState = Sidecar(DeviceHighlight(s).Start, DateTimeOffset.UtcNow.AddHours(-1));
            var initial = await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service,
                new KindleReadingPlan([]), [s.DeviceBook]);
            Assert.Equal(1, initial.Imported);
            Assert.Equal(60_123, initial.Milliseconds);
            var other = new KindleDevice { VolumeSerial = "mtp:fixture", Transport = KindleTransport.Mtp };
            s.DeviceBook.RelativePath = "documents/native.azw3";
            var plan = await s.Sync.AnalyzeReadingAsync(other, [s.DeviceBook], service);
            Assert.Empty(plan.Books);
        }
        finally { TestHelpers.TryDelete(root); }
    }

    [Fact]
    public async Task ChangedOrUnknownSidecarsAreNotWrittenAndNewLocalEditsInvalidatePreview()
    {
        var root = TestHelpers.CreateTempDirectory();
        try
        {
            var s = await Setup(root);
            var service = Fake(s, []);
            var point = DeviceHighlight(s).Start;
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            Task<KindleReadingPlan> Preview() => s.Sync.AnalyzeReadingAsync(s.Device, [s.DeviceBook], service);
            Assert.False((await Preview()).HasChanges);
            service.ReadingState = [1, 2, 3];
            Assert.Equal(1, (await Preview()).Skipped);
            service.ReadingState = Sidecar(point, at);
            var plan = await Preview();
            Assert.Equal(1, plan.Imported);
            service.ReadingState = Sidecar(point, at.AddSeconds(1));
            var changed = await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, plan, []);
            Assert.False(changed.HasChanges);
            Assert.Null(await s.Reader.GetProgressAsync(s.File.Id));
            service.ReadingState = Sidecar(point, at);
            await s.Reader.SaveProgressAsync(plan.Books.Single().Import! with { UpdatedAt = DateTimeOffset.UtcNow });
            var edited = await s.Sync.SynchronizeReadingAsync(s.Device, [s.DeviceBook], service, plan, []);
            Assert.False(edited.HasChanges);
            Assert.Equal(0, service.PositionWrites);
            Assert.Equal(0, (await s.Reader.GetReadingPaceAsync()).TotalWords);
        }
        finally { TestHelpers.TryDelete(root); }
    }
}
