using System.Text.Json;
using Libzora.Infrastructure;
using Xunit;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.Mobile.Tests;

public sealed class NativeCloudStoreKitBridgeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScopeAndCapacitiesSurviveAotBridgeSerialization(bool enabled)
    {
        var account = Guid.NewGuid();
        var catalog = new CloudStoreKitConfiguration(enabled, enabled
            ? [new("com.kingstacker.libzora.cloud.annual", "cloud", 5_000_000_000),
               new("com.kingstacker.libzora.cloud.plus.annual", "cloud_plus", 20_000_000_000)]
            : [], enabled ? account : null);
        using var response = JsonDocument.Parse(Serialize(Data(("ok", true), ("result", catalog))));
        var result = response.RootElement.GetProperty("result");
        Assert.Equal(enabled, result.GetProperty("enabled").GetBoolean());
        var product = result.GetProperty("products");
        if (enabled)
        {
            Assert.Equal(account, result.GetProperty("appAccountToken").GetGuid());
            Assert.Equal("com.kingstacker.libzora.cloud.annual", product[0].GetProperty("productId").GetString());
            Assert.Equal(20_000_000_000, product[1].GetProperty("quotaBytes").GetInt64());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, result.GetProperty("appAccountToken").ValueKind);
            Assert.Equal(0, product.GetArrayLength());
        }
        using var verification = JsonDocument.Parse(Serialize(Data(("ok", true), ("result", Data(("verified", true))))));
        Assert.True(verification.RootElement.GetProperty("result").GetProperty("verified").GetBoolean());
    }
}
