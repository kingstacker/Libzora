using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class OfficialCloudDeltaCodecTests
{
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
