using System.Text;
using SkiaSharp;

namespace Libzora.Layout;

/// <summary>
/// Lays a chapter out as horizontally flowing, vertically stacked pages:
/// blocks advance downward, lines wrap left-to-right, page breaks fall
/// between line boxes. CJK justification expands inter-character gaps,
/// while embedded Latin words retain their shaped internal spacing.
/// Closing punctuation hangs into the trailing margin; opening punctuation
/// never ends a line.
/// </summary>

internal sealed partial class HorizontalComposer
{
    private readonly ComposerContext _context;
    private readonly CellFactory _cells;
    private readonly PageBuilder _pages;
    private float _cursorY;
    private float _previousBlockBottomSpace;

    public HorizontalComposer(ComposerContext context, CellFactory cells, PageBuilder pages)
    {
        _context = context;
        _cells = cells;
        _pages = pages;
        _cursorY = context.Options.ContinuousScroll
            ? Math.Max(12f, Math.Min(24f, context.Options.InsetHorizontal * 0.6f))
            : context.Options.InsetVertical;
    }

    private bool ContinuousScroll => _context.Options.ContinuousScroll;

    private void WrapContinuousScrollPage()
    {
        if (!ContinuousScroll)
        {
            return;
        }

        var pageHeight = Math.Max(1f, _context.Options.ViewportHeight);
        while (_cursorY >= pageHeight - 0.01f)
        {
            _pages.Next();
            _cursorY -= pageHeight;
        }
    }

    private float ContentWidth => _context.Options.ContentWidth;

    private float ContentBottom => _context.Options.InsetVertical + _context.Options.ContentHeight;

    private float BodyLineHeight => _context.Options.BodyLineHeight;

    private float BaseFontSize => _context.Options.BaseFontSize;

    private float InsetH => _context.Options.InsetHorizontal;

    private float InsetV => _context.Options.InsetVertical;

