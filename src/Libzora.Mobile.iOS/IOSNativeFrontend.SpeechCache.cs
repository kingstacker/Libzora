#if LIBZORA_SWIFT_UI
using System.Net.NetworkInformation;
using System.Text.Json;
using AVFoundation;
using Foundation;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using Libzora.Mobile.Views;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private bool _deletingSpeechCache;
    // Configuration contains only non-secret settings. Its ID binds it to the reader session,
    // provider and key revision. A progress poll must not enumerate files or reopen Keychain.
    private SpeechCacheConfiguration? _speechCacheProgressConfiguration;

    private void InvalidateSpeechCacheConfiguration()
    {
        _speechCacheProgressConfiguration = null;
        _reader?.NativeCancelSpeechCache();
    }

    private object SpeechCacheJobForSession(string sessionId)
    {
        if (sessionId != _readerSessionId || _reader is not { } reader
            || _speechCacheProgressConfiguration is not { } config || config.Online != IOSFishAudioSettings.EffectiveSelected)
            return IOSNativeJson.SpeechCacheJob(new(false, 0, 0, null));
        return IOSNativeJson.SpeechCacheJob(reader.NativeGetSpeechCacheState(config.Settings, config.Provider, configurationId: config.Id));
    }

    private object SpeechCacheProgress(string expectedId)
    {
        if (_reader is not { } reader || _speechCacheProgressConfiguration is not { } config
            || expectedId != config.Id || config.Online != IOSFishAudioSettings.EffectiveSelected)
            return IOSNativeJson.SpeechCacheProgress("", new(false, 0, 0, null));
        var job = reader.NativeGetSpeechCacheState(config.Settings, config.Provider, configurationId: config.Id);
        return IOSNativeJson.SpeechCacheProgress(config.Id, job);
    }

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
            + ":" + (_reader?.NativeSpeechCacheIndexReady ?? false) + ":" + settings.MaxCharactersPerRequest
            + ":" + (fish ? IOSFishAudioSettings.KeyRevision : 0),
            settings.ToOptions() with { Provider = provider, Language = settings.VoiceCulture });
        return new SpeechCacheConfiguration(settings, fish, provider, fish ? "Fish Audio" : UiText.Get("系统语音"),
            modelName, voiceName, id, notice);
    }

    private async Task<object> SpeechCacheSnapshotAsync(ReaderPage reader, SpeechCacheConfiguration config, CancellationToken token)
    {
        var chapters = await reader.NativeGetSpeechCacheChaptersAsync(config.Settings, config.Provider, token,
            configurationId: config.Id);
        token.ThrowIfCancellationRequested();
        var job = reader.NativeGetSpeechCacheState(config.Settings, config.Provider, configurationId: config.Id);
        // A small job can finish while the full manifest scan is reading another chapter.
        // Swift stops polling when Running becomes false, so never leave active rows stranded.
        if (!job.Running && chapters.Any(row => row.State is "queued" or "preparing" or "caching"))
        {
            chapters = await reader.NativeGetSpeechCacheChaptersAsync(config.Settings, config.Provider, token,
                configurationId: config.Id);
            token.ThrowIfCancellationRequested();
            job = reader.NativeGetSpeechCacheState(config.Settings, config.Provider, configurationId: config.Id);
        }
        var notice = chapters.Length == 0 ? UiText.Get("当前书籍不支持章节缓存。")
            : !reader.NativeSpeechCacheIndexReady ? UiText.Get("目录还在准备，请稍后刷新。")
            : config.Notice;
        var canSelect = chapters.Length > 0 && reader.NativeSpeechCacheIndexReady && !job.Running && !_deletingSpeechCache;
        var canStart = canSelect && notice is null;
        return Data(("available", chapters.Length > 0), ("engineName", config.EngineName),
            ("modelName", config.ModelName), ("voiceName", config.VoiceName),
            ("onlineEngine", config.Online), ("configurationId", config.Id),
            ("chapters", chapters),
            ("playbackActive", reader.NativeSpeechCacheIsPlaybackActive),
            ("canSelect", canSelect), ("requiresStop", canStart && reader.NativeSpeechCacheRequiresStop(config.Provider)),
            ("workingChapterId", job.WorkingChapterId), ("audioFraction", job.AudioFraction),
            ("cachedBytes", job.Running ? (long?)null : await reader.NativeBookAudioBytesAsync(token)),
            ("maxChapters", TtsService.OfflineMaximumChapters),
            ("currentChapterId", reader.NativeSpeechCacheCurrentChapter),
            ("canStart", canStart),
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
        if (command == "reader.speechCacheDelete")
        {
            if (!ReferenceEquals(reader, _reader) || !Flag(args, "confirmed")
                || config.Id != Text(args, "expectedConfigurationId", ""))
                throw new InvalidOperationException(UiText.Get("朗读设置已更改，请重新确认缓存。"));
            var all = Flag(args, "allVoices");
            if (all == args.TryGetProperty("chapterIndex", out var chapter)
                || (!all && (chapter.ValueKind != JsonValueKind.Number || !chapter.TryGetInt32(out _))))
                throw new InvalidOperationException(UiText.Get("选中的章节不可用。"));
            await _readerGate.WaitAsync(session.Token);
            try
            {
                session.Token.ThrowIfCancellationRequested();
                _deletingSpeechCache = true;
                await reader.NativeDeleteSpeechCacheAsync(all ? null : Number(args, "chapterIndex", -1),
                    config.Settings, config.Provider, session.Token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                throw new InvalidOperationException(UiText.Get("未能清理听书缓存，请稍后重试。"));
            }
            finally
            {
                _deletingSpeechCache = false;
                _readerGate.Release();
            }
        }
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

        if (!await AuthorizeSpeechAsync(session.Token)) return Data();
        session.Token.ThrowIfCancellationRequested();
        // Consent can take time; do not dispatch text using a newly chosen
        // provider, model, voice, reader or online state after that await.
        async Task ValidateConfigurationAsync(CancellationToken ct)
        {
            var fresh = await GetSpeechCacheConfigurationAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(reader, _reader) || fresh.Id != config.Id || fresh.Notice is not null
                || !NSUserDefaults.StandardUserDefaults.BoolForKey(IOSReaderPrivacy.SpeechKey))
                throw new InvalidOperationException(fresh.Notice ?? UiText.Get("朗读设置已更改，请重新确认缓存。"));
            if (fresh.Online) RequireMemberPerks();
            if (_deletingSpeechCache) throw new InvalidOperationException(UiText.Get("请稍后重试。"));
        }
        await ValidateConfigurationAsync(session.Token);
        var startedJobId = reader.NativeStartSpeechCache(selected, config.Settings, config.Provider,
            () => config.Online ? IOSFishAudioSettings.CreateEngine()
                : new IOSTtsEngine(Path.Combine(Path.GetTempPath(), "Libzora", "tts"), requireExactVoice: true),
            ValidateConfigurationAsync, stopPlayback: Flag(args, "stopPlayback"), configurationId: config.Id);
        _speechCacheProgressConfiguration = config;
        // Acknowledge acceptance immediately. The picker can dismiss without a second manifest scan.
        return Data(("startedJobId", startedJobId));
    }
}
#endif
