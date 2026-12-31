using System.Reflection;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.iOSHead;
using Libzora.Mobile.Views;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class ReaderTypographyModeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(recursive: true);

    [Theory]
    [InlineData(ReaderTypographyMode.Smart)]
    [InlineData(ReaderTypographyMode.Original)]
    public void ModeSurvivesRestartAndMapsToReaderLayout(ReaderTypographyMode mode)
    {
        var paths = new AppPaths(_root.FullName);
        var store = new MobilePreferencesStore(paths);
        store.UpdateAndSave(p => p with
        {
            ReaderTypographyMode = mode, ReaderParagraphIndent = false,
            ReaderAlignLeft = true, ReaderParagraphSpacing = 1,
        });
        var reopened = new MobilePreferencesStore(paths);
        reopened.Load();
        var preferences = reopened.Current;
        Assert.Equal(mode, preferences.ReaderTypographyMode);
        using var json = JsonDocument.Parse(IOSNativeJson.Serialize(preferences));
        Assert.Equal((int)mode, json.RootElement.GetProperty("readerTypographyMode").GetInt32());
        var layout = BuildLayout(preferences);
        var original = mode == ReaderTypographyMode.Original;
        Assert.Equal(mode, layout.TypographyMode);
        Assert.Equal(original, layout.ParagraphIndent);
        Assert.Equal(!original, layout.AlignLeft);
        Assert.Equal(!original, layout.OverridePublisherLineHeight);
        Assert.Equal(!original, layout.OverridePublisherParagraphSpacing);
        Assert.Equal(original ? 0d : 1d, layout.ParagraphSpacing);
        Assert.False(layout.ParagraphSpacingMatchesLineHeight);
        Assert.Equal(ReaderTypographyMode.Smart, BuildLayout(preferences with { MangaMode = true }).TypographyMode);
    }

    [Fact]
    public void ModesHaveIndependentSessionAndPersistentPageCounts()
    {
        var chapter = Path.Combine(_root.FullName, new string('a', 64), "chapter.xhtml");
        var build = typeof(NativeReaderHost).GetMethod("BuildPageCountCacheKeys", BindingFlags.NonPublic | BindingFlags.Static)!;
        var keys = Enum.GetValues<ReaderTypographyMode>().Select(mode =>
            ((long SessionKey, string? Root, string? PersistentKey))build.Invoke(null,
                [new[] { chapter }, new ReaderLayoutSettings { TypographyMode = mode }, 360d, 640d, null])!).ToArray();
        Assert.All(keys, key => Assert.NotNull(key.PersistentKey));
        Assert.Equal(keys.Length, keys.Select(key => key.SessionKey).Distinct().Count());
        Assert.Equal(keys.Length, keys.Select(key => key.PersistentKey).Distinct().Count());
    }

    [Fact]
    public void LegacyAndUnknownChoicesUseSmartTypography()
    {
        var legacy = JsonSerializer.Deserialize<MobilePreferences>("{}")!;
        Assert.Equal(ReaderTypographyMode.Smart, BuildLayout(legacy).TypographyMode);
        Assert.Equal(ReaderTypographyMode.Smart, BuildLayout(legacy with { ReaderTypographyMode = (ReaderTypographyMode)2 }).TypographyMode);
        Assert.Equal(ReaderTypographyMode.Smart, MobilePreferences.NormalizeTypographyMode((ReaderTypographyMode)99));
        Assert.True(BuildLayout(legacy).ParagraphSpacingMatchesLineHeight);
    }

    private static ReaderLayoutSettings BuildLayout(MobilePreferences preferences) =>
        (ReaderLayoutSettings)typeof(ReaderPage).GetMethod("BuildLayout", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [preferences])!;
}
