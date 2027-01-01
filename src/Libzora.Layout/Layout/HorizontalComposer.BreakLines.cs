using SkiaSharp;

namespace Libzora.Layout;

/// <summary>
/// Line breaking and punctuation rules.
/// </summary>
internal sealed partial class HorizontalComposer
{
    /// <summary>
    /// Greedy line fitting. Eligible closing CJK marks hang cleanly into the
    /// trailing margin; opening marks never end a line; CJK numeric clusters
    /// stay together; and long Latin words before trailing punctuation still
    /// get a hyphenation opportunity.
    /// </summary>
    private List<LineBox> BreakLines(List<LayoutCell> cells, float availWidth, float firstLineIndent,
        bool allowPageAnchor = false, float continuationIndent = 0f, bool preferLatinFont = false,
        float dropCapWidth = 0f, int dropCapLines = 0, bool allowHyphenation = true, bool balanceMixed = false)
    {
        var lines = new List<LineBox>();
        var line = new LineBox { FloatLeftInset = dropCapLines > 0 ? dropCapWidth : 0f };
        var indentApplied = false;

        float EffectiveAvailWidth(LineBox currentLine) =>
            Math.Max(BaseFontSize * 2f, availWidth - currentLine.FloatLeftInset);

        LineBox MakeNextLine(bool startsAnchoredPage = false) => new()
        {
            StartsAnchoredPage = startsAnchoredPage,
            Indent = continuationIndent,
            FloatLeftInset = lines.Count < dropCapLines ? dropCapWidth : 0f,
        };

        // A Latin font preference is not a language detector: pure English
        // still needs its configured hyphenation with the default body face.
        var keepLatinWords = !preferLatinFont && cells.Exists(IsCjkIdeographCell);
        var measuredThrough = -1;
        for (var cellIndex = 0; cellIndex < cells.Count; cellIndex++)
        {
            var cell = cells[cellIndex];
            _context.CancellationToken.ThrowIfCancellationRequested();
            if (allowPageAnchor && _context.StartsAnchoredPage(cell))
            {
                if (line.Cells.Count > 0) lines.Add(line);
                line = MakeNextLine(startsAnchoredPage: true);
                _context.PageStartConsumed = true;
                // An anchor within a paragraph is a continuation, not a new indent.
                if (lines.Count > 0)
                {
                    indentApplied = true;
                }
                else
                {
                    line.Indent = 0f;
                }
            }
            if (cell.IsLineBreak)
            {
                line.EndsWithForcedBreak = true;
                lines.Add(line);
                line = MakeNextLine();
                indentApplied = true;
                continue;
            }

            if (cell.IsSpace && !cell.Style.PreserveWhitespace && line.Cells.Count == 0)
            {
                continue; // no leading whitespace
            }

            if (!indentApplied)
            {
                line.Indent = firstLineIndent;
                indentApplied = true;
            }

            var joinedToPrevious = cellIndex > 0 && KeepCellsTogether(cells[cellIndex - 1], cell);
            var joinedToNext = cellIndex + 1 < cells.Count && KeepCellsTogether(cell, cells[cellIndex + 1]);
            var lineAvail = EffectiveAvailWidth(line);
            // A numeric phrase or a word split by inline markup is a preferred
            // unit, never CSS nowrap. Measure once, including attached marks,
            // and fall back to ordinary wrapping if a fresh line is too narrow.
            if (cellIndex > measuredThrough && !joinedToPrevious && !joinedToNext
                && !cell.Style.PreserveWhitespace && !cell.IsSpace)
            {
                measuredThrough = PreferredTokenEnd(cells, cellIndex, keepLatinWords);
                if (line.Cells.Count > 0 && (measuredThrough > cellIndex || (keepLatinWords && cell.IsLatinWord)))
                {
                    var width = -cells[measuredThrough].TrailingLetterSpacing;
                    for (var i = cellIndex; i <= measuredThrough; i++) width += cells[i].Advance;
                    var nextWidth = Math.Max(BaseFontSize * 2f,
                        availWidth - (lines.Count + 1 < dropCapLines ? dropCapWidth : 0f));
                    if (width + continuationIndent <= nextWidth + 0.01f
                        && line.Indent + line.Used + line.Cells[^1].TrailingLetterSpacing + width > lineAvail + 0.01f)
                    {
                        if (line.Cells[^1].IsSpace && !line.Cells[^1].Style.PreserveWhitespace) line.RemoveLast();
                        if (line.Cells.Count > 0)
                        {
                            if (balanceMixed && keepLatinWords)
                            {
                                line.BeforeMixedToken = true;
                                if (lines.Count > 0)
                                {
                                    var previous = lines[^1];
                                    line.BalanceWith(previous, EffectiveAvailWidth(previous), lineAvail, BaseFontSize);
                                }
                            }
                            lines.Add(line);
                            line = MakeNextLine();
                            lineAvail = EffectiveAvailWidth(line);
                        }
                    }
                }
            }

            if (joinedToNext && !joinedToPrevious)
            {
                var end = cellIndex;
                var width = 0f;
                do
                {
                    width += cells[++end].Advance;
                } while (end + 1 < cells.Count && KeepCellsTogether(cells[end], cells[end + 1]));
                width += cell.TrailingLetterSpacing - cells[end].TrailingLetterSpacing;

                if (line.Cells.Count > 0 && line.Indent + line.WidthWith(cell) + width > lineAvail + 0.01f)
                {
                    if (line.Cells[^1].IsSpace && !line.Cells[^1].Style.PreserveWhitespace)
                        line.RemoveLast();
                    if (line.Cells.Count > 0)
                    {
                        lines.Add(line);
                        line = MakeNextLine();
                    }
                }
            }

            // An explicitly unbreakable run may be wider than the viewport.
            // Keep it intact on its own line, as CSS nowrap requires.
            var fits = joinedToPrevious || joinedToNext
                || line.Indent + line.WidthWith(cell) <= lineAvail + 0.01f;
            while (!fits
                && allowHyphenation
                && _cells.TrySplitForHyphenation(
                    cell, lineAvail - line.Indent - line.Used - 0.01f, out var head, out var tail, preferLatinFont))
            {
                // Break the word at an English syllable boundary rather than
                // leaving a conspicuous gap. The source offsets stay contiguous.
                line.Add(head);
                line.OpticalTrailingProtrusion = ComputeOpticalTrailingProtrusion(head);
                lines.Add(line);
                line = MakeNextLine();
                lineAvail = EffectiveAvailWidth(line);
                cell = tail;
                fits = line.Indent + line.WidthWith(cell) <= lineAvail + 0.01f;
            }

            if (!fits)
            {
                // Horizontal hanging punctuation: let one closing CJK mark
                // sit in the trailing margin instead of pulling a whole
                // character down and stretching the entire line. Skip when
                // another closing mark follows (e.g. "。”") so the second
                // mark cannot be orphaned at the start of the next line.
                var nextIsClosing = cellIndex + 1 < cells.Count && IsClosingMark(cells[cellIndex + 1]);
                var maxHang = Math.Min(InsetH * 0.72f, BaseFontSize * 0.72f);
                if (_context.Options.HangingPunctuation
                    && !line.HasHangingPunctuation
                    && line.Cells.Count > 0
                    && !nextIsClosing
                    && !cell.FootnoteMarker && cell.RubyAnnotation is null
                    && TypesetText.IsHangablePunctuation(cell.Text)
                    && cell.Advance <= maxHang + 0.01f
                    && line.Indent + line.Used <= lineAvail + 0.01f)
                {
                    line.Add(cell);
                    line.HasHangingPunctuation = true;
                    lines.Add(line);
                    line = MakeNextLine();
                    continue;
                }

                var pulled = new List<LayoutCell>();

                if (IsClosingMark(cell))
                {
                    // Move closing marks or footnote references with their
                    // preceding text. A note may have an explicit space.
                    var keepFootnoteWithBase = cell.FootnoteMarker;
                    while (line.Cells.Count > 0 && (keepFootnoteWithBase || pulled.Count < 4))
                    {
                        var trailing = line.Cells[^1];
                        if (!IsClosingMark(trailing) && !(keepFootnoteWithBase && trailing.IsSpace))
                            break;

                        keepFootnoteWithBase |= trailing.FootnoteMarker;
                        pulled.Insert(0, trailing);
                        line.RemoveLast();
                    }

                    if (line.Cells.Count > 0)
                    {
                        pulled.Insert(0, line.Cells[^1]);
                        line.RemoveLast();
                    }

                    // If a long English word was pulled solely because its
                    // trailing punctuation did not fit (e.g. "internationalization,"),
                    // still try hyphenating that word so the line stays balanced.
                    if (allowHyphenation && pulled.Count > 0 && pulled[0].IsLatinWord)
                    {
                        var room = lineAvail - line.Indent - line.Used - 0.01f;
                        if (room > BaseFontSize * 1.5f
                            && _cells.TrySplitForHyphenation(
                                pulled[0], room, out var head, out var tail, preferLatinFont))
                        {
                            line.Add(head);
                            pulled[0] = tail;
                        }
                    }
                }

                // Keep numeric clusters (e.g. "第12章", "2026年") together
                // across horizontal line breaks, matching vertical typesetting.
                var keepGuard = 0;
                while (line.Cells.Count > 1 && keepGuard < 3)
                {
                    var rightText = pulled.Count > 0 ? pulled[0].Text : cell.Text;
                    var leftCell = line.Cells[^1];
                    if (leftCell.IsSpace || !TypesetText.ShouldKeepTogether(leftCell.Text, rightText))
                    {
                        break;
                    }

                    pulled.Insert(0, leftCell);
                    line.RemoveLast();
                    keepGuard++;
                }

                // Opening marks (including nested ones like “《 or （“) must
                // never end a line.
                var openGuard = 0;
                while (line.Cells.Count > 1 && IsOpeningMark(line.Cells[^1]) && openGuard < 4)
                {
                    pulled.Insert(0, line.Cells[^1]);
                    line.RemoveLast();
                    openGuard++;
                }

                if (line.Cells.Count == 1 && IsOpeningMark(line.Cells[0]) && !line.StartsAnchoredPage)
                {
                    pulled.Insert(0, line.Cells[0]);
                    line.RemoveLast();
                }

                while (pulled.Count > 0 && line.Cells.Count > 0 && KeepCellsTogether(line.Cells[^1], pulled[0]))
                {
                    pulled.Insert(0, line.Cells[^1]);
                    line.RemoveLast();
                }

                if (line.Cells.Count > 0)
                {
                    if (!line.HasHangingPunctuation)
                    {
                        line.OpticalTrailingProtrusion = ComputeOpticalTrailingProtrusion(line.Cells[^1]);
                    }
                    lines.Add(line);
                    line = MakeNextLine();
                }

                // Recheck the moved word together with its following marks.
                // The first split may have used the old line's remaining room.
                // Opening brackets can have moved with the word. Count their
                // width on the first fragment only; the tail keeps the closers.
                var word = 0;
                var prefixWidth = 0f;
                while (word < pulled.Count && IsOpeningMark(pulled[word]))
                    prefixWidth += pulled[word++].Advance;
                if (word < pulled.Count && (pulled[word].IsLatinWord || IsNumber(pulled[word]))
                    && !KeepCellsTogether(pulled[word], pulled.Count > word + 1 ? pulled[word + 1] : cell))
                {
                    var suffixWidth = pulled.Skip(word + 1).Sum(candidate => candidate.Advance)
                        + cell.Advance - cell.TrailingLetterSpacing;
                    while (line.Indent + prefixWidth + pulled[word].Advance + suffixWidth > EffectiveAvailWidth(line) + 0.01f
                        && _cells.TrySplitWordForClosingMark(pulled[word], EffectiveAvailWidth(line) - line.Indent - prefixWidth,
                            allowHyphenation, preferLatinFont, out var movedHead, out var movedTail))
                    {
                        for (var i = 0; i < word; i++) line.Add(pulled[i]);
                        pulled.RemoveRange(0, word);
                        word = 0;
                        prefixWidth = 0f;
                        line.Add(movedHead);
                        line.OpticalTrailingProtrusion = ComputeOpticalTrailingProtrusion(movedHead);
                        lines.Add(line);
                        line = MakeNextLine();
                        pulled[0] = movedTail;
                    }
                }

                foreach (var pulledCell in pulled)
                {
                    line.Add(pulledCell);
                }
            }

            if (cell.IsSpace && !cell.Style.PreserveWhitespace && line.Cells.Count == 0)
            {
                continue;
            }

            line.Add(cell);
        }

        if (line.Cells.Count > 0)
        {
            lines.Add(line);
        }

        if (_context.Options.AvoidWidowsAndOrphans && lines.Count >= 2)
        {
            var previous = lines[^2];
            var last = lines[^1];
            if (!previous.EndsWithForcedBreak && !previous.HasHangingPunctuation && !last.StartsAnchoredPage
                && previous.Cells.Count >= 5 && last.Cells.Count is 1 or 2 && IsCjkIdeographCell(last.Cells[0])
                && (last.Cells.Count == 1 || IsClosingMark(last.Cells[1])))
            {
                var moved = previous.Cells[^1];
                var before = previous.Cells[^2];
                if (IsCjkIdeographCell(moved) && !moved.Style.PreserveWhitespace && !last.Cells[0].Style.PreserveWhitespace
                    && !IsOpeningMark(before)
                    && !KeepCellsTogether(before, moved) && !IsTokenGap(previous.Cells, previous.Cells.Count - 2)
                    && !TypesetText.ShouldKeepTogether(before.Text, moved.Text)
                    && last.Indent + moved.Advance + last.Used <= EffectiveAvailWidth(last) + 0.01f)
                {
                    previous.RemoveLast();
                    previous.OpticalTrailingProtrusion = ComputeOpticalTrailingProtrusion(before);
                    var balanced = new LineBox { Indent = last.Indent, FloatLeftInset = last.FloatLeftInset };
                    balanced.Add(moved);
                    foreach (var trailing in last.Cells) balanced.Add(trailing);
                    lines[^1] = balanced;
                }
            }
        }
        return lines;
    }

