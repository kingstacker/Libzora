using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

// Only the original text evidence travels with a tab. Notes, highlighting styles
// and the source annotation's identity never become part of the tab.
public sealed record LocalPageTab(Guid Id, string Title, string Color, string ChapterPath,
    int StartOffset, int EndOffset, string Quote, string Prefix, string Suffix)
{
    public ReaderAnnotation Anchor() => new()
    {
        Id = Id, ChapterPath = ChapterPath, StartOffset = StartOffset, EndOffset = EndOffset,
        SelectedText = Quote, Prefix = Prefix, Suffix = Suffix
    };

    public const int MaxTitleElements = 16;

    public static bool IsValidLabel(string title, string color, string? original = null) =>
        HasValidLabelContent(title, color)
        && new System.Globalization.StringInfo(title).LengthInTextElements <= Math.Max(MaxTitleElements,
            original is null ? 0 : new System.Globalization.StringInfo(original).LengthInTextElements);

    internal static bool HasValidLabelContent(string title, string color) =>
        !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl)
        && color.Length == 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(List<LocalPageTab>))]
[JsonSerializable(typeof(List<S3SyncAnnotation>), TypeInfoPropertyName = "SyncPageTabs")]
internal partial class PageTabJsonContext : JsonSerializerContext;