    public void Compose(ChapterContent content)
    {
        _previousBlockBottomSpace = 0f;
        var previousBlockWasHeading = false;
        var previousBlockWasParagraph = false;
        var previousBlockWasImage = false;
        var afterQuote = false;
        var blockIndex = 0;
        foreach (var block in content.Blocks)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            // EPUB epigraphs often stack an attribution, empty <br> paragraphs,
            // padding and margins. Collapse only unadorned spacing on the way
            // back to prose; leave the parsed blocks and text offsets intact.
            var plain = _context.Options.CompactQuoteSpacing && IsPlainQuoteFlow(block);
            if (afterQuote && plain && block.FragmentIds.Count == 0 && block.ElementId is null
                && block.Items.All(i => i.Kind == InlineKind.LineBreak || (i.Kind == InlineKind.Text && string.IsNullOrWhiteSpace(i.Text))))
            {
                blockIndex++;
                continue;
            }
            var quote = plain && (block.Kind == BlockKind.Blockquote || block.AlignRight);
            switch (block.Kind)
            {
                case BlockKind.Image:
                    PlaceImageBlock(block);
                    break;
                case BlockKind.Rule:
                    PlaceRule(block);
                    _previousBlockBottomSpace = 0f;
                    break;
                case BlockKind.Table:
                    PlaceTable(block, previousBlockWasHeading, previousBlockWasImage);
                    break;
                default:
                    var nextKind = blockIndex + 1 < content.Blocks.Count
                        ? content.Blocks[blockIndex + 1].Kind
                        : (BlockKind?)null;
                    PlaceTextBlock(
                        block,
                        previousBlockWasHeading,
                        previousBlockWasParagraph,
                        nextKind == BlockKind.Paragraph,
                        nextKind == BlockKind.Heading,
                        previousBlockWasImage,
                        followsQuote: afterQuote && plain,
                        compactQuote: quote);
                    break;
            }

            afterQuote = quote;
            previousBlockWasHeading = block.Kind == BlockKind.Heading;
            previousBlockWasParagraph = block.Kind == BlockKind.Paragraph;
            previousBlockWasImage = block.Kind == BlockKind.Image;
            blockIndex++;
        }
    }

    private static bool IsPlainQuoteFlow(ContentBlock block) =>
        block.Kind is BlockKind.Paragraph or BlockKind.Blockquote
        && !block.PageBreakBefore && !block.PageBreakAfter && !block.IsCaption && !block.Style.PreserveWhitespace
        && block.Style.BlockBackground is null && block.BorderLeftEm == 0 && block.Box.BorderRightEm == 0
        && block.Box.BorderTopEm == 0 && block.Box.BorderBottomEm == 0;

    private static bool IsLatinProse(ContentBlock block)
    {
        var latin = 0;
        var cjk = 0;
        foreach (var item in block.Items)
        {
            if (item.Ghost || item.Kind is not (InlineKind.Text or InlineKind.Ruby)) continue;
            foreach (var rune in item.Text.EnumerateRunes())
            {
                if (rune.Value <= char.MaxValue && TypesetText.IsLatinLetter((char)rune.Value)) latin++;
                else if (TypesetText.IsCjk(rune.Value) && Rune.IsLetter(rune)) cjk++;
            }
        }
        // Proper names in an English paragraph do not change its rhythm;
        // a Chinese paragraph containing an English name remains CJK prose.
        return latin >= 4 && latin >= cjk * 4;
    }

    private void PlaceTextBlock(
        ContentBlock block,
        bool followsHeading,
        bool followsParagraph = false,
        bool precedesParagraph = false,
        bool precedesHeading = false,
        bool followsImage = false,
        bool allowHyphenation = true,
        bool compactNavigationEntry = false,
        ContentBlock? tablePreview = null,
        bool followsQuote = false,
        bool compactQuote = false)
    {
        var isHeading = block.Kind == BlockKind.Heading;
        var naturalLatin = _context.Options.NaturalLatinTypography
            && (block.Kind is BlockKind.Paragraph or BlockKind.Blockquote or BlockKind.ListItem or BlockKind.Table)
            && !block.Center && !block.AlignRight && IsLatinProse(block);
        var bodyLineHeight = naturalLatin
            ? BaseFontSize * Math.Max(1.4f, _context.Options.LineHeight - 0.2f)
            : BodyLineHeight;
        if (compactNavigationEntry)
        {
            bodyLineHeight = Math.Min(bodyLineHeight, BaseFontSize * 1.32f);
        }
        // A small paragraph gap distinguishes unindented English prose even
        // in compact mode; larger user-selected gaps and indentation remain.
        var paragraphSpacing = naturalLatin && !_context.Options.ParagraphIndent && block.TextIndentEm <= 0f
            ? Math.Max(0.35f, _context.Options.ParagraphSpacingEm)
            : _context.Options.ParagraphSpacingEm;
        var startsAtPageTop = !ContinuousScroll
            && (block.PageBreakBefore
                || (isHeading
                    && !followsHeading
                    && ComposerContext.IsHeadingNavigationTarget(block, _context.Options.NavigationFragments)));
        float leftInset = 0f;
        float rightInset = 0f;
        if (block.Kind == BlockKind.Blockquote)
        {
            leftInset = BaseFontSize * 1.1f + 3f;
            rightInset = BaseFontSize * 1.1f;
        }

        // Publisher margins and padding narrow the text column. They are
        // stored in em so the reader's font scale keeps the proportions.
        var box = block.Box;
        var leftBorder = block.BorderLeftEm * BaseFontSize;
        var rightBorder = box.BorderRightEm * BaseFontSize;
        var leftPadding = block.PaddingLeftEm * BaseFontSize + leftBorder;
        var rightPadding = block.PaddingRightEm * BaseFontSize + rightBorder;
        leftInset += block.MarginLeftEm * BaseFontSize + leftPadding;
        rightInset += block.MarginRightEm * BaseFontSize + rightPadding;
        if (block.ListLevel > 0)
            leftInset += block.ListLevel * BaseFontSize * 1.4f;

        var availWidth = Math.Max(1f, ContentWidth - leftInset - rightInset);
        var blockLeft = InsetH + leftInset;

        var cells = new List<LayoutCell>();
        foreach (var item in block.Items)
        {
            cells.AddRange(_cells.BuildCells(item, vertical: false, maxWordWidth: availWidth, preferLatinFont: naturalLatin));
        }
        CellFactory.CollapseWhitespace(cells, attachFootnoteMarkers: true);
        if (_context.Options.MangaMode
            && cells.All(cell => cell.ImagePath is null && (cell.IsSpace || cell.IsLineBreak)))
        {
            return;
        }
        if (naturalLatin)
        {
            // Some CJK faces use a half-em space even in English. Start with
            // a natural serif-like proportional gap (~0.26em), then share
            // modest expansion (or slight compression) across the line.
            for (var index = 0; index < cells.Count; index++)
            {
                var cell = cells[index];
                if (cell.IsSpace && !cell.Style.PreserveWhitespace)
                    cells[index] = cell with { Advance = Math.Min(cell.Advance, cell.FontSize * 0.26f) };
            }
        }
        ApplyHorizontalMicroTypography(cells, naturalLatin);
        // Measure after Latin whitespace normalization so the continuation
        // aligns under the actual first-line body, including marker spacing.
        var hangingIndent = block.ListMarker is null ? 0f : cells
            .TakeWhile(cell => cell.TextStart < 0)
            .Sum(cell => cell.Advance);
        var rubyGap = _context.RubyGap;

        var precedingPage = _pages.CurrentPageIndex;
        var precedingBottom = _cursorY - _previousBlockBottomSpace;
        if (startsAtPageTop)
        {
            // TOC headings are fragment targets. A page that merely contains
            // the heading is not enough: the target must be the first visible
            // line after a click, just like scrollIntoView({ block: "start" })
            // in the old document reader.
            _pages.NextIfUsed();
            _cursorY = InsetV;
            _previousBlockBottomSpace = 0f;
        }
        else
        {
            var beforeSpace = 0f;
            if (!(block.Kind == BlockKind.Paragraph && (followsParagraph || followsHeading)
                && (_context.Options.ParagraphSpacingMatchesLineHeight || _context.Options.OverridePublisherParagraphSpacing)))
            {
                beforeSpace = block.SpaceBeforeLines * BodyLineHeight
                    + block.MarginTopEm * BaseFontSize;
            }
            if (followsHeading || followsImage)
            {
                // Collapse the following block's top margin against the heading
                // or image's bottom space instead of stacking both margins.
                beforeSpace = Math.Max(0f, beforeSpace - _previousBlockBottomSpace);
            }
            // The preceding quote has already paid the entire inter-block gap.
            if (!followsQuote) _cursorY += beforeSpace;
        }

        // True float:left drop cap: extract an initial oversized floated letter
        // so the first 2-3 lines wrap beside it instead of pushing them down.
        LayoutCell? floatedDropCap = null;
        var dropCapWidth = 0f;
        var dropCapLines = 0;
        if (!isHeading
            && !block.Center
            && !block.AlignRight
            && block.ListMarker is null
            && cells.Count >= 2)
        {
            var firstNonSpace = cells.FindIndex(c => !c.IsSpace && !c.IsLineBreak);
            if (firstNonSpace >= 0)
            {
                var candidate = cells[firstNonSpace];
                if (candidate.Style.FloatLeft
                    && candidate.Style.FontSizeFactor >= 1.5f
                    && candidate.ImagePath is null
                    && candidate.TextLength is > 0 and <= 2
                    && candidate.Advance < availWidth * 0.4f)
                {
                    floatedDropCap = candidate;
                    cells.RemoveAt(firstNonSpace);
                    dropCapWidth = candidate.Advance + BaseFontSize * 0.25f;
                    dropCapLines = Math.Clamp((int)Math.Ceiling((candidate.Ascent + candidate.Descent) / bodyLineHeight), 2, 4);
                }
            }
        }

        // Adapt default CJK 2em indentation for Latin prose: keep the first
        // paragraph after a heading flush left, and use a calmer 1.25em indent
        // on subsequent paragraphs unless publisher CSS explicitly set one.
        var effectiveIndentEm = floatedDropCap is not null ? 0f : block.TextIndentEm;
        if (naturalLatin && !block.ExplicitTextIndent && effectiveIndentEm > 0f)
        {
            effectiveIndentEm = followsHeading ? 0f : Math.Min(effectiveIndentEm, 1.25f);
        }

        List<LineBox> lines;
        var effectiveHyphenation = allowHyphenation && !isHeading && !compactNavigationEntry;
        if (effectiveHyphenation
            && CanUseKnuthPlass(cells, naturalLatin)
            && TryBreakLinesKnuthPlass(cells, availWidth, effectiveIndentEm * BaseFontSize,
                hangingIndent, preferLatinFont: true, dropCapWidth, dropCapLines,
                justify: block.Justify && !_context.Options.AlignLeft) is { } optimalLines)
        {
            lines = optimalLines;
        }
        else
        {
            lines = BreakLines(cells, availWidth, effectiveIndentEm * BaseFontSize,
                allowPageAnchor: true, continuationIndent: hangingIndent, preferLatinFont: naturalLatin,
                dropCapWidth: dropCapWidth, dropCapLines: dropCapLines, allowHyphenation: effectiveHyphenation,
                balanceMixed: block.Justify && !_context.Options.AlignLeft && !block.Center && !block.AlignRight
                    && !isHeading && !compactNavigationEntry);
        }
        if (compactQuote)
        {
            while (lines.Count > 1 && lines[^1].Cells.Count == 0 && !lines[^1].StartsAnchoredPage)
                lines.RemoveAt(lines.Count - 1);
        }
        var anchorLineIndex = lines.FindIndex(line => line.StartsAnchoredPage);

        // Compute line height per line rather than taking the paragraph maximum:
        // a single drop-cap, ruby annotation or inline graphic only expands the
        // line it sits on instead of blowing up every line in the paragraph.
        var lineHeights = new float[lines.Count];
        var lineRubyShelves = new float[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            (lineHeights[i], lineRubyShelves[i]) = ComputeLineMetrics(
                lines[i], block, isHeading, bodyLineHeight, rubyGap);
        }

        // Reserve the outer edges in fitting calculations only. The actual
        // line metrics, glyph baselines and selection bounds stay unchanged.
        var topSpace = (box.PaddingTopEm + box.BorderTopEm) * BaseFontSize;
        var bottomSpace = (box.PaddingBottomEm + box.BorderBottomEm) * BaseFontSize;
        if (followsQuote) topSpace = 0;
        if (compactQuote) bottomSpace = Math.Min(bottomSpace, BaseFontSize * 0.25f);
        var textHeights = lineHeights;
        if (lines.Count > 0 && (topSpace > 0 || bottomSpace > 0))
        {
            lineHeights = (float[])textHeights.Clone();
            lineHeights[0] += topSpace;
            lineHeights[^1] += bottomSpace;
        }

        // Keep-with-next: avoid stranding a subheading (or break-after: avoid
        // block) at the bottom of a page without room for its following text.
        if (!ContinuousScroll && block.KeepWithNext && !startsAtPageTop && _pages.CurrentPageHasContent && lineHeights.Length > 0)
        {
            var blockHeight = 0f;
            for (var i = 0; i < lineHeights.Length; i++) blockHeight += lineHeights[i];
            var afterReserve = ComputeBlockBottomSpace(block, precedesParagraph, precedesHeading, paragraphSpacing)
                + bodyLineHeight * 1.8f;
            if (_cursorY + blockHeight + afterReserve > ContentBottom + 0.01f
                && blockHeight + afterReserve <= _context.Options.ContentHeight)
            {
                _pages.NextIfUsed();
                _cursorY = InsetV;
            }
        }

        // Keep a floated drop cap together with the lines wrapped beside it.
        if (!ContinuousScroll && floatedDropCap is not null && _pages.CurrentPageHasContent && lineHeights.Length > 0)
        {
            var dropHeight = 0f;
            var spanCount = Math.Min(dropCapLines, lineHeights.Length);
            for (var i = 0; i < spanCount; i++) dropHeight += lineHeights[i];
            dropHeight = Math.Max(dropHeight, floatedDropCap.Ascent + floatedDropCap.Descent);
            if (_cursorY + dropHeight > ContentBottom + 0.01f)
            {
                _pages.NextIfUsed();
                _cursorY = InsetV;
            }
        }

        var dropCapPlaced = false;
        var lineIndex = 0;
        if (ContinuousScroll)
        {
            WrapContinuousScrollPage();
            while (lineIndex < lines.Count)
            {
                _context.CancellationToken.ThrowIfCancellationRequested();
                WrapContinuousScrollPage();
                var pageSliceTop = _cursorY;
                var firstSlice = lineIndex == 0;
                if (firstSlice) _cursorY += topSpace;
                var pageHeight = Math.Max(1f, _context.Options.ViewportHeight);
                if (floatedDropCap is not null && !dropCapPlaced && lineIndex == 0)
                {
                    dropCapPlaced = true;
                    var firstLineHeight = textHeights[0];
                    var firstBaseline = _cursorY
                        + firstLineHeight / 2f
                        + (lines[0].Ascent - lines[0].Descent) / 2f;
                    var capTop = firstBaseline - lines[0].Ascent;
                    var capBaseline = capTop + floatedDropCap.Ascent;
                    var dropLine = new LineBox();
                    dropLine.Add(floatedDropCap);
                    PlaceLine(dropLine, blockLeft, capBaseline, capTop, floatedDropCap.Ascent + floatedDropCap.Descent, rubyGap);
                }

                while (lineIndex < lines.Count && (lineIndex == 0 || _cursorY < pageHeight - 0.01f))
                {
                    var line = lines[lineIndex];
                    var lineHeight = textHeights[lineIndex];
                    var rubyShelf = lineRubyShelves[lineIndex];
                    if (lineIndex == 0)
                    {
                        _pages.RecordFragment(block.ElementId, _cursorY);
                        _pages.RecordFragments(block.FragmentIds, _cursorY);
                    }

                    var baseline = _cursorY
                        + lineHeight / 2f
                        + (line.Ascent - line.Descent) / 2f
                        + rubyShelf / 2f;

                    var lineAvail = Math.Max(BaseFontSize * 2f, availWidth - line.FloatLeftInset);
                    var startX = blockLeft + line.FloatLeftInset + line.Indent;
                    var isLastLine = lineIndex == lines.Count - 1 || line.EndsWithForcedBreak;
                    if (block.Center)
                    {
                        startX = blockLeft + line.FloatLeftInset + Math.Max(0f, (lineAvail - line.Used) / 2f);
                    }
                    else if (block.AlignRight)
                    {
                        startX = blockLeft + line.FloatLeftInset + Math.Max(0f, lineAvail - line.Used);
                    }
                    else if (block.Justify && !_context.Options.AlignLeft && !isLastLine)
                    {
                        var extra = lineAvail - line.Indent - line.Used;
                        if (extra > 0f || (naturalLatin && extra < -0.01f) || line.HasHangingPunctuation || line.OpticalTrailingProtrusion > 0f)
                        {
                            line.TryJustify(extra, BaseFontSize, naturalLatin);
                        }
                    }

                    PlaceLine(line, startX, baseline, _cursorY, lineHeight, rubyGap);
                    _cursorY += lineHeight;
                    lineIndex++;
                }

                RecordBlockSlice(pageSliceTop, firstSlice);

                WrapContinuousScrollPage();
            }
        }
        else
        while (lineIndex < lines.Count)
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            if (lines[lineIndex].StartsAnchoredPage)
            {
                _pages.NextIfUsed();
                _cursorY = InsetV;
            }
            if (_cursorY + lineHeights[lineIndex] > ContentBottom + 0.01f)
            {
                _pages.NextIfUsed();
                _cursorY = InsetV;
            }

            var capacity = CountFittingLines(lineHeights, lineIndex, _cursorY, ContentBottom);
            if (capacity <= 0)
            {
                _pages.NextIfUsed();
                _cursorY = InsetV;
                capacity = Math.Max(1, CountFittingLines(lineHeights, lineIndex, _cursorY, ContentBottom));
            }

            var remaining = lines.Count - lineIndex;
            if (anchorLineIndex > lineIndex) capacity = Math.Min(capacity, anchorLineIndex - lineIndex);
            if (capacity >= remaining)
            {
                capacity = remaining;
            }
            else
            {
                // Widow: a single line stranded at the bottom of a page is
                // moved with its paragraph to the next page when possible.
                if (_context.Options.AvoidWidowsAndOrphans && capacity == 1
                    && remaining > 1
                    && _pages.CurrentPageHasContent)
                {
                    _pages.NextIfUsed();
                    _cursorY = InsetV;
                    continue;
                }

                // Orphan: leave at least two lines for the following page
                // instead of a single line starting a new page. When only two
                // lines fit, reducing further would create a widow instead.
                if (_context.Options.AvoidWidowsAndOrphans && capacity >= 3 && remaining - capacity == 1)
                {
                    capacity--;
                }
            }

            var pageSliceTop = _cursorY;
            var firstSlice = lineIndex == 0;
            if (firstSlice) _cursorY += topSpace;
            if (floatedDropCap is not null && !dropCapPlaced && lineIndex == 0)
            {
                dropCapPlaced = true;
                var firstLineHeight = textHeights[0];
                var firstBaseline = _cursorY
                    + firstLineHeight / 2f
                    + (lines[0].Ascent - lines[0].Descent) / 2f;
                var capTop = firstBaseline - lines[0].Ascent;
                var capBaseline = capTop + floatedDropCap.Ascent;
                var dropLine = new LineBox();
                dropLine.Add(floatedDropCap);
                PlaceLine(dropLine, blockLeft, capBaseline, capTop, floatedDropCap.Ascent + floatedDropCap.Descent, rubyGap);
            }

            for (var placed = 0; placed < capacity; placed++, lineIndex++)
            {
                var line = lines[lineIndex];
                var lineHeight = textHeights[lineIndex];
                var rubyShelf = lineRubyShelves[lineIndex];
                if (lineIndex == 0)
                {
                    _pages.RecordFragment(block.ElementId, _cursorY);
                    _pages.RecordFragments(block.FragmentIds, _cursorY);
                }

                var baseline = _cursorY
                    + lineHeight / 2f
                    + (line.Ascent - line.Descent) / 2f
                    + rubyShelf / 2f;

                var lineAvail = Math.Max(BaseFontSize * 2f, availWidth - line.FloatLeftInset);
                var startX = blockLeft + line.FloatLeftInset + line.Indent;
                var isLastLine = lineIndex == lines.Count - 1 || line.EndsWithForcedBreak;
                if (block.Center)
                {
                    startX = blockLeft + line.FloatLeftInset + Math.Max(0f, (lineAvail - line.Used) / 2f);
                }
                else if (block.AlignRight)
                {
                    startX = blockLeft + line.FloatLeftInset + Math.Max(0f, lineAvail - line.Used);
                }
                else if (block.Justify && !_context.Options.AlignLeft && !isLastLine)
                {
                    var extra = lineAvail - line.Indent - line.Used;
                    if (extra > 0f || (naturalLatin && extra < -0.01f) || line.HasHangingPunctuation || line.OpticalTrailingProtrusion > 0f)
                    {
                        line.TryJustify(extra, BaseFontSize, naturalLatin);
                    }
                }

                PlaceLine(line, startX, baseline, _cursorY, lineHeight, rubyGap);
                _cursorY += lineHeight;
            }

            RecordBlockSlice(pageSliceTop, firstSlice);

            if (lineIndex < lines.Count)
            {
                _pages.NextIfUsed();
                _cursorY = InsetV;
            }
        }

        // The last line already advanced the cursor by one line height. In
        // compact mode, consecutive paragraphs need no additional gap.
        if (block.PageBreakAfter && !ContinuousScroll)
        {
            _pages.NextIfUsed();
            _cursorY = InsetV;
            _previousBlockBottomSpace = 0f;
        }
        else
        {
            var paragraphGap = ComputeBlockBottomSpace(block, precedesParagraph, precedesHeading, paragraphSpacing);
            // Cap before scroll slicing so even a large CSS margin cannot push
            // the next block into an empty slice and then rewind its cursor.
            if (compactQuote && !precedesHeading)
                paragraphGap = Math.Min(paragraphGap, Math.Max(0.55f * BodyLineHeight, paragraphSpacing * BaseFontSize));
            _previousBlockBottomSpace = paragraphGap;
            _cursorY += paragraphGap;
            WrapContinuousScrollPage();
        }

        void RecordBlockSlice(float top, bool firstSlice)
        {
            var lastSlice = lineIndex == lines.Count;
            if (lastSlice) _cursorY += bottomSpace;
            var left = blockLeft - leftPadding;
            var right = blockLeft + availWidth + rightPadding;
            if (_cursorY <= top) return;
            if (firstSlice && box.ConnectBefore && precedingPage == _pages.CurrentPageIndex)
                top = Math.Min(top, Math.Max(ContinuousScroll ? 0f : InsetV, precedingBottom));
            if (block.Style.BlockBackground is { Alpha: > 0 } fill)
            {
                // Include padding but not margins, once per page, not once per line.
                _pages.AddDecoration(new PlacedRect
                {
                    Kind = DecorationKind.BlockBackground,
                    Fill = fill,
                    Rect = new SKRect(left, top, right, _cursorY),
                });
            }
            if (leftBorder > 0) Border(new(left, top, left + leftBorder, _cursorY), box.Colors.Left, DecorationKind.BlockquoteBar);
            if (rightBorder > 0) Border(new(right - rightBorder, top, right, _cursorY), box.Colors.Right);
            if (firstSlice && box.BorderTopEm > 0)
                Border(new(left + leftBorder, top, right - rightBorder, top + box.BorderTopEm * BaseFontSize), box.Colors.Top);
            if (lastSlice && box.BorderBottomEm > 0)
                Border(new(left + leftBorder, _cursorY - box.BorderBottomEm * BaseFontSize, right - rightBorder, _cursorY), box.Colors.Bottom);

            void Border(SKRect rect, SKColor? color, DecorationKind kind = DecorationKind.BlockBorder) =>
                _pages.AddDecoration(new PlacedRect { Kind = kind, Rect = rect, Fill = color ?? block.Style.BlockInk });

            if (tablePreview is null) return;
            _pages.AddTable(new PlacedTable
            {
                Rect = new SKRect(blockLeft, top, blockLeft + availWidth, _cursorY),
                Block = tablePreview,
            });
        }
    }

    private float ComputeBlockBottomSpace(
        ContentBlock block,
        bool precedesParagraph,
        bool precedesHeading,
        float paragraphSpacing)
    {
        if (block.PageBreakAfter && !ContinuousScroll)
        {
            return 0f;
        }

        if (block.Kind == BlockKind.Paragraph && precedesParagraph
            && _context.Options.OverridePublisherParagraphSpacing)
        {
            return paragraphSpacing * BaseFontSize;
        }

        if (block.Kind == BlockKind.Paragraph && precedesParagraph
            && _context.Options.ParagraphSpacingMatchesLineHeight)
        {
            return 0f;
        }

        var bottomSpace = block.SpaceAfterLines * BodyLineHeight
            + block.MarginBottomEm * BaseFontSize;
        if (block.Kind == BlockKind.Paragraph)
        {
            bottomSpace += paragraphSpacing * BaseFontSize;
        }
        else if (block.Kind == BlockKind.Heading && !precedesHeading)
        {
            // Headings with tight CSS line-height or small margin-bottom need
            // clear visual separation before body content begins.
            bottomSpace = Math.Max(bottomSpace, Math.Max(BodyLineHeight * 0.90f, BaseFontSize * 1.50f));
        }

        return bottomSpace;
    }
}
