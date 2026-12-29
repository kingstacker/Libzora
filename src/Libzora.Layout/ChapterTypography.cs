using Libzora.Core;

namespace Libzora.Layout;

/// <summary>Project styles for one composition without changing the shared, parsed chapter.</summary>
internal static class ChapterTypography
{
    public static ChapterContent Apply(ChapterContent source, TypesetLayoutOptions options, CancellationToken token)
    {
        if (options.MangaMode || options.TypographyMode is not (ReaderTypographyMode.Clean or ReaderTypographyMode.Original))
            return source;

        var clean = options.TypographyMode == ReaderTypographyMode.Clean;
        var blocks = new ContentBlock[source.Blocks.Count];
        for (var i = 0; i < blocks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var block = source.Blocks[i];
            // The loader needs indentation enabled to resolve CSS, but supplies a
            // two-em fallback even for paragraphs with no publisher declaration.
            blocks[i] = clean || (!block.ExplicitTextIndent && block.TextIndentEm != 0)
                ? Project(block, clean, options.ParagraphIndent) : block;
        }
        return new ChapterContent
        {
            ChapterPath = source.ChapterPath, Language = source.Language, BodyText = source.BodyText,
            RubyAnnotationRanges = source.RubyAnnotationRanges, FragmentIds = source.FragmentIds,
            FragmentTextOffsets = source.FragmentTextOffsets, Blocks = blocks,
        };
    }

    private static ContentBlock Project(ContentBlock block, bool clean, bool indent)
    {
        var heading = block.Kind == BlockKind.Heading;
        var prose = block.Kind == BlockKind.Paragraph && !block.IsCaption && !block.Style.PreserveWhitespace;
        var scale = heading ? block.HeadingLevel switch { 1 => 1.35f, 2 => 1.22f, _ => 1.12f } : 1f;
        return new ContentBlock
        {
            Box = clean ? default : block.Box,
            Kind = block.Kind, HeadingLevel = block.HeadingLevel, IsCaption = block.IsCaption,
            ElementId = block.ElementId, FragmentIds = block.FragmentIds,
            FootnoteReferenceFragmentIds = block.FootnoteReferenceFragmentIds,
            ListMarker = block.ListMarker, ListLevel = block.ListLevel,
            Style = clean ? CleanStyle(block.Style, scale) : block.Style,
            Center = clean ? heading || block.IsCaption : block.Center,
            AlignRight = !clean && block.AlignRight,
            Justify = clean ? prose : block.Justify,
            TextIndentEm = clean && prose && indent ? 2f : 0f,
            ExplicitTextIndent = false,
            SpaceBeforeLines = clean ? (heading ? 0.85f : 0f) : block.SpaceBeforeLines,
            SpaceAfterLines = clean ? (heading ? 0.9f : 0f) : block.SpaceAfterLines,
            LineHeightFactor = clean ? 0f : block.LineHeightFactor,
            MarginTopEm = clean ? 0f : block.MarginTopEm,
            MarginBottomEm = clean ? 0f : block.MarginBottomEm,
            MarginLeftEm = clean ? 0f : block.MarginLeftEm,
            MarginRightEm = clean ? 0f : block.MarginRightEm,
            PaddingLeftEm = clean ? 0f : block.PaddingLeftEm,
            PaddingRightEm = clean ? 0f : block.PaddingRightEm,
            BorderLeftEm = clean ? 0f : block.BorderLeftEm,
            PageBreakBefore = !clean && block.PageBreakBefore,
            PageBreakAfter = !clean && block.PageBreakAfter,
            KeepWithNext = block.KeepWithNext,
            Items = clean ? block.Items.ConvertAll(item => CleanItem(item, scale)) : block.Items,
            Table = clean && block.Table is { } table ? CleanTable(table) : block.Table,
        };
    }

    private static TypesetInlineStyle CleanStyle(TypesetInlineStyle style, float scale) => new(
        Bold: style.Bold, Italic: style.Italic, Underline: style.Underline, Strikeout: style.Strikeout,
        Superscript: style.Superscript, NoWrap: style.PreserveWhitespace && style.NoWrap)
    {
        FontSizeFactor = scale, Subscript = style.Subscript, Monospace = style.Monospace,
        PreserveWhitespace = style.PreserveWhitespace, VerticalTextCombineLimit = style.VerticalTextCombineLimit,
        VerticalTextOrientation = style.VerticalTextOrientation,
    };

    private static InlineItem CleanItem(InlineItem item, float scale) => new()
    {
        Kind = item.Kind, Text = item.Text, TextStart = item.TextStart, Ghost = item.Ghost,
        Style = CleanStyle(item.Style, scale), RubyText = item.RubyText,
        LinkHref = item.LinkHref, FootnoteHref = item.FootnoteHref, FootnoteText = item.FootnoteText,
        ImagePath = item.ImagePath, ImageHeightEm = item.ImageHeightEm, ImageWidthFactor = item.ImageWidthFactor,
        DecorativeQuote = item.DecorativeQuote, AltText = item.AltText,
    };

    private static ContentTable CleanTable(ContentTable table) => new()
    {
        Rows = table.Rows.Select(row => new ContentTableRow
        {
            Header = row.Header,
            Cells = row.Cells.Select(cell => new ContentTableCell
            {
                Header = cell.Header, ColSpan = cell.ColSpan, RowSpan = cell.RowSpan,
                Items = cell.Items.Select(item => CleanItem(item, 1f)).ToArray(),
            }).ToArray(),
        }).ToArray(),
    };
}
