using Libzora.Core;
using Libzora.Mobile;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class MobileFormatTests
{
    [Theory]
    [InlineData(-1, "—")]
    [InlineData(0, "—")]
    [InlineData(500, "500 B")]
    [InlineData(1_000, "1 KB")]
    [InlineData(1_500_000, null)]
    [InlineData(5_000_000_000, "5 GB")]
    public void SizeUsesDecimalBase1000Units(long bytes, string? fixedExpected)
    {
        var expected = fixedExpected ?? $"{1.5m.ToString("0.#", UiText.CurrentCulture)} MB";
        Assert.Equal(expected, MobileFormat.Size(bytes));
    }
}
