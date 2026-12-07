using System.Text;

namespace Libzora.Core;

/// <summary>
/// Resolves TTS language tags following strict priority:
/// EPUB dc:language &gt; TTS voice language &gt; automatic text language detection,
/// while supporting per-paragraph / per-segment overrides for mixed-script text.
/// </summary>
public static class TtsLanguageDetector
{
    private enum ScriptFamily
    {
        Unknown,
        Chinese,
        Japanese,
        Korean,
        Arabic,
        Hindi,
        Latin,
    }

    private static readonly Dictionary<string, string> Iso639_2To1 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chi"] = "zh",
        ["zho"] = "zh",
        ["eng"] = "en",
        ["jpn"] = "ja",
        ["kor"] = "ko",
        ["fre"] = "fr",
        ["fra"] = "fr",
        ["ger"] = "de",
        ["deu"] = "de",
        ["spa"] = "es",
        ["ara"] = "ar",
        ["hin"] = "hi",
        ["ita"] = "it",
        ["por"] = "pt",
        ["rus"] = "ru",
    };

    private static readonly HashSet<string> UndeterminedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "und", "mul", "zxx", "mis"
    };

    private static readonly HashSet<string> SpanishStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "el", "la", "los", "las", "del", "al", "que", "por", "para", "con", "una", "como", "pero", "más", "sus", "ese", "esta"
    };

    private static readonly HashSet<string> FrenchStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "le", "les", "des", "du", "une", "est", "dans", "pour", "pas", "qui", "ce", "cette", "avec", "nous", "vous", "sur", "elle"
    };

    private static readonly HashSet<string> GermanStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "der", "die", "das", "und", "ist", "ein", "eine", "nicht", "mit", "zu", "den", "dem", "auf", "für", "ich", "sie", "sich", "aus"
    };

    private static readonly HashSet<string> EnglishStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "is", "are", "was", "were", "that", "this", "with", "from", "have", "they", "for", "not", "you", "his", "her"
    };

    /// <summary>
    /// Normalizes a BCP-47 / ISO-639 language tag (for example <c>zh_cn</c> → <c>zh-CN</c>,
    /// <c>jpn</c> → <c>ja</c>). Returns empty string for empty or undetermined tags.
    /// </summary>
    public static string NormalizeTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return string.Empty;

        var parts = language.Trim().Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return string.Empty;

        var primary = parts[0].ToLowerInvariant();
        if (UndeterminedTags.Contains(primary)) return string.Empty;
        if (Iso639_2To1.TryGetValue(primary, out var mapped))
            primary = mapped;
        if (primary.Length is < 2 or > 3 || !IsAsciiLetters(primary))
            return string.Empty;

        if (parts.Length == 1) return primary;

        var builder = new StringBuilder(primary);
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 4 && IsAsciiLetters(part))
            {
                builder.Append('-').Append(char.ToUpperInvariant(part[0])).Append(part[1..].ToLowerInvariant());
            }
            else if ((part.Length == 2 && IsAsciiLetters(part)) || (part.Length == 3 && IsAsciiDigits(part)))
            {
                builder.Append('-').Append(part.ToUpperInvariant());
            }
            else if (part.Length is >= 5 and <= 8 && IsAsciiAlphaNumeric(part))
            {
                builder.Append('-').Append(part.ToLowerInvariant());
            }
        }
        return builder.ToString();
    }

    public static string GetPrimarySubtag(string? language)
    {
        var normalized = NormalizeTag(language);
        if (normalized.Length == 0) return string.Empty;
        var dash = normalized.IndexOf('-');
        return dash < 0 ? normalized : normalized[..dash];
    }

    public static bool IsCjkLanguage(string? language)
        => GetPrimarySubtag(language) is "zh" or "ja" or "ko";

    public static bool IsRtlLanguage(string? language)
        => GetPrimarySubtag(language) is "ar" or "he" or "fa" or "ur";

    /// <summary>
    /// Extracts a language tag from a voice's declared culture or standard voice identifier
    /// (for example <c>zh-CN-XiaoxiaoNeural</c>, <c>ja-JP-NanamiNeural</c>).
    /// </summary>
    public static string ExtractVoiceLanguage(string? voiceCulture, string? voiceId)
    {
        var normalizedCulture = NormalizeTag(voiceCulture);
        if (normalizedCulture.Length > 0) return normalizedCulture;
        if (string.IsNullOrWhiteSpace(voiceId)) return string.Empty;

        var parts = voiceId.Trim().Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Length is 2 or 3 && IsAsciiLetters(parts[0]))
        {
            var first = Iso639_2To1.TryGetValue(parts[0], out var mapped) ? mapped : parts[0].ToLowerInvariant();
            if (first.Length == 2 && !UndeterminedTags.Contains(first))
            {
                if (parts[1].Length == 2 && IsAsciiLetters(parts[1]))
                    return $"{first}-{parts[1].ToUpperInvariant()}";
                if (parts[1].Length == 4 && IsAsciiLetters(parts[1]) && parts.Length >= 3 && parts[2].Length == 2 && IsAsciiLetters(parts[2]))
                    return $"{first}-{char.ToUpperInvariant(parts[1][0])}{parts[1][1..].ToLowerInvariant()}-{parts[2].ToUpperInvariant()}";
                if (parts.Length >= 3 && parts[2].Equals("Neural", StringComparison.OrdinalIgnoreCase))
                    return first;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Resolves the document-level language using priority:
    /// 1. EPUB <c>dc:language</c>, 2. TTS voice language, 3. text auto-detection, 4. <c>zh</c>.
    /// </summary>
    public static string ResolveDocumentLanguage(
        string? epubLanguage,
        string? voiceCulture,
        string? voiceId,
        string? sampleText)
    {
        var epub = NormalizeTag(epubLanguage);
        if (epub.Length > 0) return epub;

        var voice = ExtractVoiceLanguage(voiceCulture, voiceId);
        if (voice.Length > 0) return voice;

        var detected = DetectFromText(sampleText);
        return detected.Length > 0 ? detected : "zh";
    }

    /// <summary>
    /// Resolves the effective language for a single paragraph or segment. When the segment
    /// clearly switches script family relative to the baseline (for example English or Arabic
    /// inside a Chinese book), returns the segment's detected language; otherwise preserves the
    /// higher-priority metadata/voice baseline.
    /// </summary>
    public static string ResolveSegmentLanguage(
        string? segmentText,
        string? epubLanguage,
        string? voiceCulture,
        string? voiceId,
        string? documentText = null)
    {
        // A number-only or Han-only heading cannot distinguish Chinese from
        // Japanese. Reuse the document sample when metadata/voice is unknown,
        // rather than redetecting the book's language from this tiny segment.
        var baseline = ResolveDocumentLanguage(epubLanguage, voiceCulture, voiceId,
            string.IsNullOrWhiteSpace(documentText) ? segmentText : documentText);
        if (string.IsNullOrWhiteSpace(segmentText)) return baseline;

        var counts = CountScripts(segmentText);
        if (counts.TotalLetters == 0) return baseline;

        var baselinePrimary = GetPrimarySubtag(baseline);
        var baselineFamily = ToScriptFamily(baselinePrimary);
        var segmentFamily = ClassifyDominantScript(counts, baselineFamily);

        if (segmentFamily == ScriptFamily.Unknown || segmentFamily == baselineFamily)
        {
            if (baselineFamily == ScriptFamily.Latin)
            {
                // Keep declared metadata language (for example fr/de/es) unless
                // unmistakable language-specific punctuation appears.
                if (counts.HasSpanishMarks && baselinePrimary != "es") return "es";
                if (counts.HasGermanSharpS && baselinePrimary != "de") return "de";
            }
            return baseline;
        }

        return segmentFamily switch
        {
            ScriptFamily.Japanese => "ja",
            ScriptFamily.Korean => "ko",
            ScriptFamily.Arabic => "ar",
            ScriptFamily.Hindi => "hi",
            ScriptFamily.Chinese => "zh",
            ScriptFamily.Latin => DetectLatinLanguage(segmentText, counts),
            _ => baseline,
        };
    }

    /// <summary>
    /// Detects the dominant language of <paramref name="text"/> from Unicode script ranges
    /// and diacritic/stopword heuristics. Returns empty string if no letter characters exist.
    /// </summary>
    public static string DetectFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var counts = CountScripts(text);
        if (counts.TotalLetters == 0) return string.Empty;

        var family = ClassifyDominantScript(counts, ScriptFamily.Unknown);
        return family switch
        {
            ScriptFamily.Japanese => "ja",
            ScriptFamily.Korean => "ko",
            ScriptFamily.Arabic => "ar",
            ScriptFamily.Hindi => "hi",
            ScriptFamily.Chinese => "zh",
            ScriptFamily.Latin => DetectLatinLanguage(text, counts),
            _ => string.Empty,
        };
    }

    private readonly record struct ScriptCounts(
        int Han,
        int Kana,
        int Hangul,
        int Arabic,
        int Devanagari,
        int Latin,
        bool HasSpanishMarks,
        bool HasGermanSharpS,
        bool HasFrenchMarks,
        int SpanishDiacritics,
        int GermanUmlauts,
        int FrenchDiacritics)
    {
        public int TotalLetters => Han + Kana + Hangul + Arabic + Devanagari + Latin;
    }

    private static ScriptCounts CountScripts(string text)
    {
        int han = 0, kana = 0, hangul = 0, arabic = 0, devanagari = 0, latin = 0;
        int esDiacritics = 0, deUmlauts = 0, frDiacritics = 0;
        bool hasEsMarks = false, hasDeSharpS = false, hasFrMarks = false;
        var sampled = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            var cp = rune.Value;
            if (cp is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF) or (>= 0xFF66 and <= 0xFF9F))
            {
                kana++;
            }
            else if (cp is (>= 0xAC00 and <= 0xD7AF) or (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F))
            {
                hangul++;
            }
            else if (cp is (>= 0x0600 and <= 0x06FF) or (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF)
                     or (>= 0xFB50 and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFF))
            {
                arabic++;
            }
            else if (cp is (>= 0x0900 and <= 0x097F) or (>= 0xA8E0 and <= 0xA8FF))
            {
                devanagari++;
            }
            else if (cp is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF) or (>= 0xF900 and <= 0xFAFF)
                     or (>= 0x20000 and <= 0x323AF))
            {
                han++;
            }
            else if (cp is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= 0x00C0 and <= 0x024F)
                     && cp is not (0x00D7 or 0x00F7))
            {
                latin++;
                if (cp is 'ñ' or 'Ñ') { hasEsMarks = true; esDiacritics += 2; }
                else if (cp is 'á' or 'Á' or 'í' or 'Í' or 'ó' or 'Ó' or 'ú' or 'Ú') esDiacritics++;

                if (cp is 'ß' or 0x1E9E) { hasDeSharpS = true; deUmlauts += 2; }
                else if (cp is 'ä' or 'Ä' or 'ö' or 'Ö') deUmlauts++;
                else if (cp is 'ü' or 'Ü') { deUmlauts++; esDiacritics++; }

                if (cp is 'œ' or 'Œ' or 'ç' or 'Ç') { hasFrMarks = true; frDiacritics += 2; }
                else if (cp is 'à' or 'À' or 'â' or 'Â' or 'è' or 'È' or 'é' or 'É' or 'ê' or 'Ê'
                         or 'ë' or 'Ë' or 'î' or 'Î' or 'ï' or 'Ï' or 'ô' or 'Ô' or 'ù' or 'Ù' or 'û' or 'Û')
                {
                    frDiacritics++;
                }
            }
            else if (cp is '¿' or '¡')
            {
                hasEsMarks = true;
            }
            else if (cp is '«' or '»')
            {
                hasFrMarks = true;
            }

            if (++sampled >= 4000) break;
        }

        return new ScriptCounts(
            han, kana, hangul, arabic, devanagari, latin,
            hasEsMarks, hasDeSharpS, hasFrMarks,
            esDiacritics, deUmlauts, frDiacritics);
    }

    private static ScriptFamily ClassifyDominantScript(ScriptCounts c, ScriptFamily baselineFamily)
    {
        if (c.Kana > 0 && c.Kana + c.Han >= Math.Max(c.Hangul, Math.Max(c.Arabic, c.Devanagari)))
            return ScriptFamily.Japanese;
        if (c.Hangul > 0 && c.Hangul >= Math.Max(c.Arabic, Math.Max(c.Devanagari, c.Han)))
            return ScriptFamily.Korean;
        if (c.Arabic > 0 && c.Arabic >= Math.Max(c.Devanagari, Math.Max(c.Han, c.Latin / 2)))
            return ScriptFamily.Arabic;
        if (c.Devanagari > 0 && c.Devanagari >= Math.Max(c.Arabic, Math.Max(c.Han, c.Latin / 2)))
            return ScriptFamily.Hindi;
        if (c.Han > 0)
        {
            if (c.Latin > c.Han * 4 && c.Latin > 8) return ScriptFamily.Latin;
            return baselineFamily == ScriptFamily.Japanese ? ScriptFamily.Japanese : ScriptFamily.Chinese;
        }
        if (c.Latin > 0) return ScriptFamily.Latin;
        return ScriptFamily.Unknown;
    }

    private static string DetectLatinLanguage(string text, ScriptCounts counts)
    {
        if (counts.HasSpanishMarks) return "es";
        if (counts.HasGermanSharpS) return "de";

        var esScore = counts.SpanishDiacritics * 2;
        var frScore = (counts.HasFrenchMarks ? 6 : 0) + counts.FrenchDiacritics * 2;
        var deScore = counts.GermanUmlauts * 2;
        var enScore = 0;

        var start = -1;
        var limit = Math.Min(text.Length, 4000);
        for (var i = 0; i <= limit; i++)
        {
            var isWordChar = i < limit && char.IsLetter(text[i]);
            if (isWordChar)
            {
                if (start < 0) start = i;
                continue;
            }
            if (start < 0) continue;

            var word = text.Substring(start, i - start);
            start = -1;
            if (SpanishStopwords.Contains(word)) esScore += 3;
            if (FrenchStopwords.Contains(word)) frScore += 3;
            if (GermanStopwords.Contains(word)) deScore += 3;
            if (EnglishStopwords.Contains(word)) enScore += 3;
        }

        var bestLang = "en";
        var bestScore = enScore;
        if (esScore > bestScore && esScore >= 4) { bestScore = esScore; bestLang = "es"; }
        if (frScore > bestScore && frScore >= 4) { bestScore = frScore; bestLang = "fr"; }
        if (deScore > bestScore && deScore >= 4) { bestLang = "de"; }
        return bestLang;
    }

    private static ScriptFamily ToScriptFamily(string primarySubtag) => primarySubtag switch
    {
        "zh" => ScriptFamily.Chinese,
        "ja" => ScriptFamily.Japanese,
        "ko" => ScriptFamily.Korean,
        "ar" => ScriptFamily.Arabic,
        "hi" => ScriptFamily.Hindi,
        "" => ScriptFamily.Unknown,
        _ => ScriptFamily.Latin,
    };

    private static bool IsAsciiLetters(string value)
    {
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z'))) return false;
        }
        return value.Length > 0;
    }

    private static bool IsAsciiDigits(string value)
    {
        foreach (var ch in value)
        {
            if (ch is not (>= '0' and <= '9')) return false;
        }
        return value.Length > 0;
    }

    private static bool IsAsciiAlphaNumeric(string value)
    {
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))) return false;
        }
        return value.Length > 0;
    }
}
