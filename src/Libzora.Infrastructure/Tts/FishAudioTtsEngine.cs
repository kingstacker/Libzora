using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Fish Audio REST synthesis. Playback and caching are owned by the caller.</summary>
public sealed class FishAudioTtsEngine : ITtsEngine
{
    public const string ProviderId = "fish-audio";
    public const string MissingKeyMessage = "请先在听书设置中填写 Fish Audio API Key。";
    // Remote synthesis usually outlasts one short sentence. Short sentences
    // are merged up to this size, and the look-ahead refills when fewer than
    // BufferLowWaterSegments are cached or pending.
    public const int MergeTargetCharacters = 300;
    public const int BufferLowWaterSegments = 3;
    public const int BufferTargetSegments = 6;
    public static IReadOnlyList<TtsVoiceInfo> PresetVoices { get; } =
    [
        new("faccba1a8ac54016bcfc02761285e67f", "温柔动听女声"),
        new("59cb5986671546eaa6ca8ae6f29f6d22", "央视配音"),
        new("fbe02f8306fc4d3d915e9871722a39d5", "嘉岚3.0")
    ];

    private readonly Func<string?> _key;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly TimeSpan _timeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    // Covers both playback and preview, including retries. Keep below paid-tier
    // limits and let the existing backoff handle stricter free-tier limits.
    private readonly SemaphoreSlim _requestSlots = new(2, 2);
    private bool _disposed;

    public FishAudioTtsEngine(Func<string?> key, HttpClient? client = null,
        TimeSpan? timeout = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _ownsClient = client is null;
        _client = client ?? new HttpClient();
        _timeout = timeout ?? TimeSpan.FromSeconds(90);
        _delay = delay ?? Task.Delay;
    }

    public string Id => ProviderId;
    public bool IsAvailable => !_disposed && !string.IsNullOrWhiteSpace(_key());
    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new TtsAvailability(IsAvailable, IsAvailable ? "Fish Audio 已就绪。" : MissingKeyMessage));
    }
    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(PresetVoices);
    }

    public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var key = _key()?.Trim();
        if (string.IsNullOrWhiteSpace(key)) return TtsResult.Failure(MissingKeyMessage);
        var normalized = TtsOptions.Normalize(options);
        if (normalized.AudioFormat != "mp3") return TtsResult.Failure("Fish Audio 仅支持 MP3 格式。");
        string? path = null;
        var acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            await _requestSlots.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.fish.audio/v1/tts");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Headers.Add("model", "s3-pro-free");
                var volume = normalized.VolumePercent == -100
                    ? -60.0 : 20 * Math.Log10((100.0 + normalized.VolumePercent) / 100.0);
                request.Content = JsonContent.Create(new
                {
                    text, reference_id = normalized.Voice, format = "mp3", model = "s3-pro-free",
                    prosody = new { speed = 1.0 + normalized.RatePercent / 100.0, volume }
                });
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
                {
                    await _delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), timeout.Token).ConfigureAwait(false);
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return TtsResult.Failure("Fish Audio API Key 无效或权限不足，请检查设置。");
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return TtsResult.Failure("Fish Audio 请求过于频繁，请稍后再试。");
                if (!response.IsSuccessStatusCode)
                    return TtsResult.Failure($"Fish Audio 语音生成失败（HTTP {(int)response.StatusCode}）。");
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                if (bytes.Length == 0) return TtsResult.Failure("Fish Audio 未返回有效音频。");
                var directory = Path.Combine(Path.GetTempPath(), "libzora-tts");
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, $"{Guid.NewGuid():N}.mp3");
                await File.WriteAllBytesAsync(path, bytes, timeout.Token).ConfigureAwait(false);
                return TtsResult.Success(path);
            }
            return TtsResult.Failure("Fish Audio 请求过于频繁，请稍后再试。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { if (path is not null) File.Delete(path); throw; }
        catch (OperationCanceledException) { if (path is not null) File.Delete(path); return TtsResult.Failure("Fish Audio 请求超时，请稍后再试。"); }
        catch (HttpRequestException) { return TtsResult.Failure("无法连接 Fish Audio，请检查网络后重试。"); }
        catch (IOException) { if (path is not null) File.Delete(path); return TtsResult.Failure("保存 Fish Audio 临时音频失败。"); }
        finally { if (acquired) _requestSlots.Release(); }
    }

    public void Dispose() { _disposed = true; if (_ownsClient) _client.Dispose(); }
}
