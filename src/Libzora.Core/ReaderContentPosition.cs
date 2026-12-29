namespace Libzora.Core;

/// <summary>
/// A location in one EPUB chapter, independent of the current pagination.
/// Text offsets use the original body-text stream. ImageIndex is the zero-based
/// ordinal of a rendered image in document order, including repeated images;
/// it never contains a device-local cache path. PageIndex is a last resort.
/// </summary>
public sealed partial record ReaderContentPosition
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public int TextOffset { get; init; } = -1;
    public int? ImageIndex { get; init; }
    /// <summary>
    /// Vertical position in the uncropped source image. When present, ImageIndex counts
    /// original occurrences. Older webtoon records counted viewport slices instead.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? ImageFraction { get; init; }
    public int PageIndex { get; init; }
    public double RunY { get; init; }
    public double SliceFraction { get; init; }
    // Optional original-text evidence, independent of page geometry and display quotes.
    public string? AnchorQuote { get; init; }
    public string? AnchorPrefix { get; init; }
    public string? AnchorSuffix { get; init; }

    /// <summary>Compare portable manga anchors within a chapter, ignoring device-local geometry.</summary>
    public int? CompareImagePosition(ReaderContentPosition other)
    {
        if (ImageIndex is not { } left || other.ImageIndex is not { } right
            || ImageFraction is not { } y || other.ImageFraction is not { } otherY) return null;
        if (left != right) return left.CompareTo(right);
        // Slice boundaries are stored as normalized single-precision crop rectangles.
        return Math.Abs(y - otherY) <= 0.000001 ? 0 : y.CompareTo(otherY);
    }

    public static ReaderContentPosition? Validate(ReaderContentPosition? position) =>
        position is { Version: CurrentVersion, TextOffset: >= -1, PageIndex: >= 0 }
        && position.ImageIndex is not < 0
        && (position.ImageFraction is null || position is { ImageIndex: not null, ImageFraction: >= 0 and <= 1 })
        && double.IsFinite(position.RunY)
        && double.IsFinite(position.SliceFraction)
        && position.SliceFraction is >= 0 and <= 1
        && position.AnchorQuote is not { Length: > 128 }
        && position.AnchorPrefix is not { Length: > 128 }
        && position.AnchorSuffix is not { Length: > 128 }
            ? position : null;
}
