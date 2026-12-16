using System.Text.Json;
using Xunit;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.Mobile.Tests;

public sealed class NativeOfficialCloudStorageBridgeTests
{
    [Theory]
    [InlineData(500_000_000L, 500_000_000L, 14)]
    [InlineData(5_000_000_000L, 20_000_000_000L, 7)]
    public void SerializesServerQuotaDictionaryInNativeBridgeWithoutReflection(long basic, long plus, int days)
    {
        // The official cloud status handler returns a dictionary of boxed
        // values. Exercise the shipping, source-generated serializer, not a
        // desktop JsonSerializerOptions fallback.
        var payload = Data(("state", "notEnrolled"), ("quotaBytes", 0L),
            ("trialDays", days), ("trialOfferQuotaBytes", 500_000_000L),
            ("paidPlanQuotas", new Dictionary<string, long> { ["cloud"] = basic, ["cloud_plus"] = plus }));
        using var doc = JsonDocument.Parse(Serialize(payload));
        var actual = doc.RootElement;
        Assert.Equal(days, actual.GetProperty("trialDays").GetInt32());
        Assert.Equal(500_000_000L, actual.GetProperty("trialOfferQuotaBytes").GetInt64());
        Assert.Equal(basic, actual.GetProperty("paidPlanQuotas").GetProperty("cloud").GetInt64());
        Assert.Equal(plus, actual.GetProperty("paidPlanQuotas").GetProperty("cloud_plus").GetInt64());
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
