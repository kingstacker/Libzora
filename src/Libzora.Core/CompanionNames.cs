using System.Globalization;
using System.Text;

namespace Libzora.Core;

public sealed record AccountCompanionNameUpdate(string Role, string? Name);

public static class CompanionNames
{
    public static bool IsRole(string role) =>
        role is "tree" or "plum" or "orchid" or "bamboo" or "chrysanthemum" or "cat" or "dog" or "fox";

    // Match the widget's 16 user-perceived characters, not UTF-16 code units.
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var text = new StringBuilder();
        var space = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                space = text.Length != 0;
                continue;
            }
            if (space) text.Append(' ');
            space = false;
            text.Append(rune.ToString());
        }
        if (text.Length == 0) return null;
        var full = text.ToString();
        var indices = StringInfo.ParseCombiningCharacters(full);
        var result = indices.Length > 16 ? full[..indices[16]].TrimEnd() : full;
        if (Encoding.UTF8.GetByteCount(result) > 256)
            throw new ArgumentException("名字过长。", nameof(value));
        return result;
    }

    public static bool Valid(IDictionary<string,string>? names)
    {
        if (names is null || names.Count > 8) return false;
        try { return names.All(pair => IsRole(pair.Key) && pair.Value is not null && Normalize(pair.Value) == pair.Value); }
        catch (ArgumentException) { return false; }
    }
}
