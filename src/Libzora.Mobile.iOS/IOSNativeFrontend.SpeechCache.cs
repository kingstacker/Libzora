#if LIBZORA_SWIFT_UI
using System.Net.NetworkInformation;
using System.Text.Json;
using AVFoundation;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using Libzora.Mobile.Views;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private sealed record SpeechCacheConfiguration(
        TtsSettings Settings, bool Online, string Provider, string EngineName,
        string ModelName, string VoiceName, string Id, string? Notice);

    private async Task<SpeechCacheConfiguration> GetSpeechCacheConfigurationAsync(CancellationToken token)
    {
        await _speechPerkTransition;
        var fish = IOSFishAudioSettings.EffectiveSelected;
        var settings = await MobileSpeechConfiguration.LoadSettingsAsync(_shell.Services, _shell.Modules.Reader.TtsSettings, token);
        fish = IOSFishAudioSettings.EffectiveSelected;
        settings = IOSFishAudioSettings.EffectiveSettings(settings);
        settings.AudioFormat = fish ? "mp3" : "wav";
        var provider = fish ? FishAudioTtsEngine.ProviderId : TtsSettings.DefaultProvider;
        string modelName = "";
        string voiceName;
        string? notice = null;
        if (fish)
        {
            settings.Model = FishAudioModelCatalog.Normalize(settings.Model);
            modelName = FishAudioModelCatalog.Models.FirstOrDefault(model => model.Id == settings.Model)?.Name
                ?? settings.Model;
            voiceName = FishAudioTtsEngine.PresetVoices.Concat(IOSFishAudioSettings.CustomVoices)
                .FirstOrDefault(voice => voice.Id == settings.Voice)?.Name ?? settings.Voice;
            try
            {
                if (string.IsNullOrWhiteSpace(IOSFishAudioSettings.ReadKey()))
                    notice = UiText.Get("请先填写 Fish Audio API Key。");
            }
            catch (SecretStoreUnavailableException)
            {
                notice = UiText.Get("暂时无法读取 Fish Audio 安全凭据，请解锁设备后重试。");
            }
            if (notice is null && !NetworkInterface.GetIsNetworkAvailable())
                notice = UiText.Get("当前处于离线状态，无法请求在线语音，请检查网络连接。");
        }
        else
        {
            settings.Model = "";
            if (settings.Voice == TtsOptions.DefaultVoice)
            {
                voiceName = UiText.Get("自动");
            }
            else
            {
                using var voice = AVSpeechSynthesisVoice.FromIdentifier(settings.Voice);
                voiceName = voice?.Name ?? settings.Voice;
                if (voice is null) notice = UiText.Get("所选系统语音未下载，请在系统设置中下载后重试。");
            }
        }
        // The ID binds the UI's explicit action to precisely the configuration
        // it displayed. It intentionally contains no credential or book text.
        var id = _shell.Modules.Reader.TtsCache.GetCacheKey("libzora-chapter-configuration-v1:" + _readerSessionId
            + ":" + (_reader?.NativeSpeechCacheIndexReady ?? false),
            settings.ToOptions() with { Provider = provider, Language = settings.VoiceCulture });
        return new SpeechCacheConfiguration(settings, fish, provider, fish ? "Fish Audio" : UiText.Get("系统语音"),
            modelName, voiceName, id, notice);
    }

    private async Task<object> SpeechCacheSnapshotAsync(ReaderPage reader, SpeechCacheConfiguration config, CancellationToken token)
    {
        var chapters = await reader.NativeGetSpeechCacheChaptersAsync(config.Settings, config.Provider, token);
        var job = reader.NativeGetSpeechCacheState();
        var notice = chapters.Length == 0 ? UiText.Get("当前书籍不支持章节缓存。")
            : !reader.NativeSpeechCacheIndexReady ? UiText.Get("目录还在准备，请稍后刷新。")
            : reader.NativeSpeechCacheIsPlaybackActive ? UiText.Get("请先停止听书，再缓存章节。")
            : config.Notice;
        return Data(("available", chapters.Length > 0), ("engineName", config.EngineName),
            ("modelName", config.ModelName), ("voiceName", config.VoiceName),
            ("onlineEngine", config.Online), ("configurationId", config.Id),
            ("chapters", chapters),
            ("playbackActive", reader.NativeSpeechCacheIsPlaybackActive),
            ("workingChapterId", job.WorkingChapterId),
            ("maxChapters", TtsService.OfflineMaximumChapters),
            ("currentChapterId", reader.NativeSpeechCacheCurrentChapter),
            ("canStart", notice is null && !job.Running),
            ("running", job.Running), ("completed", job.Completed), ("total", job.Total),
            ("error", job.Error), ("notice", notice));
    }

    private async Task<object> DispatchSpeechCacheAsync(string command, JsonElement args, CancellationToken token)
    {
        var reader = _reader ?? throw new InvalidOperationException(UiText.Get("请先打开一本书。"));
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token,
            _readerCancellation?.Token ?? CancellationToken.None);
        if (command == "reader.speechCacheCancel")
            reader.NativeCancelSpeechCache();

        var config = await GetSpeechCacheConfigurationAsync(session.Token);
        if (command != "reader.speechCacheStart") return await SpeechCacheSnapshotAsync(reader, config, session.Token);

        if (config.Notice is { } notice) throw new InvalidOperationException(notice);
        if (!string.Equals(config.Id, Text(args, "expectedConfigurationId", ""), StringComparison.Ordinal)
            || (config.Online && !Flag(args, "confirmedOnline", false)))
            throw new InvalidOperationException(UiText.Get("朗读设置已更改，请重新确认缓存。"));
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("chapterIndexes", out var list)
            || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > TtsService.OfflineMaximumChapters)
            throw new InvalidOperationException(UiText.Get("请选择 1 至 20 个不同的章节。"));
        var selected = list.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var value)
            ? value : throw new InvalidOperationException(UiText.Get("选中的章节不可用。"))).ToArray();

        if (!await AuthorizeSpeechAsync(session.Token)) return await SpeechCacheSnapshotAsync(reader, config, session.Token);
        session.Token.ThrowIfCancellationRequested();
        // Consent can take time; do not dispatch text using a newly chosen
        // provider, model, voice, reader or online state after that await.
        var fresh = await GetSpeechCacheConfigurationAsync(session.Token);
        if (!ReferenceEquals(reader, _reader) || fresh.Id != config.Id || fresh.Notice is not null)
            throw new InvalidOperationException(fresh.Notice ?? UiText.Get("朗读设置已更改，请重新确认缓存。"));
        if (fresh.Online) RequireMemberPerks();
        ITtsEngine engine = fresh.Online ? IOSFishAudioSettings.CreateEngine()
            : new IOSTtsEngine(Path.Combine(Path.GetTempPath(), "Libzora", "tts"), requireExactVoice: true);
        if (engine.Id != fresh.Provider)
        {
            engine.Dispose();
            throw new InvalidOperationException(UiText.Get("朗读设置已更改，请重新确认缓存。"));
        }
        reader.NativeStartSpeechCache(selected, fresh.Settings, engine);
        return await SpeechCacheSnapshotAsync(reader, fresh, session.Token);
    }
}
#endif
