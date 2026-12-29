using Libzora.Layout;
using SkiaSharp;
using Xunit;

namespace Libzora.Tests;

public sealed class GlyphFallbackTests
{
    private static string Font(string file)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Libzora.App", "Assets", "Fonts", file);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(file);
    }

    private static string Song => Font("KingHwaOldSong-v3.0.ttf");
    private static string Emoji => Font("NotoEmoji.ttf");

    [Theory]
    [InlineData("𠮷中", false)]
    [InlineData("𠮷中", true)]
    [InlineData("∮∑∫", false)]
    public void FallbackUsesWholeUnitAndRecomputesMetrics(string text, bool vertical)
    {
        var song = Song;
        using var fonts = new TypesetFontLibrary(Emoji, [song]);
        var shaper = new GlyphShaper(fonts);
        foreach (var size in new[] { 12f, 18f, 30f })
        {
            Assert.True(shaper.TryShapeWithFallback(text, size, vertical, out var path, out var actual));
            Assert.Equal(song, path);
            var expected = shaper.Shape(text, 0, text.Length, song, size, vertical);
            Assert.Equal(expected.GlyphIds, actual.GlyphIds);
            Assert.Equal(expected.Clusters, actual.Clusters);
            Assert.Equal(expected.Advances, actual.Advances);
            if (text.StartsWith("𠮷", StringComparison.Ordinal))
                Assert.Equal(new[] { 0, 2 }, actual.Clusters);
        }
    }

    [Fact]
    public void RegistrationInvalidatesMissAndFontSwitchReordersFallbacks()
    {
        var song = Song;
        var emoji = Emoji;
        using var fonts = new TypesetFontLibrary(song);
        var shaper = new GlyphShaper(fonts);
        const string text = "😀\uFE0F🎲";
        for (var i = 0; i < 2; i++)
        {
            Assert.False(shaper.TryShapeWithFallback(text, 16, false, out var primary, out var missing));
            Assert.Equal(song, primary);
            Assert.True(missing.ContainsNotdef);
        }
        Assert.True(fonts.TryEnsureFont(emoji));
        Assert.True(shaper.TryShapeWithFallback(text, 16, false, out var fallback, out var shaped));
        Assert.Equal(emoji, fallback);
        Assert.DoesNotContain(1, shaped.Clusters);
        Assert.DoesNotContain(2, shaped.Clusters);
        Assert.Contains(3, shaped.Clusters);
        Assert.False(shaper.Covers(song, "A🎲"));

        var symbols = Font("NotoSansSymbols2-Regular.ttf");
        Assert.True(fonts.TryEnsureFont(symbols));
        Assert.True(shaper.TryShapeWithFallback("A", 16, false, emoji, out var previous, out _));
        Assert.Equal(song, previous);
        Assert.True(fonts.TrySetMainFont(symbols));
        Assert.True(shaper.TryShapeWithFallback("A", 16, false, emoji, out var main, out _));
        Assert.Equal(symbols, main);
    }

    [Fact]
    public void PlatformMatchCanBeReleasedAndReopened()
    {
        using var available = SKFontManager.Default.MatchCharacter('A');
        if (available is null) return;
        using var fonts = new TypesetFontLibrary(Emoji, enableSystemFallback: true);
        var shaper = new GlyphShaper(fonts);
        for (var pass = 0; pass < 2; pass++)
        {
            using (fonts.BeginComposition())
            {
                Assert.True(shaper.TryShapeWithFallback("A", 16, false, out var path, out var shaped));
                Assert.False(shaped.ContainsNotdef);
                Assert.Contains(path, fonts.LoadedSystemFontKeys);
                Assert.True(shaper.TryShapeWithFallback("A", 20, false, out var again, out _));
                Assert.Equal(path, again);
                fonts.ReleaseSystemFontsExcept(null);
                Assert.Contains(path, fonts.LoadedSystemFontKeys);
            }
            Assert.Empty(fonts.LoadedSystemFontKeys);
        }
    }
}
