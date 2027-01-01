using System.Globalization;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class ByteSizeFormatTests
{
    [Theory]
    [InlineData(-5, "0 B")]
    [InlineData(0, "0 B")]
    [InlineData(999, "999 B")]
    [InlineData(1_000, "1 KB")]
    [InlineData(1_500, "1.5 KB")]
    [InlineData(500_000_000, "500 MB")]
    [InlineData(1_000_000_000, "1 GB")]
    [InlineData(1_250_000_000, "1.25 GB")]
    [InlineData(1_000_000_000_000, "1 TB")]
    public void FormatsDecimalBase1000WithUppercaseUnits(long bytes, string expected)
    {
        var actual = ByteSizeFormat.Format(bytes, CultureInfo.InvariantCulture);
        Assert.Equal(expected, actual);
        Assert.DoesNotContain("kB", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("KiB", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("MiB", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("GiB", actual, StringComparison.Ordinal);
    }

    [Fact]
    public void RespectsProvidedCultureDecimalSeparator()
    {
        var german = CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal("1,25 GB", ByteSizeFormat.Format(1_250_000_000, german));
    }

    [Fact]
    public void CoreAndInfrastructureModelsUseDecimalUnits()
    {
        var culture = UiText.CurrentCulture;

        var device = new KindleDevice { FreeBytes = 1_500_000_000, TotalBytes = 8_000_000_000 };
        Assert.Contains($"{1.5m.ToString("0.#", culture)} GB", device.CapacityLabel, StringComparison.Ordinal);
        Assert.Contains("8 GB", device.CapacityLabel, StringComparison.Ordinal);

        var book = new KindleBook { Size = 1_000_000 };
        Assert.Equal("1 MB", book.SizeLabel);

        var resource = new KindleDeviceResource { Size = 1_000 };
        Assert.Equal("1 KB", resource.SizeLabel);

        var trash = new LibraryTrashItem(Guid.NewGuid(), LibraryTrashItemKind.Book, Guid.NewGuid(), "Book", "epub", 2_500_000, DateTimeOffset.UtcNow);
        Assert.Equal($"{2.5m.ToString("0.#", culture)} MB", trash.SizeLabel);

        Assert.Equal($"{1.5m.ToString("0.#", culture)} GB", TtsModelCatalog.FormatBytes(1_500_000_000));
        Assert.Equal("0 MB", TtsModelCatalog.FormatBytes(0));
    }
}
