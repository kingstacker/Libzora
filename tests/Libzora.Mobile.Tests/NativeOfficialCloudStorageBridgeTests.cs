using System.Text.Json;
using Xunit;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.Mobile.Tests;

public sealed class NativeOfficialCloudStorageBridgeTests
{
    [Theory]
    [InlineData(1_000_000_000L, 1_000_000_000L, 14, 1_000_000_000L, "internal")]
    [InlineData(1_000_000_000L, 1_000_000_000L, 30, 5_000_000_000L, "unclaimed")]
    [InlineData(5_000_000_000L, 20_000_000_000L, 7, 1_000_000_000L, null)]
    public void SerializesServerQuotaDictionaryInNativeBridgeWithoutReflection(long basic, long plus, int days,
        long trialOffer, string? betaState)
    {
        // The official cloud status handler returns a dictionary of boxed
        // values. Exercise the shipping, source-generated serializer, not a
        // desktop JsonSerializerOptions fallback.
        var payload = Data(("state", "notEnrolled"), ("quotaBytes", 0L),
            ("trialDays", days), ("trialOfferQuotaBytes", trialOffer), ("betaState", betaState),
            ("paidPlanQuotas", new Dictionary<string, long> { ["cloud"] = basic, ["cloud_plus"] = plus }));
        using var doc = JsonDocument.Parse(Serialize(payload));
        var actual = doc.RootElement;
        Assert.Equal(days, actual.GetProperty("trialDays").GetInt32());
        Assert.Equal(trialOffer, actual.GetProperty("trialOfferQuotaBytes").GetInt64());
        if (betaState is not null) Assert.Equal(betaState, actual.GetProperty("betaState").GetString());
        Assert.Equal(0L, actual.GetProperty("quotaBytes").GetInt64());
        Assert.Equal(basic, actual.GetProperty("paidPlanQuotas").GetProperty("cloud").GetInt64());
        Assert.Equal(plus, actual.GetProperty("paidPlanQuotas").GetProperty("cloud_plus").GetInt64());
    }

    [Fact]
    public void RestorePreviewBridgeExposesOnlyAggregateNumbers()
    {
        var row = new Infrastructure.CloudHistoryCounts(6, 5, 1, 2, 3);
        var summary = new Infrastructure.CloudHistorySummary(row, row, row, row);
        using var doc = JsonDocument.Parse(Serialize(summary));
        var result = doc.RootElement;
        Assert.Equal(4, result.EnumerateObject().Count());
        foreach (var name in new[] { "books", "annotations", "bookmarks", "pageTabs" })
        {
            var counts = result.GetProperty(name);
            Assert.Equal(5, counts.EnumerateObject().Count());
            Assert.Equal(6, counts.GetProperty("current").GetInt32());
            Assert.Equal(5, counts.GetProperty("after").GetInt32());
            Assert.Equal(1, counts.GetProperty("restored").GetInt32());
            Assert.Equal(2, counts.GetProperty("removed").GetInt32());
            Assert.Equal(3, counts.GetProperty("changed").GetInt32());
        }
    }

    [Fact]
    public void UnavailableEvidenceDoesNotInventQuotas()
    {
        using var doc = JsonDocument.Parse(Serialize(Data(("state", "unavailable"), ("paidPlanQuotas", null),
            ("trialDays", null), ("trialOfferQuotaBytes", null))));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("paidPlanQuotas").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("trialDays").ValueKind);
    }
}
