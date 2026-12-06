namespace Libzora.Core;

public enum TtsPauseType
{
    None = 0,
    Comma = 1,
    Semicolon = 2,
    Colon = 3,
    Period = 4,
    Question = 5,
    Exclamation = 6,
    Ellipsis = 7,
    ParagraphEnd = 8,
    ChapterEnd = 9,
}

public enum TtsPauseMode
{
    Compact = 0,
    Standard = 1,
    Relaxed = 2,
}

public enum TtsBoundaryKind
{
    None = 0,
    ParagraphEnd = 1,
    ChapterEnd = 2,
}

/// <summary>
/// Language-specific punctuation inventory used to classify pause types without
/// hardcoding rules to a single language.
/// </summary>
public sealed class TtsLanguagePunctuationRule
{
    public TtsLanguagePunctuationRule(
        IEnumerable<char> commas,
        IEnumerable<char> semicolons,
        IEnumerable<char> colons,
        IEnumerable<char> periods,
        IEnumerable<char> questions,
        IEnumerable<char> exclamations,
        IEnumerable<char>? ellipsisChars = null,
        IEnumerable<char>? openingOnlyMarks = null)
    {
        Commas = [.. commas];
        Semicolons = [.. semicolons];
        Colons = [.. colons];
        Periods = [.. periods];
        Questions = [.. questions];
        Exclamations = [.. exclamations];
        EllipsisChars = ellipsisChars is null ? ['…', '⋯'] : [.. ellipsisChars];
        OpeningOnlyMarks = openingOnlyMarks is null ? ['¿', '¡'] : [.. openingOnlyMarks];
    }

    public HashSet<char> Commas { get; }
    public HashSet<char> Semicolons { get; }
    public HashSet<char> Colons { get; }
    public HashSet<char> Periods { get; }
    public HashSet<char> Questions { get; }
    public HashSet<char> Exclamations { get; }
    public HashSet<char> EllipsisChars { get; }
    public HashSet<char> OpeningOnlyMarks { get; }

    public TtsPauseType ClassifySingleChar(char ch)
    {
        if (OpeningOnlyMarks.Contains(ch)) return TtsPauseType.None;
        if (EllipsisChars.Contains(ch)) return TtsPauseType.Ellipsis;
        if (Questions.Contains(ch)) return TtsPauseType.Question;
        if (Exclamations.Contains(ch)) return TtsPauseType.Exclamation;
        if (Periods.Contains(ch)) return TtsPauseType.Period;
        if (Semicolons.Contains(ch)) return TtsPauseType.Semicolon;
        if (Colons.Contains(ch)) return TtsPauseType.Colon;
        if (Commas.Contains(ch)) return TtsPauseType.Comma;
        return TtsPauseType.None;
    }

    public bool IsSentenceEnding(TtsPauseType type)
        => type is TtsPauseType.Period
            or TtsPauseType.Question
            or TtsPauseType.Exclamation
            or TtsPauseType.Ellipsis;
}

/// <summary>
/// Extensible registry mapping BCP-47 languages to their pause punctuation marks,
/// including fullwidth/halfwidth variants, quotes/brackets, dashes, and RTL BiDi controls.
/// </summary>
public static class TtsPunctuationMapper
{
    private static readonly object RegistryGate = new();
    private static readonly Dictionary<string, TtsLanguagePunctuationRule> Rules = CreateDefaultRules();

    public static TtsLanguagePunctuationRule UniversalRule { get; } = new(
        commas: [',', '，', '、', '､', '،'],
        semicolons: [';', '；', '؛'],
        colons: [':', '：'],
        periods: ['.', '。', '｡', '۔', '।', '॥'],
        questions: ['?', '？', '؟'],
        exclamations: ['!', '！'],
        ellipsisChars: ['…', '⋯'],
        openingOnlyMarks: ['¿', '¡']);

    private static Dictionary<string, TtsLanguagePunctuationRule> CreateDefaultRules()
    {
        var map = new Dictionary<string, TtsLanguagePunctuationRule>(StringComparer.OrdinalIgnoreCase)
        {
            ["zh"] = new(
                commas: ['，', '、', ',', '､'],
                semicolons: ['；', ';'],
                colons: ['：', ':'],
                periods: ['。', '.', '｡'],
                questions: ['？', '?'],
                exclamations: ['！', '!']),
            ["en"] = new(
                commas: [',', '，'],
                semicolons: [';', '；'],
                colons: [':', '：'],
                periods: ['.', '。'],
                questions: ['?', '？'],
                exclamations: ['!', '！']),
            ["ja"] = new(
                commas: ['、', '，', ',', '､'],
                semicolons: ['；', ';'],
                colons: ['：', ':'],
                periods: ['。', '｡', '.'],
                questions: ['？', '?'],
                exclamations: ['！', '!'],
                ellipsisChars: ['…', '⋯']),
            ["ko"] = new(
                commas: [',', '，', '、'],
                semicolons: [';', '；'],
                colons: [':', '：'],
                periods: ['.', '。'],
                questions: ['?', '？'],
                exclamations: ['!', '！']),
            ["fr"] = new(
                commas: [',', '，'],
                semicolons: [';', '；'],
                colons: [':', '：'],
                periods: ['.', '。'],
                questions: ['?', '？'],
                exclamations: ['!', '！']),
            ["de"] = new(
                commas: [',', '，'],
                semicolons: [';', '；'],
                colons: [':', '：'],
                periods: ['.', '。'],
                questions: ['?', '？'],
                exclamations: ['!', '！']),
            ["es"] = new(
                commas: [',', '，'],
                semicolons: [';', '；'],
                colons: [':', '：'],
                periods: ['.', '。'],
                questions: ['?', '？'],
                exclamations: ['!', '！'],
                openingOnlyMarks: ['¿', '¡']),
            ["ar"] = new(
                commas: ['،', ',', '，'],
                semicolons: ['؛', ';', '；'],
                colons: [':', '：'],
                periods: ['۔', '.', '。'],
                questions: ['؟', '?', '？'],
                exclamations: ['!', '！']),
            ["hi"] = new(
                commas: [',', '，'],
                semicolons: [';', '；'],
                colons: [':', '：'],
                periods: ['।', '॥', '.', '。'],
                questions: ['?', '？'],
                exclamations: ['!', '！']),
        };
        return map;
    }

