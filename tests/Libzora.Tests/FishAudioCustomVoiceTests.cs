using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class FishAudioCustomVoiceTests
{
    private const string VoiceId = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void AddTrimsAndNormalizesIdAndDuplicateUpdatesName()
    {
        var voices = FishAudioCustomVoiceCatalog.AddOrUpdate([], "  自定义声音  ", " " + VoiceId.ToUpperInvariant() + " ");
        Assert.Equal(new TtsVoiceInfo(VoiceId, "自定义声音"), Assert.Single(voices));
        voices = FishAudioCustomVoiceCatalog.AddOrUpdate(voices, "新名称", VoiceId);
        Assert.Equal(new TtsVoiceInfo(VoiceId, "新名称"), Assert.Single(voices));
    }

    [Theory]
    [InlineData("", VoiceId)]
    [InlineData("声音", "")]
    [InlineData("声音", "not-an-id")]
    [InlineData("声音", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("声音", "faccba1a8ac54016bcfc02761285e67f")]
    public void InvalidOrPresetEntriesAreRejected(string name, string id) =>
        Assert.Throws<ArgumentException>(() => FishAudioCustomVoiceCatalog.AddOrUpdate([], name, id));

    [Fact]
    public void DeleteOnlyRemovesTheMatchingCustomVoice()
    {
        var voices = FishAudioCustomVoiceCatalog.AddOrUpdate([], "自定义", VoiceId);
        voices = FishAudioCustomVoiceCatalog.AddOrUpdate(voices, "另一个", "abcdef0123456789abcdef0123456789");
        var result = FishAudioCustomVoiceCatalog.Remove(voices, VoiceId.ToUpperInvariant());
        Assert.Equal("另一个", Assert.Single(result).Name);
        Assert.Equal(2, voices.Length);
    }
}
