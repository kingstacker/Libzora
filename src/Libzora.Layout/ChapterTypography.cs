using Libzora.Core;

namespace Libzora.Layout;

/// <summary>Project styles for one composition without changing the shared, parsed chapter.</summary>
internal static class ChapterTypography
{
    public static ChapterContent Apply(ChapterContent source, TypesetLayoutOptions options, CancellationToken token)
    {
        if (options.MangaMode || options.TypographyMode != ReaderTypographyMode.Original)
            return source;

        var blocks = new ContentBlock[source.Blocks.Count];
        for (var i = 0; i < blocks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var block = source.Blocks[i];
            // The loader needs indentation enabled to resolve CSS, but supplies a
            // two-em fallback even for paragraphs with no publisher declaration.
            blocks[i] = !block.ExplicitTextIndent && block.TextIndentEm != 0
                ? WithoutFallbackIndent(block) : block;
        }
        return new ChapterContent
        {
            ChapterPath = source.ChapterPath, Language = source.Language, BodyText = source.BodyText,
            HasExpandedFootnote = source.HasExpandedFootnote,
            RubyAnnotationRanges = source.RubyAnnotationRanges, FragmentIds = source.FragmentIds,
            FragmentTextOffsets = source.FragmentTextOffsets, Blocks = blocks,
        };
    }

    private static ContentBlock WithoutFallbackIndent(ContentBlock block) => new()
    {
        Box = block.Box, Kind = block.Kind, HeadingLevel = block.HeadingLevel, IsCaption = block.IsCaption,
        ElementId = block.ElementId, FragmentIds = block.FragmentIds,
        FootnoteReferenceFragmentIds = block.FootnoteReferenceFragmentIds,
        ListMarker = block.ListMarker, ListLevel = block.ListLevel, Style = block.Style,
        Center = block.Center, AlignRight = block.AlignRight, Justify = block.Justify,
        SpaceBeforeLines = block.SpaceBeforeLines, SpaceAfterLines = block.SpaceAfterLines,
        LineHeightFactor = block.LineHeightFactor,
        MarginTopEm = block.MarginTopEm, MarginBottomEm = block.MarginBottomEm,
        MarginLeftEm = block.MarginLeftEm, MarginRightEm = block.MarginRightEm,
        PaddingLeftEm = block.PaddingLeftEm, PaddingRightEm = block.PaddingRightEm,
        BorderLeftEm = block.BorderLeftEm, PageBreakBefore = block.PageBreakBefore,
        PageBreakAfter = block.PageBreakAfter, KeepWithNext = block.KeepWithNext,
        Items = block.Items, Table = block.Table,
    };
}
