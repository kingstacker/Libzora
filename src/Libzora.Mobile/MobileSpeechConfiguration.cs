using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile;

/// <summary>Shared Android/preview configuration; iOS supplies its Keychain-backed factory instead.</summary>
public static class MobileSpeechConfiguration
{
    public static async Task<TtsSettings> LoadSettingsAsync(MobileServices services, TtsSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var settings = await store.LoadAsync(cancellationToken);
        if (services.FishAudioSettings is { } fishStore)
        {
            var fish = await fishStore.LoadAsync(cancellationToken);
            if (fish.Selected)
            {
                settings.Model = fish.Model;
                settings.Voice = fish.Voice;
                settings.AudioFormat = "mp3";
            }
        }
        return services.ResolveNativeTtsSettings?.Invoke(settings) ?? settings;
    }

    public static async Task<ITtsEngine> CreateEngineAsync(MobileServices services,
        CancellationToken cancellationToken = default)
    {
        if (services.FishAudioSettings is { } fishStore)
        {
            var fish = await fishStore.LoadAsync(cancellationToken);
            if (fish.Selected) return new FishAudioTtsEngine(() => fish.ApiKey);
        }
        return services.CreateTtsEngine?.Invoke()
            ?? throw new InvalidOperationException(UiText.Get("这台设备不支持朗读"));
    }
}