    public static void RegisterLanguage(string languageCode, TtsLanguagePunctuationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var normalized = TtsLanguageDetector.NormalizeTag(languageCode);
        if (normalized.Length == 0)
            throw new ArgumentException("Invalid language code.", nameof(languageCode));

        lock (RegistryGate)
        {
            Rules[normalized] = rule;
        }
    }

    public static TtsLanguagePunctuationRule GetRule(string? language)
    {
        var normalized = TtsLanguageDetector.NormalizeTag(language);
        if (normalized.Length == 0) return UniversalRule;

        lock (RegistryGate)
        {
            if (Rules.TryGetValue(normalized, out var exact))
                return exact;
            var primary = TtsLanguageDetector.GetPrimarySubtag(normalized);
            if (primary.Length > 0 && Rules.TryGetValue(primary, out var primaryRule))
                return primaryRule;
        }
        return UniversalRule;
    }

    /// <summary>
    /// Matches a punctuation token at <paramref name="index"/> (including multi-character
    /// ellipses such as <c>...</c>, <c>……</c>, <c>. . .</c>) for <paramref name="language"/>.
    /// </summary>
    public static bool TryMatchPunctuation(
        string text,
        int index,
        string? language,
        out TtsPauseType pauseType,
        out int consumedLength)
    {
        pauseType = TtsPauseType.None;
        consumedLength = 0;
        if (string.IsNullOrEmpty(text) || index < 0 || index >= text.Length)
            return false;

        var rule = GetRule(language);
        var ch = text[index];

        if (rule.OpeningOnlyMarks.Contains(ch) || IsQuoteOrBracket(ch) || IsDashOrHyphenOrApostrophe(ch))
            return false;

        if (rule.EllipsisChars.Contains(ch))
        {
            var end = index + 1;
            while (end < text.Length && (rule.EllipsisChars.Contains(text[end]) || IsBiDiControl(text[end])))
                end++;
            pauseType = TtsPauseType.Ellipsis;
            consumedLength = end - index;
            return true;
        }

        if (ch == '.')
        {
            // Match ASCII ellipsis "..." (3+ dots) or spaced ellipsis ". . ."
            if (index + 2 < text.Length && text[index + 1] == '.' && text[index + 2] == '.')
            {
                var end = index + 3;
                while (end < text.Length && text[end] == '.') end++;
                pauseType = TtsPauseType.Ellipsis;
                consumedLength = end - index;
                return true;
            }

            if (TryMatchSpacedEllipsis(text, index, out var spacedEnd))
            {
                pauseType = TtsPauseType.Ellipsis;
                consumedLength = spacedEnd - index;
                return true;
            }
        }

        pauseType = rule.ClassifySingleChar(ch);
        if (pauseType == TtsPauseType.None) return false;
        consumedLength = 1;
        return true;
    }

    public static bool IsQuoteOrBracket(char ch)
        => IsOpeningQuoteOrBracket(ch) || IsClosingQuoteOrBracket(ch);

    public static bool IsOpeningQuoteOrBracket(char ch)
        => ch is '“' or '‘' or '「' or '『' or '《' or '（' or '('
            or '[' or '{' or '〈' or '〔' or '【' or '［' or '｛'
            or '"' or '\'' or '＂' or '＇' or '«' or '‹' or '„' or '‚';

    public static bool IsClosingQuoteOrBracket(char ch)
        => ch is '”' or '’' or '」' or '』' or '》' or '）' or ')'
            or ']' or '}' or '〉' or '〕' or '】' or '］' or '｝'
            or '"' or '\'' or '＂' or '＇' or '»' or '›';

    public static bool IsOpeningOnlyMark(char ch) => ch is '¿' or '¡';

    public static bool IsBiDiControl(char ch)
        => ch is '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069');

    public static bool IsDashOrHyphenOrApostrophe(char ch)
        => ch is '-' or '\u2010' or '\u2011' or '\u2012' or '\u2013'
            or '\u2014' or '\u2015' or '—' or '–' or '―' or '－'
            or '\'' or '’' or '＇' or 'ʼ';

    public static bool IsHorizontalWhitespace(char ch)
        => ch is ' ' or '\t' or '\u00A0' or '\u202F' or '\u2009' or '\u3000';

    private static bool TryMatchSpacedEllipsis(string text, int index, out int end)
    {
        end = index;
        var cursor = index;
        var dotCount = 0;
        while (cursor < text.Length)
        {
            if (text[cursor] != '.') break;
            dotCount++;
            cursor++;
            if (cursor >= text.Length) break;
            if (text[cursor] == ' ' && cursor + 1 < text.Length && text[cursor + 1] == '.')
            {
                cursor++;
                continue;
            }
            break;
        }
        if (dotCount >= 3)
        {
            end = cursor;
            return true;
        }
        return false;
    }
}
