namespace Libzora.Core;

public sealed record TtsPauseProfile(
    int CommaMs,
    int SemicolonMs,
    int ColonMs,
    int PeriodMs,
    int QuestionMs,
    int ExclamationMs,
    int EllipsisMs,
    int ParagraphEndMs,
    int ChapterEndMs)
{
    public static TtsPauseProfile StandardDefault { get; } = new(
        CommaMs: 200,
        SemicolonMs: 300,
        ColonMs: 300,
        PeriodMs: 400,
        QuestionMs: 500,
        ExclamationMs: 500,
        EllipsisMs: 700,
        ParagraphEndMs: 650,
        ChapterEndMs: 1800);

    public int GetDurationMs(TtsPauseType type, TtsPauseMode mode = TtsPauseMode.Standard)
    {
        var raw = type switch
        {
            TtsPauseType.Comma => CommaMs,
            TtsPauseType.Semicolon => SemicolonMs,
            TtsPauseType.Colon => ColonMs,
            TtsPauseType.Period => PeriodMs,
            TtsPauseType.Question => QuestionMs,
            TtsPauseType.Exclamation => ExclamationMs,
            TtsPauseType.Ellipsis => EllipsisMs,
            TtsPauseType.ParagraphEnd => ParagraphEndMs,
            TtsPauseType.ChapterEnd => ChapterEndMs,
            _ => 0,
        };
        if (raw <= 0) return 0;

        var scale = mode switch
        {
            TtsPauseMode.Compact => 0.7,
            TtsPauseMode.Relaxed => 1.35,
            _ => 1.0,
        };
        return (int)Math.Round(raw * scale);
    }
}

/// <summary>
/// Per-engine intrinsic pause configuration used to avoid double-pausing when
/// inserting SSML &lt;break&gt; tags or appending trailing audio silence.
/// </summary>
public sealed class TtsEnginePausePolicy
{
    public static TtsEnginePausePolicy None { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>
    /// Policy for engines that naturally pause on punctuation inside a single
    /// request (used to subtract intrinsic intra-segment pauses when generating SSML).
    /// </summary>
    public static TtsEnginePausePolicy NaturalPunctuation { get; } = new(
        commaIntraMs: 150,
        semicolonIntraMs: 220,
        colonIntraMs: 220,
        periodIntraMs: 300,
        questionIntraMs: 350,
        exclamationIntraMs: 350,
        ellipsisIntraMs: 450,
        paragraphIntraMs: 350,
        trailingIntrinsicMs: 300);

    private readonly int[] _intraMs;
    private readonly int _trailingIntrinsicMs;

    public TtsEnginePausePolicy(
        int commaIntraMs,
        int semicolonIntraMs,
        int colonIntraMs,
        int periodIntraMs,
        int questionIntraMs,
        int exclamationIntraMs,
        int ellipsisIntraMs,
        int paragraphIntraMs,
        int trailingIntrinsicMs)
    {
        _intraMs =
        [
            0,
            Math.Max(0, commaIntraMs),
            Math.Max(0, semicolonIntraMs),
            Math.Max(0, colonIntraMs),
            Math.Max(0, periodIntraMs),
            Math.Max(0, questionIntraMs),
            Math.Max(0, exclamationIntraMs),
            Math.Max(0, ellipsisIntraMs),
            Math.Max(0, paragraphIntraMs),
            Math.Max(0, paragraphIntraMs),
        ];
        _trailingIntrinsicMs = Math.Max(0, trailingIntrinsicMs);
    }

    public int GetIntrinsicIntraSegmentPauseMs(TtsPauseType type)
    {
        var index = (int)type;
        return index >= 0 && index < _intraMs.Length ? _intraMs[index] : 0;
    }

    public int GetIntrinsicTrailingPauseMs(TtsPauseType type)
        => type == TtsPauseType.None ? 0 : _trailingIntrinsicMs;
}

public sealed record TtsPauseEvent(int Position, TtsPauseType Type, int DurationMs);

/// <summary>
/// Language-aware punctuation pause analyzer and trailing-pause calculator.
/// </summary>
public static class TtsPauseCalculator
{
    private static readonly object RegistryGate = new();
    private static readonly Dictionary<string, TtsPauseProfile> LanguageProfiles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, TtsEnginePausePolicy> EnginePolicies = new(StringComparer.OrdinalIgnoreCase);

