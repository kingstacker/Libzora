using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudDeltaCodecTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(40)]
    [InlineData(85)]
    public void DefaultLayoutPreservesAutoScrollSpeedPresenceAcrossV7Replay(int? speed)
    {
        // JSON from the pre-auto-scroll writer. A new default must not change the old baseline.
        const string legacy = """
            {"FontScale":1.25,"LineHeight":1.8,"MaxWidth":1200,"BodyPadding":24,"FontFamily":"\u4EAC\u534E\u8001\u5B8B\u4F53","FlowMode":1,"VerticalWriting":false,"TwoPageMode":false,"ParagraphIndent":false,"ParagraphSpacing":0,"HyphenateEnglish":true,"AvoidWidowsAndOrphans":false,"LatinFontFamily":null,"AlignLeft":false,"CjkLatinSpacing":true}
            """;
        var original = speed is null ? legacy : legacy[..^1] + $",\"AutoScrollSpeed\":{speed.Value}}}";
        var snapshot = CreateSnapshot();
        var app = snapshot.Settings!.App;
        if (speed == 40) Assert.Equal(original, JsonSerializer.Serialize(app.DefaultReaderLayout, JsonOptions));
        app.DefaultReaderLayout = JsonSerializer.Deserialize<ReaderLayoutSettings>(original, JsonOptions)!;
        Assert.Equal(speed ?? 40, app.DefaultReaderLayout.AutoScrollSpeed);
        Assert.Equal(original, JsonSerializer.Serialize(app.DefaultReaderLayout, JsonOptions));
        Assert.Equal(original, JsonSerializer.Serialize(ReaderLayoutDefaults.Normalize(app.DefaultReaderLayout), JsonOptions));

        var checkpoint = _service.EncodeCloudDelta(null, snapshot, EncryptionKey, Scope, "", CheckpointId);
        var replay = _service.DecodeCloudDelta(null, checkpoint, EncryptionKey, Scope, DeviceId, "", CheckpointId);
        Assert.Equal(original, JsonSerializer.Serialize(replay.Settings!.App.DefaultReaderLayout, JsonOptions));
        var changed = DiskRoundtrip(snapshot);
        changed.CreatedAt = snapshot.CreatedAt.AddMinutes(1);
        changed.Books[0].Title = "Edited";
        var delta = _service.EncodeCloudDelta(snapshot, changed, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        var result = _service.DecodeCloudDelta(DiskRoundtrip(replay), delta, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId);
        AssertSameSnapshot(changed, result);
        Assert.Equal(original, JsonSerializer.Serialize(result.Settings!.App.DefaultReaderLayout, JsonOptions));

        var reset = DiskRoundtrip(changed);
        reset.CreatedAt = changed.CreatedAt.AddMinutes(1);
        reset.Settings!.App.DefaultReaderLayout = app.DefaultReaderLayout with { AutoScrollSpeed = 40 };
        var second = _service.EncodeCloudDelta(changed, reset, EncryptionKey, Scope, FirstDeltaId, SecondDeltaId);
        var final = _service.DecodeCloudDelta(result, second, EncryptionKey, Scope, DeviceId, FirstDeltaId, SecondDeltaId);
        AssertSameSnapshot(reset, final);
        Assert.Contains("\"AutoScrollSpeed\":40", JsonSerializer.Serialize(final.Settings!.App.DefaultReaderLayout, JsonOptions));
    }

    [Fact]
    public void LayoutTypographyRetainsLegacyWireBytesAndReplaysAcrossV7DeltaBoundaries()
    {
        // Model an older reader that knows the original layout fields and forwards
        // all three additions as opaque data. v7 authenticates reserialized bytes.
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(S3SyncLayout)) return;
            foreach (var property in info.Properties.Where(p => p.Name is "TypographyMode" or "ParagraphSpacing" or "AlignLeft").ToList())
                info.Properties.Remove(property);
        });
        var oldOptions = new JsonSerializerOptions(JsonOptions) { TypeInfoResolver = resolver };
        var legacy = CreateSnapshot();
        var row = legacy.Layouts[0];
        row.ExtensionData = new() { ["futureLayout"] = JsonSerializer.SerializeToElement("unknown") };
        row.ExtensionDataVersions = new() { ["futureLayout"] = legacy.CreatedAt };
        var checkpoint = _service.EncodeCloudDelta(null, legacy, EncryptionKey, Scope, "", CheckpointId);
        var baseline = _service.DecodeCloudDelta(null, checkpoint, EncryptionKey, Scope, DeviceId, "", CheckpointId);
        var original = JsonSerializer.Serialize(legacy, oldOptions);
        Assert.Equal(original, JsonSerializer.Serialize(baseline, JsonOptions));
        Assert.Null(baseline.Layouts[0].TypographyMode);
        Assert.Null(baseline.Layouts[0].ParagraphSpacing);
        Assert.Null(baseline.Layouts[0].AlignLeft);

        var current = DiskRoundtrip(baseline);
        current.CreatedAt = baseline.CreatedAt.AddMinutes(1);
        current.Layouts[0].TypographyMode = ReaderTypographyMode.Original;
        current.Layouts[0].ParagraphSpacing = 1.25;
        current.Layouts[0].AlignLeft = true;
        var first = _service.EncodeCloudDelta(baseline, current, EncryptionKey, Scope, CheckpointId, FirstDeltaId);
        var replay = _service.DecodeCloudDelta(baseline, first, EncryptionKey, Scope, DeviceId, CheckpointId, FirstDeltaId);
        AssertSameSnapshot(current, replay);
        var currentJson = JsonSerializer.Serialize(replay, JsonOptions);
        var forwarded = JsonSerializer.Deserialize<S3SyncSnapshot>(currentJson, oldOptions)!;
        Assert.True(forwarded.Layouts[0].ExtensionData!["AlignLeft"].GetBoolean());
        Assert.Equal(currentJson, JsonSerializer.Serialize(forwarded, oldOptions));

        var reset = DiskRoundtrip(current);
        reset.CreatedAt = current.CreatedAt.AddMinutes(1);
        reset.Layouts[0].TypographyMode = ReaderTypographyMode.Smart;
        reset.Layouts[0].ParagraphSpacing = 0;
        reset.Layouts[0].AlignLeft = false;
        var second = _service.EncodeCloudDelta(current, reset, EncryptionKey, Scope, FirstDeltaId, SecondDeltaId);
        var result = _service.DecodeCloudDelta(replay, second, EncryptionKey, Scope, DeviceId, FirstDeltaId, SecondDeltaId);
        AssertSameSnapshot(reset, result);
        Assert.Equal(0d, result.Layouts[0].ParagraphSpacing);
        Assert.False(result.Layouts[0].AlignLeft);
        Assert.Equal(ReaderTypographyMode.Smart, result.Layouts[0].TypographyMode);
        Assert.Equal("unknown", result.Layouts[0].ExtensionData!["futureLayout"].GetString());
    }
}
