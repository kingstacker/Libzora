using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record PdfSelectionPart(int Page, IReadOnlyList<PdfTextRange> Ranges, string Text);

public static class PdfMarkup
{
    public static int Page(string path) => path.StartsWith("pdf:", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(path.AsSpan(path.LastIndexOf(':') + 1), out var page) && page > 0 ? page : 0;

    public static bool Overlaps(ReaderAnnotation a, ReaderAnnotation b)
    {
        if (a.StartOffset >= a.EndOffset || b.StartOffset >= b.EndOffset || a.StartOffset >= b.EndOffset
            || a.EndOffset <= b.StartOffset || Page(a.ChapterPath) != Page(b.ChapterPath)) return false;
        var left = PdfTextRanges.Read(a.Fragment, a.StartOffset, a.EndOffset).OrderBy(x => x.Start);
        var right = PdfTextRanges.Read(b.Fragment, b.StartOffset, b.EndOffset).OrderBy(x => x.Start).ToArray();
        var index = 0;
        foreach (var range in left)
        {
            while (index < right.Length && right[index].End <= range.Start) index++;
            if (index == right.Length) return false;
            if (right[index].Start < range.End) return true;
        }
        return false;
    }

    // Split only for storage. A single comment belongs to the first quoted passage,
    // not to every page in the selection. Each passage remains independently editable.
    public static ReaderAnnotation[] Split(ReaderAnnotation template, IReadOnlyList<PdfSelectionPart> parts)
    {
        return parts.OrderBy(part => part.Page).Select((part, i) => new ReaderAnnotation
        {
            BookId = template.BookId, BookFileId = template.BookFileId,
            ChapterPath = $"pdf:page:{part.Page}", Fragment = PdfTextRanges.Encode(part.Ranges),
            StartOffset = part.Ranges.Min(range => range.Start), EndOffset = part.Ranges.Max(range => range.End),
            SelectedText = part.Text, Note = i == 0 ? template.Note : string.Empty,
            UnderlineStyle = template.UnderlineStyle, Color = template.Color,
            CreatedAt = template.CreatedAt, UpdatedAt = template.UpdatedAt
        }).ToArray();
    }
}
