using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Non-secret custom voice validation, independent of UI and platform persistence.</summary>
public static class FishAudioCustomVoiceCatalog
{
    public static TtsVoiceInfo[] AddOrUpdate(IEnumerable<TtsVoiceInfo> voices, string name, string id)
    {
        name = name.Trim();
        id = id.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("请输入音色名称和音色 ID。");
        if (id.Length != 32 || !id.All(Uri.IsHexDigit))
            throw new ArgumentException("音色 ID 应为 32 位十六进制字符。");
        if (FishAudioTtsEngine.PresetVoices.Any(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("该音色 ID 已在预设列表中。");
        var result = voices.ToList();
        var index = result.FindIndex(voice => string.Equals(voice.Id, id, StringComparison.OrdinalIgnoreCase));
        var custom = new TtsVoiceInfo(id, name);
        if (index < 0) result.Add(custom); else result[index] = custom;
        return result.ToArray();
    }

    public static TtsVoiceInfo[] Remove(IEnumerable<TtsVoiceInfo> voices, string id) => voices
        .Where(voice => !string.Equals(voice.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
}