    // Abbreviations where a trailing period must not terminate a sentence.
    private static readonly HashSet<string> AlwaysNonTerminalAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "mx", "dr", "prof", "sr", "jr", "st", "rev", "fr", "br",
        "gen", "col", "maj", "capt", "lt", "sgt", "cpl", "pvt", "adm", "gov", "sen",
        "rep", "pres", "hon", "msgr", "mme", "mlle", "herr", "frau", "hr", "frl",
        "sra", "srta", "dott", "ing", "vs", "v", "cf", "fig", "figs", "eq", "eqs",
        "vol", "vols", "ch", "chs", "sec", "pp", "ed", "eds", "trans", "approx",
        "est", "inc", "ltd", "co", "corp", "dept", "ave", "blvd", "rd", "ln", "ct",
        "pl", "mt", "ft", "jan", "feb", "mar", "apr", "aug", "sep", "sept", "oct",
        "nov", "dec", "mon", "tue", "tues", "wed", "thu", "thur", "thurs", "fri",
        "sat", "sun", "tel", "ext", "al", "eg", "ie", "nb", "ps", "ca", "fl"
    };

    private static readonly HashSet<string> LowercaseFollowAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "etc", "no", "nos", "p", "op", "cit", "viz", "sc"
    };

    public static void RegisterLanguageProfile(string languageCode, TtsPauseProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var normalized = TtsLanguageDetector.NormalizeTag(languageCode);
        if (normalized.Length == 0)
            throw new ArgumentException("Invalid language code.", nameof(languageCode));
        lock (RegistryGate) LanguageProfiles[normalized] = profile;
    }

    public static void RegisterEnginePolicy(string engineId, TtsEnginePausePolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineId);
        ArgumentNullException.ThrowIfNull(policy);
        lock (RegistryGate) EnginePolicies[engineId.Trim()] = policy;
    }

    public static TtsPauseProfile GetProfile(string? language)
    {
        var normalized = TtsLanguageDetector.NormalizeTag(language);
        if (normalized.Length == 0) return TtsPauseProfile.StandardDefault;

        lock (RegistryGate)
        {
            if (LanguageProfiles.TryGetValue(normalized, out var exact))
                return exact;
            var primary = TtsLanguageDetector.GetPrimarySubtag(normalized);
            if (primary.Length > 0 && LanguageProfiles.TryGetValue(primary, out var primaryProfile))
                return primaryProfile;
        }
        return TtsPauseProfile.StandardDefault;
    }

    public static TtsEnginePausePolicy GetEnginePolicy(string? engineId)
    {
        if (string.IsNullOrWhiteSpace(engineId)) return TtsEnginePausePolicy.None;
        lock (RegistryGate)
        {
            return EnginePolicies.TryGetValue(engineId.Trim(), out var policy)
                ? policy
                : TtsEnginePausePolicy.None;
        }
    }

    /// <summary>
    /// Analyzes intra-text and optional trailing boundary pauses while handling
    /// consecutive punctuation coalescing, quotes/brackets, abbreviations,
    /// decimals/numbers/times, ellipses, EPUB paragraph boundaries, and RTL BiDi controls.
    /// </summary>
    public static IReadOnlyList<TtsPauseEvent> AnalyzePauses(
        string? text,
        string? language,
        TtsBoundaryKind trailingBoundary = TtsBoundaryKind.None,
        TtsPauseMode mode = TtsPauseMode.Standard,
        string? engineId = null,
        IReadOnlyList<int>? paragraphEndOffsets = null)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var profile = GetProfile(language);
        var policy = GetEnginePolicy(engineId);
        var effectiveLanguage = TtsLanguageDetector.NormalizeTag(language);
        var sortedBoundaries = NormalizeOffsets(paragraphEndOffsets, text.Length);

        var events = new List<TtsPauseEvent>();
        var boundaryCursor = 0;
        var lastContentAfterPause = false;
        var index = 0;

        void EmitOrUpgradeBoundary(int position, TtsPauseType boundaryType)
        {
            var duration = AdjustForTrailing(profile.GetDurationMs(boundaryType, mode), boundaryType, policy);
            if (events.Count > 0 && !lastContentAfterPause)
            {
                var last = events[^1];
                if (GetPriority(boundaryType) >= GetPriority(last.Type))
                    events[^1] = new TtsPauseEvent(position, boundaryType, duration);
                return;
            }
            if (events.Count == 0 && !lastContentAfterPause)
                return;
            events.Add(new TtsPauseEvent(position, boundaryType, duration));
            lastContentAfterPause = false;
        }

        while (index < text.Length)
        {
            while (boundaryCursor < sortedBoundaries.Length && sortedBoundaries[boundaryCursor] == index)
            {
                EmitOrUpgradeBoundary(index, TtsPauseType.ParagraphEnd);
                boundaryCursor++;
            }

            var ch = text[index];
            if (TtsPunctuationMapper.IsBiDiControl(ch))
            {
                index++;
                continue;
            }

            if (ch is '\r' or '\n')
            {
                while (index < text.Length && (text[index] is '\r' or '\n' || TtsPunctuationMapper.IsHorizontalWhitespace(text[index]) || TtsPunctuationMapper.IsBiDiControl(text[index])))
                {
                    index++;
                    while (boundaryCursor < sortedBoundaries.Length && sortedBoundaries[boundaryCursor] <= index)
                        boundaryCursor++;
                }
                EmitOrUpgradeBoundary(index, TtsPauseType.ParagraphEnd);
                continue;
            }

            if (TtsPunctuationMapper.IsHorizontalWhitespace(ch)
                || TtsPunctuationMapper.IsOpeningOnlyMark(ch)
                || TtsPunctuationMapper.IsDashOrHyphenOrApostrophe(ch))
            {
                index++;
                continue;
            }

            if (TtsPunctuationMapper.IsQuoteOrBracket(ch))
            {
                index++;
                continue;
            }

            if (TtsPunctuationMapper.TryMatchPunctuation(text, index, effectiveLanguage, out var matchedType, out var consumed))
            {
                if (IsIgnoredNonPauseToken(text, index, matchedType, consumed))
                {
                    lastContentAfterPause = true;
                    index += consumed;
                    continue;
                }

                // Coalesce consecutive punctuation (e.g. ?! / !!! / ……) and move
                // the pause anchor past immediately following closing quotes/brackets.
                var bestType = matchedType;
                var clusterEnd = index + consumed;
                while (clusterEnd < text.Length)
                {
                    var next = text[clusterEnd];
                    if (TtsPunctuationMapper.IsBiDiControl(next))
                    {
                        clusterEnd++;
                        continue;
                    }

                    if (TtsPunctuationMapper.TryMatchPunctuation(text, clusterEnd, effectiveLanguage, out var nextType, out var nextConsumed)
                        && !IsIgnoredNonPauseToken(text, clusterEnd, nextType, nextConsumed))
                    {
                        if (GetPriority(nextType) > GetPriority(bestType))
                            bestType = nextType;
                        clusterEnd += nextConsumed;
                        continue;
                    }

                    if (TtsPunctuationMapper.IsClosingQuoteOrBracket(next))
                    {
                        clusterEnd++;
                        continue;
                    }

                    // French guillemet closing after space: "Bonjour ! »"
                    if (TtsPunctuationMapper.IsHorizontalWhitespace(next)
                        && TryFindTrailingGuillemet(text, clusterEnd, out var guillemetEnd))
                    {
                        clusterEnd = guillemetEnd;
                        continue;
                    }

                    break;
                }

                while (boundaryCursor < sortedBoundaries.Length && sortedBoundaries[boundaryCursor] < clusterEnd)
                    boundaryCursor++;

                var duration = profile.GetDurationMs(bestType, mode);
                events.Add(new TtsPauseEvent(clusterEnd, bestType, duration));
                lastContentAfterPause = false;
                index = clusterEnd;
                continue;
            }

            lastContentAfterPause = true;
            index++;
        }

        while (boundaryCursor < sortedBoundaries.Length && sortedBoundaries[boundaryCursor] <= text.Length)
        {
            if (sortedBoundaries[boundaryCursor] == text.Length)
                EmitOrUpgradeBoundary(text.Length, TtsPauseType.ParagraphEnd);
            boundaryCursor++;
        }

        if (trailingBoundary != TtsBoundaryKind.None)
        {
            var finalType = trailingBoundary == TtsBoundaryKind.ChapterEnd
                ? TtsPauseType.ChapterEnd
                : TtsPauseType.ParagraphEnd;
            var duration = AdjustForTrailing(profile.GetDurationMs(finalType, mode), finalType, policy);
            if (events.Count > 0 && !lastContentAfterPause)
            {
                var last = events[^1];
                if (GetPriority(finalType) >= GetPriority(last.Type))
                    events[^1] = new TtsPauseEvent(text.Length, finalType, duration);
            }
            else if (lastContentAfterPause || !string.IsNullOrWhiteSpace(text))
            {
                events.Add(new TtsPauseEvent(text.Length, finalType, duration));
            }
        }

        return events;
    }

    /// <summary>
    /// Calculates the trailing pause duration for one spoken segment.
    /// ChapterEnd &gt; ParagraphEnd &gt; sentence/clause punctuation; never double-stacks.
    /// </summary>
    public static int CalculateTrailingPauseMs(
        string? segmentText,
        string? language,
        TtsBoundaryKind trailingBoundary = TtsBoundaryKind.None,
        TtsPauseMode mode = TtsPauseMode.Standard,
        string? engineId = null,
        double playbackSpeed = 1.0)
        => CalculateTrailingPauseMs(
            segmentText,
            language,
            trailingBoundary,
            mode,
            GetEnginePolicy(engineId),
            playbackSpeed);

    public static int CalculateTrailingPauseMs(
        string? segmentText,
        string? language,
        TtsBoundaryKind trailingBoundary,
        TtsPauseMode mode,
        TtsEnginePausePolicy? enginePolicy,
        double playbackSpeed = 1.0)
    {
        var profile = GetProfile(language);
        var policy = enginePolicy ?? TtsEnginePausePolicy.None;

        TtsPauseType pauseType;
        if (trailingBoundary == TtsBoundaryKind.ChapterEnd)
        {
            pauseType = TtsPauseType.ChapterEnd;
        }
        else if (trailingBoundary == TtsBoundaryKind.ParagraphEnd)
        {
            pauseType = TtsPauseType.ParagraphEnd;
        }
        else if (string.IsNullOrWhiteSpace(segmentText))
        {
            return 0;
        }
        else if (EndsWithExplicitNewlineParagraph(segmentText))
        {
            pauseType = TtsPauseType.ParagraphEnd;
        }
        else
        {
            pauseType = DetectTrailingPunctuationType(segmentText, language);
            if (pauseType == TtsPauseType.None) return 0;
        }

        var raw = profile.GetDurationMs(pauseType, mode);
        var adjusted = AdjustForTrailing(raw, pauseType, policy);
        return ScaleForSpeed(adjusted, playbackSpeed);
    }

    public static TimeSpan CalculateTrailingPause(
        string? segmentText,
        string? language,
        TtsBoundaryKind trailingBoundary = TtsBoundaryKind.None,
        TtsPauseMode mode = TtsPauseMode.Standard,
        string? engineId = null,
        double playbackSpeed = 1.0)
        => TimeSpan.FromMilliseconds(CalculateTrailingPauseMs(
            segmentText, language, trailingBoundary, mode, engineId, playbackSpeed));

    public static TimeSpan CalculateTrailingPause(
        string? segmentText,
        string? language,
        TtsBoundaryKind trailingBoundary,
        TtsPauseMode mode,
        TtsEnginePausePolicy? enginePolicy,
        double playbackSpeed = 1.0)
        => TimeSpan.FromMilliseconds(CalculateTrailingPauseMs(
            segmentText, language, trailingBoundary, mode, enginePolicy, playbackSpeed));

    public static TtsPauseType DetectTrailingPunctuationType(string segmentText, string? language)
    {
        if (string.IsNullOrEmpty(segmentText)) return TtsPauseType.None;
        var effectiveLanguage = TtsLanguageDetector.NormalizeTag(language);

        // Scan trailing cluster while skipping whitespace, BiDi controls, and closing quotes/brackets.
        var cursor = segmentText.Length - 1;
        while (cursor >= 0)
        {
            var ch = segmentText[cursor];
            if (char.IsWhiteSpace(ch)
                || TtsPunctuationMapper.IsBiDiControl(ch)
                || TtsPunctuationMapper.IsClosingQuoteOrBracket(ch))
            {
                cursor--;
                continue;
            }
            break;
        }

        if (cursor < 0) return TtsPauseType.None;

        var best = TtsPauseType.None;
        while (cursor >= 0)
        {
            var ch = segmentText[cursor];
            if (TtsPunctuationMapper.IsBiDiControl(ch))
            {
                cursor--;
                continue;
            }

            if (ch == '.')
            {
                var dotStart = cursor;
                while (dotStart > 0 && segmentText[dotStart - 1] == '.') dotStart--;
                var dotLen = cursor - dotStart + 1;
                if (dotLen >= 3)
                {
                    if (GetPriority(TtsPauseType.Ellipsis) > GetPriority(best))
                        best = TtsPauseType.Ellipsis;
                    cursor = dotStart - 1;
                    continue;
                }

                // Check spaced ellipsis ". . ."
                if (TryFindSpacedEllipsisStart(segmentText, cursor, out var spacedStart))
                {
                    if (GetPriority(TtsPauseType.Ellipsis) > GetPriority(best))
                        best = TtsPauseType.Ellipsis;
                    cursor = spacedStart - 1;
                    continue;
                }

                if (!IsIgnoredNonPauseToken(segmentText, cursor, TtsPauseType.Period, 1))
                {
                    if (GetPriority(TtsPauseType.Period) > GetPriority(best))
                        best = TtsPauseType.Period;
                    cursor--;
                    continue;
                }
                break;
            }

            if (TtsPunctuationMapper.GetRule(effectiveLanguage).EllipsisChars.Contains(ch))
            {
                if (GetPriority(TtsPauseType.Ellipsis) > GetPriority(best))
                    best = TtsPauseType.Ellipsis;
                cursor--;
                continue;
            }

            var type = TtsPunctuationMapper.GetRule(effectiveLanguage).ClassifySingleChar(ch);
            if (type == TtsPauseType.None || IsIgnoredNonPauseToken(segmentText, cursor, type, 1))
                break;

            if (GetPriority(type) > GetPriority(best))
                best = type;
            cursor--;
        }

        return best;
    }

    /// <summary>
    /// Returns true if <paramref name="dotIndex"/> is an abbreviation period
    /// (for example <c>Mr.</c>, <c>Dr.</c>, <c>e.g.</c>, <c>U.S.A.</c>, <c>J. K.</c>)
    /// rather than a sentence-ending period.
    /// </summary>
    public static bool IsAbbreviationDot(string text, int dotIndex)
    {
        if (string.IsNullOrEmpty(text) || dotIndex < 0 || dotIndex >= text.Length || text[dotIndex] != '.')
            return false;

        // Multi-dot internal period like e.g. / i.e. / U.S.A. / Ph.D. / a.m.
        if (IsInsideMultiDotAbbreviation(text, dotIndex))
            return true;

        var wordEnd = dotIndex;
        var wordStart = wordEnd;
        while (wordStart > 0 && IsAsciiLetter(text[wordStart - 1]))
            wordStart--;

        var length = wordEnd - wordStart;
        if (length == 0) return false;

        // Single uppercase letter initial, e.g. "J. K. Rowling" or "J. Smith".
        if (length == 1 && char.IsUpper(text[wordStart]))
        {
            var before = PreviousSignificantChar(text, wordStart);
            if (before is '\0' or ' ' or '\t' or '\n' or '\r' || TtsPunctuationMapper.IsOpeningQuoteOrBracket(before))
            {
                if (TryGetNextWordStart(text, dotIndex + 1, out var nextWordIdx)
                    && char.IsUpper(text[nextWordIdx]))
                {
                    if (text[wordStart] != 'I'
                        || (nextWordIdx + 1 < text.Length && text[nextWordIdx + 1] == '.'))
                    {
                        return true;
                    }
                }
            }
        }

        var token = text.Substring(wordStart, length);
        if (AlwaysNonTerminalAbbreviations.Contains(token))
        {
            // Keep abbreviation non-terminal if something follows on the same line,
            // or even at segment end if followed by space + letter/digit/quote.
            return HasContinuationAfterDot(text, dotIndex);
        }

        if (LowercaseFollowAbbreviations.Contains(token))
        {
            if (TryGetNextWordStart(text, dotIndex + 1, out var nextIdx))
            {
                var nextCh = text[nextIdx];
                if (char.IsLower(nextCh) || char.IsDigit(nextCh) || nextCh is ',' or ';')
                    return true;
            }
        }

        return false;
    }

    internal static bool IsSentenceBoundaryDot(string text, int dotIndex)
    {
        if (dotIndex < 0 || dotIndex >= text.Length || text[dotIndex] != '.')
            return false;
        if (IsIgnoredNonPauseToken(text, dotIndex, TtsPauseType.Period, 1))
            return false;
        return true;
    }

    private static bool IsIgnoredNonPauseToken(string text, int index, TtsPauseType type, int consumed)
    {
        if (type == TtsPauseType.Ellipsis) return false;

        var prev = PreviousSignificantChar(text, index);
        var next = NextSignificantChar(text, index + consumed - 1);

        if (type == TtsPauseType.Comma && text[index] == ',')
        {
            // Thousands separator in numbers like 1,000 or 12,345.67
            if (char.IsDigit(prev) && char.IsDigit(next))
                return true;
        }

        if (type == TtsPauseType.Colon && text[index] == ':')
        {
            // Clock / ratio / verse numbers (12:30, 3:16) and URL schemes (https://)
            if (char.IsDigit(prev) && char.IsDigit(next))
                return true;
            if (IsAsciiLetter(prev) && index + 2 < text.Length && text[index + 1] == '/' && text[index + 2] == '/')
                return true;
        }

        if (type == TtsPauseType.Period && text[index] == '.')
        {
            // Decimal points (3.14 or .5)
            if ((char.IsDigit(prev) && char.IsDigit(next))
                || (char.IsDigit(next) && (prev == '\0' || char.IsWhiteSpace(prev) || TtsPunctuationMapper.IsOpeningQuoteOrBracket(prev))))
            {
                return true;
            }

            // Domain names / identifiers / file extensions (example.com, a.b)
            if (IsAsciiLetter(prev) && IsAsciiLetter(next))
                return true;

            if (IsAbbreviationDot(text, index))
                return true;
        }

        return false;
    }

    private static bool IsInsideMultiDotAbbreviation(string text, int dotIndex)
    {
        // Scan backwards & forwards across [A-Za-z.] sequences.
        var start = dotIndex;
        while (start > 0 && (IsAsciiLetter(text[start - 1]) || text[start - 1] == '.'))
            start--;
        var end = dotIndex + 1;
        while (end < text.Length && (IsAsciiLetter(text[end]) || text[end] == '.'))
            end++;

        var dotCount = 0;
        var letterRun = 0;
        var maxLetterRun = 0;
        for (var i = start; i < end; i++)
        {
            if (text[i] == '.')
            {
                dotCount++;
                letterRun = 0;
            }
            else
            {
                letterRun++;
                if (letterRun > maxLetterRun) maxLetterRun = letterRun;
            }
        }

        // e.g., i.e., U.S., U.S.A., a.m., p.m., Ph.D., etc.
        return dotCount >= 2 && maxLetterRun <= 2;
    }

    private static bool HasContinuationAfterDot(string text, int dotIndex)
    {
        for (var i = dotIndex + 1; i < text.Length; i++)
        {
            var ch = text[i];
            if (TtsPunctuationMapper.IsBiDiControl(ch) || TtsPunctuationMapper.IsHorizontalWhitespace(ch))
                continue;
            if (ch is '\r' or '\n') return false;
            return true;
        }
        return false;
    }

    private static bool TryGetNextWordStart(string text, int start, out int wordIndex)
    {
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (TtsPunctuationMapper.IsBiDiControl(ch) || TtsPunctuationMapper.IsHorizontalWhitespace(ch))
                continue;
            if (ch is '\r' or '\n') break;
            wordIndex = i;
            return true;
        }
        wordIndex = -1;
        return false;
    }

    private static bool TryFindTrailingGuillemet(string text, int whitespaceStart, out int afterGuillemet)
    {
        var i = whitespaceStart;
        while (i < text.Length && (TtsPunctuationMapper.IsHorizontalWhitespace(text[i]) || TtsPunctuationMapper.IsBiDiControl(text[i])))
            i++;
        if (i < text.Length && text[i] is '»' or '›')
        {
            afterGuillemet = i + 1;
            return true;
        }
        afterGuillemet = whitespaceStart;
        return false;
    }

    private static bool TryFindSpacedEllipsisStart(string text, int lastDotIndex, out int startIndex)
    {
        startIndex = lastDotIndex;
        var cursor = lastDotIndex;
        var dots = 1;
        while (cursor >= 2 && text[cursor - 1] == ' ' && text[cursor - 2] == '.')
        {
            dots++;
            cursor -= 2;
        }
        if (dots >= 3)
        {
            startIndex = cursor;
            return true;
        }
        return false;
    }

    private static bool EndsWithExplicitNewlineParagraph(string text)
    {
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (ch is '\r' or '\n') return true;
            if (!TtsPunctuationMapper.IsHorizontalWhitespace(ch) && !TtsPunctuationMapper.IsBiDiControl(ch))
                return false;
        }
        return false;
    }

    private static int AdjustForTrailing(int targetMs, TtsPauseType type, TtsEnginePausePolicy policy)
    {
        if (targetMs <= 0) return 0;
        return Math.Max(0, targetMs - policy.GetIntrinsicTrailingPauseMs(type));
    }

    private static int ScaleForSpeed(int durationMs, double playbackSpeed)
    {
        if (durationMs <= 0) return 0;
        var speed = double.IsFinite(playbackSpeed) ? Math.Clamp(playbackSpeed, 0.5, 2.0) : 1.0;
        if (Math.Abs(speed - 1.0) < 0.001) return durationMs;
        var scale = Math.Clamp(1.0 / speed, 0.5, 1.25);
        return (int)Math.Round(durationMs * scale);
    }

    private static int GetPriority(TtsPauseType type) => type switch
    {
        TtsPauseType.ChapterEnd => 100,
        TtsPauseType.ParagraphEnd => 90,
        TtsPauseType.Ellipsis => 80,
        TtsPauseType.Question => 70,
        TtsPauseType.Exclamation => 70,
        TtsPauseType.Period => 60,
        TtsPauseType.Semicolon => 40,
        TtsPauseType.Colon => 40,
        TtsPauseType.Comma => 20,
        _ => 0,
    };

    private static char PreviousSignificantChar(string text, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (!TtsPunctuationMapper.IsBiDiControl(text[i]))
                return text[i];
        }
        return '\0';
    }

    private static char NextSignificantChar(string text, int index)
    {
        for (var i = index + 1; i < text.Length; i++)
        {
            if (!TtsPunctuationMapper.IsBiDiControl(text[i]))
                return text[i];
        }
        return '\0';
    }

    private static bool IsAsciiLetter(char ch)
        => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static int[] NormalizeOffsets(IReadOnlyList<int>? offsets, int textLength)
    {
        if (offsets is null || offsets.Count == 0) return [];
        return offsets
            .Where(o => o > 0 && o <= textLength)
            .Distinct()
            .OrderBy(o => o)
            .ToArray();
    }
}
