using System.Globalization;
using SkiaSharp;

namespace Libzora.Layout;

public sealed partial class MicroCss
{
    // Scan only top-level tokens. A gradient or URL may contain colors that
    // must never be mistaken for the shorthand's solid fallback.
    private static SKColor? ParseSolidColor(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (value is "none" or "transparent") return SKColors.Transparent;
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length)
            {
                if (value[i] == '(') depth++;
                if (value[i] == ')') depth--;
                if (depth != 0 || !char.IsWhiteSpace(value[i])) continue;
            }
            if (i > start && ParseColorToken(value[start..i]) is { } color) return color;
            start = i + 1;
        }
        return null;
    }

    private static SKColor? ParseColorToken(string token)
    {
        if (token == "transparent") return SKColors.Transparent;
        if (token[0] == '#')
        {
            var hex = token[1..];
            if (hex.Length is 3 or 4) hex = string.Concat(hex.Select(c => new string(c, 2)));
            if (hex.Length is not (6 or 8) || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var rgba)) return null;
            if (hex.Length == 6) rgba = (rgba << 8) | 255u;
            return new SKColor((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);
        }

        var open = token.IndexOf('(');
        if (open < 0)
        {
            if (token == "rebeccapurple") return new SKColor(102, 51, 153);
            var named = System.Drawing.Color.FromName(token.Replace("grey", "gray"));
            return named.IsKnownColor && !named.IsSystemColor ? new SKColor(named.R, named.G, named.B) : null;
        }
        if (!token.EndsWith(')') || token[..open] is not ("rgb" or "rgba" or "hsl" or "hsla")) return null;
        var parts = token[(open + 1)..^1].Split([' ', '\t', '\n', '\r', ',', '/'], 5, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (3 or 4)) return null;
        var hsl = token[0] == 'h';
        Span<float> channels = stackalloc float[4];
        channels[3] = 1;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var percent = part.EndsWith('%');
            if (hsl && i == 0 && part.EndsWith("deg", StringComparison.Ordinal)) part = part[..^3];
            if (hsl && i < 3 && percent != (i > 0)) return null;
            if (!float.TryParse(percent ? part[..^1] : part, NumberStyles.Float, CultureInfo.InvariantCulture,
                out var n) || !float.IsFinite(n)) return null;
            channels[i] = hsl && i == 0 ? (n % 360 + 360) % 360
                : Math.Clamp(n / (percent ? 100f : i == 3 ? 1f : 255f), 0f, 1f);
        }
        static byte Channel(float v) => (byte)MathF.Round(255f * v);
        var alpha = Channel(channels[3]);
        return hsl ? SKColor.FromHsl(channels[0], channels[1] * 100, channels[2] * 100, alpha)
            : new SKColor(Channel(channels[0]), Channel(channels[1]), Channel(channels[2]), alpha);
    }
}
