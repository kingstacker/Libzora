using System.Globalization;
using System.Text;

namespace Libzora.Core;

/// <summary>
/// Builds W3C SSML documents with safe XML escaping, <c>xml:lang</c>, and
/// deduplicated &lt;break&gt; tags for TTS engines that support SSML.
/// </summary>
public static class TtsSsmlBuilder
{
    private const int MinimumBreakDeltaMs = 40;

    public static string BuildSsml(
        string text,
        string? language,
        TtsPauseMode mode = TtsPauseMode.Standard,
        TtsEnginePausePolicy? enginePolicy = null,
        TtsBoundaryKind trailingBoundary = TtsBoundaryKind.None,
        IReadOnlyList<int>? paragraphEndOffsets = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var resolvedLang = TtsLanguageDetector.NormalizeTag(language);
        if (resolvedLang.Length == 0)
        {
            resolvedLang = TtsLanguageDetector.DetectFromText(text);
            if (resolvedLang.Length == 0) resolvedLang = "zh-CN";
        }

        var policy = enginePolicy ?? TtsEnginePausePolicy.NaturalPunctuation;
        var pauses = TtsPauseCalculator.AnalyzePauses(
            text,
            resolvedLang,
            trailingBoundary,
            mode,
            paragraphEndOffsets: paragraphEndOffsets);

        var builder = new StringBuilder(text.Length + 128);
        builder.Append("<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"");
        AppendXmlEscaped(builder, resolvedLang);
        builder.Append("\">");

        var cursor = 0;
        foreach (var pause in pauses)
        {
            var pos = Math.Clamp(pause.Position, cursor, text.Length);
            if (pos > cursor)
                AppendXmlEscaped(builder, text.AsSpan(cursor, pos - cursor));

            var isAtTextEnd = pos >= text.Length;
            var intrinsic = isAtTextEnd && trailingBoundary != TtsBoundaryKind.None
                ? policy.GetIntrinsicTrailingPauseMs(pause.Type)
                : policy.GetIntrinsicIntraSegmentPauseMs(pause.Type);
            var deltaMs = pause.DurationMs - intrinsic;
            if (deltaMs >= MinimumBreakDeltaMs)
            {
                builder.Append("<break time=\"");
                builder.Append(deltaMs.ToString(CultureInfo.InvariantCulture));
                builder.Append("ms\"/>");
            }

            cursor = pos;
        }

        if (cursor < text.Length)
            AppendXmlEscaped(builder, text.AsSpan(cursor));

        builder.Append("</speak>");
        return builder.ToString();
    }

    private static void AppendXmlEscaped(StringBuilder builder, ReadOnlySpan<char> value)
    {
        foreach (var ch in value)
        {
            // Strip illegal XML 1.0 control characters while keeping tab/LF/CR.
            if (ch < 0x20 && ch is not ('\t' or '\n' or '\r'))
                continue;
            switch (ch)
            {
                case '&': builder.Append("&amp;"); break;
                case '<': builder.Append("&lt;"); break;
                case '>': builder.Append("&gt;"); break;
                case '"': builder.Append("&quot;"); break;
                case '\'': builder.Append("&apos;"); break;
                default: builder.Append(ch); break;
            }
        }
    }
}

/// <summary>
/// Adapts between SSML-capable engines and plain-text engines that receive
/// trailing silence PCM in the audio playback queue.
/// </summary>
public static class TtsEngineAdapter
{
    public static bool SupportsSsml(ITtsEngine? engine)
        => engine is ISsmlTtsEngine && engine is ITtsEngineCapabilities { SupportsSsml: true };

    public static int GetMaxCharactersPerRequest(ITtsEngine? engine, int fallback = 1000)
        => engine is ITtsEngineCapabilities caps && caps.MaxCharactersPerRequest > 0
            ? caps.MaxCharactersPerRequest
            : fallback;

    public static bool IsNetworkEngine(ITtsEngine? engine)
        => engine is ITtsEngineCapabilities caps
            ? caps.IsNetworkEngine
            : !string.Equals(engine?.Id, "local-system-tts", StringComparison.OrdinalIgnoreCase);

    public static Task<TtsResult> SynthesizeAsync(
        ITtsEngine engine,
        string text,
        TtsOptions options,
        TtsPauseMode pauseMode = TtsPauseMode.Standard,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (engine is ISsmlTtsEngine ssmlEngine
            && engine is ITtsEngineCapabilities { SupportsSsml: true } caps)
        {
            // Keep cached SSML independent of outer paragraph/chapter boundaries;
            // trailing inter-segment pauses are added at the playback queue layer.
            var ssml = TtsSsmlBuilder.BuildSsml(
                text,
                options.Language,
                pauseMode,
                caps.PausePolicy,
                TtsBoundaryKind.None);
            return ssmlEngine.SynthesizeSsmlAsync(ssml, options, cancellationToken);
        }

        return engine.SynthesizeAsync(text, options, cancellationToken);
    }

    public static TimeSpan CalculateTrailingPause(
        ITtsEngine? engine,
        string? segmentText,
        string? language,
        TtsBoundaryKind trailingBoundary,
        TtsPauseMode mode = TtsPauseMode.Standard,
        double playbackSpeed = 1.0)
    {
        var policy = engine is ITtsEngineCapabilities caps
            ? caps.PausePolicy
            : TtsPauseCalculator.GetEnginePolicy(engine?.Id);
        return TtsPauseCalculator.CalculateTrailingPause(
            segmentText, language, trailingBoundary, mode, policy, playbackSpeed);
    }
}