    private static int PreferredTokenEnd(List<LayoutCell> cells, int start, bool keepLatinWords)
    {
        var first = start;
        while (first + 1 < cells.Count && first - start < 4 && IsOpeningMark(cells[first])
            && !cells[first + 1].IsLineBreak) first++;
        var end = first;
        while (end + 1 < cells.Count && IsTokenGap(cells, end)) end++;
        if (end == first && !IsNumber(cells[first]) && (!keepLatinWords || !cells[first].IsLatinWord))
            return start;

        while (end + 1 < cells.Count && IsClosingMark(cells[end + 1])) end++;
        return end;
    }

    private static bool IsNumber(LayoutCell cell) => cell.Text.Length > 0 && char.IsDigit(cell.Text[0]);

    private static bool IsUnit(LayoutCell cell) => TypesetText.IsNumericPostfix(cell.Text)
        || cell.Character is '磅' or '克' or '斤' or '米' or '吨' or '升' or '元' or '‰' or '‱';

    private static bool IsNumericSeparator(List<LayoutCell> cells, int i)
    {
        if (i <= 0 || i + 1 >= cells.Count || !IsNumber(cells[i + 1])) return false;
        var left = cells[i - 1];
        var separator = cells[i];
        if (separator.IsSpace || separator.Character is '\u2009' or '\u202f' or '\u00a0')
        {
            var next = cells[i + 1].Text;
            return IsNumber(left) && char.IsDigit(left.Text[^1]) && next.Length >= 3
                && char.IsDigit(next[1]) && char.IsDigit(next[2]) && (next.Length == 3 || !char.IsDigit(next[3]));
        }
        return separator.Character is '∶' or ':' or '：' or '/' or '／' or '⁄' or '.' or ','
            && (IsNumber(left) || (i >= 2 && IsUnit(left) && IsNumber(cells[i - 2])));
    }

