using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

// Only the original text evidence travels with a tab. Notes, highlighting styles
// and the source annotation's identity stay out of this local file.
public sealed record LocalPageTab(Guid Id, string Title, string Color, string ChapterPath,
    int StartOffset, int EndOffset, string Quote, string Prefix, string Suffix)
{
    public ReaderAnnotation Anchor() => new()
    {
        Id = Id, ChapterPath = ChapterPath, StartOffset = StartOffset, EndOffset = EndOffset,
        SelectedText = Quote, Prefix = Prefix, Suffix = Suffix
    };

    public const int MaxTitleElements = 16;

    public static bool IsValidLabel(string title, string color) =>
        HasValidLabelContent(title, color)
        && new System.Globalization.StringInfo(title).LengthInTextElements <= MaxTitleElements;

    internal static bool HasValidLabelContent(string title, string color) =>
        !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl)
        && color.Length == 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);
}

[JsonSerializable(typeof(List<LocalPageTab>))]
internal partial class PageTabJsonContext : JsonSerializerContext;

public static class LocalPageTabStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // The root belongs to the active region. Keep tabs outside sync, backup and reader caches.
    public static async Task<List<LocalPageTab>> UpdateAsync(string root, Guid fileId,
        Action<List<LocalPageTab>>? change = null, CancellationToken token = default)
    {
        var path = Path.Combine(root, "page-tabs", $"{fileId:N}.json");
        await Gate.WaitAsync(token);
        try
        {
            return await Task.Run(() => ReadAndUpdatePageTabs(path, change), token);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static List<LocalPageTab> ReadAndUpdatePageTabs(string path, Action<List<LocalPageTab>>? change)
    {
        var type = PageTabJsonContext.Default.ListLocalPageTab;
        List<LocalPageTab> tabs;
        try
        {
            using var input = File.OpenRead(path);
            tabs = JsonSerializer.Deserialize(input, type) ?? throw new JsonException();
            var ids = new HashSet<Guid>();
            if (tabs.Any(tab => tab is null || tab.Id == Guid.Empty || !ids.Add(tab.Id)
                || string.IsNullOrWhiteSpace(tab.ChapterPath) || string.IsNullOrWhiteSpace(tab.Quote)
                || tab.Title is null || tab.Color is null)) throw new JsonException();
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            tabs = [];
        }
        if (change is null) return tabs;
        change(tabs);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, tabs, type);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return tabs;
    }
}
