using System.Globalization;

namespace Libzora.Core;

/// <summary>
/// Formats byte counts using decimal (base-1000) units (B, KB, MB, GB, TB, PB, EB)
/// so official cloud quotas, local storage views, and file sizes share one consistent scale.
/// </summary>
public static class ByteSizeFormat
{
    public const long Kilobyte = 1_000L;
    public const long Megabyte = 1_000_000L;
    public const long Gigabyte = 1_000_000_000L;
    public const long Terabyte = 1_000_000_000_000L;

    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    public static string Format(long bytes, IFormatProvider? culture = null, string fractionFormat = "0.##")
    {
        var safe = Math.Max(0L, bytes);
        var provider = culture ?? UiText.CurrentCulture;
        decimal value = safe;
        var unit = 0;
        while (value >= 1_000m && unit < Units.Length - 1)
        {
            value /= 1_000m;
            unit++;
        }
        return value.ToString(unit == 0 ? "0" : fractionFormat, provider) + " " + Units[unit];
    }
}