    private static bool IsTokenGap(List<LayoutCell> cells, int i)
    {
        var left = cells[i];
        var right = cells[i + 1];
        if (left.IsLineBreak || right.IsLineBreak || left.Style.PreserveWhitespace || right.Style.PreserveWhitespace
            || left.FootnoteMarker || right.FootnoteMarker)
            return false;
        return (IsNumber(left) && (IsUnit(right) || IsNumber(right)))
            || (TypesetText.IsNumericPrefix(left.Text) && IsNumber(right))
            || (left.IsLatinWord && right.IsLatinWord && TypesetText.IsLatinLetter(left.Text[^1])
                && TypesetText.IsLatinLetter(right.Text[0]))
            || IsNumericSeparator(cells, i) || IsNumericSeparator(cells, i + 1);
    }

    private static bool IsWordSpace(List<LayoutCell> cells, int i) =>
        cells[i].IsSpace && !IsNumericSeparator(cells, i);

    private static bool KeepCellsTogether(LayoutCell left, LayoutCell right) =>
        !left.IsLineBreak && !right.IsLineBreak
        && (right.ContinuesRubyBase || left.IsNonBreakingSpace || right.IsNonBreakingSpace
            || (left.Style.NoWrap && right.Style.NoWrap && !left.FootnoteMarker && !right.FootnoteMarker));

    private static bool IsClosingMark(LayoutCell cell) =>
        cell.FootnoteMarker || cell.Character is '%' or '％' or '‰' or '‱'
        || (cell.Character is { } c && TypesetText.IsProhibitedAtLineStart(c));

    private static bool IsOpeningMark(LayoutCell cell) =>
        cell.Character is { } c && TypesetText.IsProhibitedAtLineEnd(c);
}
