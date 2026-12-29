using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Libzora.Layout;

public sealed partial class TypesetFontLibrary
{
    // Cache face decisions only. HarfBuzz positions and cluster arrays belong to
    // the caller and must be produced at the requested size on every call.
    internal readonly record struct FallbackKey(string Primary, string Text, bool Vertical);
    private const int MaxFallbackDecisions = 2048;
    private const int MaxCachedLength = 64;
    private readonly Dictionary<FallbackKey, string?> _fallbackDecisions = new();
    private int _fallbackVersion;
    private readonly bool _enableSystemFallback;
    private readonly Dictionary<string, int> _automaticFaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _platformMatchGate = new();
    private const int MaxAutomaticBytes = 96 * 1024 * 1024;
    private const int MaxAutomaticFaces = 8;

    private void InvalidateFallbacksLocked()
    {
        _fallbackVersion++;
        _fallbackDecisions.Clear();
    }

    internal bool TryGetFallback(FallbackKey key, out int version, out string? path)
    {
        lock (_faces)
        {
            version = _fallbackVersion;
            path = null;
            return key.Text.Length <= MaxCachedLength && _fallbackDecisions.TryGetValue(key, out path);
        }
    }

    internal void CacheFallback(FallbackKey key, int version, string? path)
    {
        lock (_faces)
        {
            // Another composition may have changed the preferred face or loaded
            // a new one during the search. Never publish a stale negative result.
            if (_disposed || version != _fallbackVersion || key.Text.Length > MaxCachedLength) return;
            if (_fallbackDecisions.Count >= MaxFallbackDecisions) _fallbackDecisions.Clear();
            _fallbackDecisions[key] = path;
        }
    }

    internal string? MatchSystemFallback(Rune rune)
    {
        if (!_enableSystemFallback || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
            or UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse)
            return null;

        // Serialize only automatic imports. Do not hold the registry lock while
        // asking CoreText for font data or copying a large collection.
        lock (_platformMatchGate)
        {
            int remaining;
            lock (_faces)
            {
                if (_disposed || _automaticFaces.Count >= MaxAutomaticFaces) return null;
                remaining = MaxAutomaticBytes - _automaticFaces.Values.Sum();
            }
            try
            {
                var face = SKFontManager.Default.MatchCharacter(rune.Value);
                if (face is null) return null;
                var family = face.FamilyName;
                var key = SystemFontKey($"#fallback:{family}:{face.FontWeight}:{face.FontWidth}:{face.FontSlant}");
                if (string.IsNullOrWhiteSpace(family) || ContainsFace(key)
                    || family.Contains("LastResort", StringComparison.OrdinalIgnoreCase)
                    || family.Equals("Apple Color Emoji", StringComparison.OrdinalIgnoreCase))
                {
                    face.Dispose();
                    return null;
                }
                // Keep the exact match, including its TTC index. Resolving the
                // family again can select a different face without the glyph.
                var entry = CreatePlatformEntry(face, key, remaining);
                if (entry is null) return null;
                lock (_faces)
                {
                    if (!TryAddFace(key, entry)) return null;
                    _automaticFaces[key] = (int)entry.Blob.Length;
                }
                return key;
            }
            catch (Exception)
            {
                // Some platform faces expose metrics but no readable font data.
                return null;
            }
        }
    }
}

public sealed partial class GlyphShaper
{
    private string? ResolveFallback(string text, string primary, bool vertical,
        ShapedText missing, float size, out ShapedText? retry)
    {
        retry = null;
        var key = new TypesetFontLibrary.FallbackKey(primary, text, vertical);
        if (_library.TryGetFallback(key, out var version, out var cached)) return cached;

        var main = _library.MainFontPath;
        bool TryFace(string path, out ShapedText? result)
        {
            result = null;
            if (string.Equals(primary, path, StringComparison.OrdinalIgnoreCase)) return false;
            result = ShapeCore(text, 0, text.Length, path, size, vertical, rejectMissing: true);
            if (result is null) return false;
            _library.CacheFallback(key, version, path);
            return true;
        }

        if (TryFace(main, out retry)) return main;
        foreach (var path in _library.FontPaths)
        {
            if (!string.Equals(main, path, StringComparison.OrdinalIgnoreCase)
                && !TypesetFontLibrary.IsStyledVariantKey(path) && TryFace(path, out retry)) return path;
        }
        foreach (var path in _library.FallbackCandidates)
        {
            if (!_library.HasRegisteredFace(path) && _library.TryEnsureFont(path)
                && TryFace(path, out retry)) return path;
        }

        // A missing mark can share its cluster with a covered base. Probe the
        // scalars within that cluster, always reshaping the entire original unit.
        var index = Array.IndexOf(missing.GlyphIds, (ushort)0);
        var start = missing.Clusters[index];
        var end = text.Length;
        for (var i = index + 1; i < missing.Clusters.Length; i++)
        {
            if (missing.Clusters[i] <= start) continue;
            end = missing.Clusters[i];
            break;
        }
        var probes = 0;
        foreach (var rune in text.AsSpan(start, end - start).EnumerateRunes())
        {
            if (++probes > 8) break;
            if (_library.GetHarfBuzzFont(primary).TryGetNominalGlyph(rune.Value, out _)) continue;
            if (_library.MatchSystemFallback(rune) is { } path && TryFace(path, out retry)) return path;
        }
        _library.CacheFallback(key, version, null);
        return null;
    }
}
