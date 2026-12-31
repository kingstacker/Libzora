#if LIBZORA_SWIFT_UI
using System.Text.Json;
using AVFoundation;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private async Task<object> AudioStorageAsync(JsonElement args, bool currentBook, bool remove, CancellationToken token)
    {
        var modules = _shell.Modules;
        var cache = modules.Reader.TtsCache;
        var reader = _reader;
        var config = currentBook ? await GetSpeechCacheConfigurationAsync(token) : null;
        await _readerGate.WaitAsync(token);
        try
        {
            var key = currentBook ? reader?.CurrentBookFileId?.ToString("N") : null;
            if (currentBook && (key is null || reader != _reader || config!.Id != Text(args, "expectedConfigurationId")))
                throw new InvalidOperationException(UiText.Get("朗读设置已更改，请重新确认缓存。"));
            if (remove)
            {
                if (!Flag(args, "confirmed")) throw new InvalidOperationException(UiText.Get("请稍后重试。"));
                if (!currentBook && _reader is not null)
                    throw new InvalidOperationException(UiText.Get("当前正在阅读书籍，请先关闭阅读器。"));
                if (_speechPreviewCts is not null || _deletingSpeechCache)
                    throw new InvalidOperationException(UiText.Get("请先停止听书和缓存任务。"));
                var removal = new TtsAudioRemoval(Text(args, "revision"), Text(args, "scope"),
                    Text(args, "bookId"), Text(args, "voiceId"));
                _deletingSpeechCache = true;
                try
                {
                    if (currentBook)
                        await reader!.NativeDeleteSpeechCacheAsync(null, config!.Settings, config.Provider, token, removal);
                    else
                        await Task.Run(() => cache.RemoveAudioAsync(null, removal, token), token);
                }
                finally { _deletingSpeechCache = false; }
            }
            var snapshot = await Task.Run(() => cache.InspectAudioAsync(key, token), token);
            var titles = new Dictionary<string, string>();
            if (!currentBook && snapshot.Groups.Length > 0)
            {
                await modules.Library.Books.InitializeAsync(token);
                foreach (var book in await modules.Library.Books.SearchAsync(cancellationToken: token))
                foreach (var file in book.Files)
                    titles[TtsCacheManager.AudioBookId(file.Id.ToString("N"))] = book.Files.Count > 1
                        ? $"{book.Title} · {file.Format.ToUpperInvariant()}" : book.Title;
            }
            var books = snapshot.Groups.GroupBy(g => g.BookId).OrderByDescending(g => g.Sum(v => v.Bytes))
                .Select(g => Data(("id", g.Key), ("title", titles.GetValueOrDefault(g.Key, "")),
                    ("voices", g.Select(v => Data(("id", v.VoiceId), ("name", AudioVoiceLabel(v)),
                        ("bytes", v.Bytes), ("fragmentBytes", v.FragmentBytes))).ToArray()))).ToArray();
            return Data(("revision", snapshot.Revision), ("books", books));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            throw new InvalidOperationException(UiText.Get("未能清理听书缓存，请稍后重试。"));
        }
        finally { _readerGate.Release(); }
    }

    private static string AudioVoiceLabel(TtsAudioGroup group)
    {
        if (group.Provider == FishAudioTtsEngine.ProviderId)
        {
            var name = FishAudioTtsEngine.PresetVoices.Concat(IOSFishAudioSettings.CustomVoices)
                .FirstOrDefault(v => v.Id == group.Voice)?.Name;
            return $"{name ?? group.Voice} · Fish Audio · {group.Model}";
        }
        if (group.Voice.Length == 0) return "";
        if (group.Voice == TtsOptions.DefaultVoice) return UiText.Get("自动") + " · " + UiText.Get("系统语音");
        using var voice = AVSpeechSynthesisVoice.FromIdentifier(group.Voice);
        return (voice?.Name ?? group.Voice) + " · " + UiText.Get("系统语音");
    }
}
#endif
