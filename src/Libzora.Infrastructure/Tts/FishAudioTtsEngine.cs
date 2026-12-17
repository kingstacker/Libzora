using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Fish Audio REST synthesis. Playback and caching are owned by the caller.</summary>
public sealed class FishAudioTtsEngine : ITtsEngine, ITtsEngineCapabilities
{
    public const string ProviderId = "fish-audio";
    public const string MissingKeyMessage = "请先在听书设置中填写 Fish Audio API Key。";
    public const string NetworkDisabledMessage = "已禁用联网功能，无法使用 Fish Audio 在线语音。";
    // Remote synthesis usually outlasts one short sentence. Adjacent short
    // sentences share one request for smoother playback, while the timestamp
    // stream keeps sentence-sized highlight ranges. The default look-ahead is
    // two requests in flight; the shared playback service maintains a longer
    // bounded queue to keep those slots occupied ahead of playback.
    public const int MergeTargetCharacters = 300;
    public const int LatinMergeTargetCharacters = 750;
    public const int BufferLowWaterSegments = 2;
    public const int BufferTargetSegments = 8;
    public bool SupportsSsml => false;
    public int MaxCharactersPerRequest => 1000;
    public bool IsNetworkEngine => true;
    public TtsEnginePausePolicy PausePolicy => TtsEnginePausePolicy.NaturalPunctuation;
    public static IReadOnlyList<TtsVoiceInfo> PresetVoices { get; } =
    [
        new("faccba1a8ac54016bcfc02761285e67f", "温柔动听女声"),
        new("e0cbb35d7cc2420c87f2ea6ad623b61a", "成熟男性讲故事"),
        new("fbe02f8306fc4d3d915e9871722a39d5", "嘉岚3.0")
    ];

    private readonly Func<string?> _key;
    private readonly Func<string?>? _proxyAddress;
    private readonly Func<bool>? _networkEnabled;
    private readonly object _clientGate = new();
    private readonly List<HttpClient> _retiredClients = [];
    private HttpClient? _client;
    private string _clientProxy = string.Empty;
    private readonly bool _ownsClient;
    private readonly TimeSpan _timeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    // Covers active HTTP requests from playback, prefetch and preview. Backoff
    // releases its slot so a ready/later request is not stuck behind retries.
    private readonly SemaphoreSlim _requestSlots = new(2, 2);
    private bool _disposed;

    public FishAudioTtsEngine(Func<string?> key, HttpClient? client = null,
        TimeSpan? timeout = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<string?>? proxyAddress = null, Func<bool>? networkEnabled = null)
    {
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _ownsClient = client is null;
        _client = client;
        _proxyAddress = proxyAddress;
        _networkEnabled = networkEnabled;
        _timeout = timeout ?? TimeSpan.FromSeconds(90);
        _delay = delay ?? Task.Delay;
    }

    public string Id => ProviderId;
    public bool IsAvailable => !_disposed && _networkEnabled?.Invoke() != false && !string.IsNullOrWhiteSpace(_key());
    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_networkEnabled?.Invoke() == false)
            return Task.FromResult(new TtsAvailability(false, NetworkDisabledMessage));
        return Task.FromResult(new TtsAvailability(IsAvailable, IsAvailable ? "Fish Audio 已就绪。" : MissingKeyMessage));
    }
    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(PresetVoices);
    }

    /// <summary>
    /// Establishes the TLS connection ahead of the first synthesis so the
    /// click-to-audio delay is mostly generation time. Failures are ignored.
    /// </summary>
    public async Task WarmConnectionAsync(CancellationToken cancellationToken = default)
    {
        var key = _key()?.Trim();
        if (_disposed || _networkEnabled?.Invoke() == false || string.IsNullOrWhiteSpace(key)) return;
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://api.fish.audio/model");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await GetHttpClient().SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (HttpRequestException) { }
        catch (IOException) { }
    }

    public Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        => SynthesizeCoreAsync(text, options, 3, cancellationToken);

    // Speculative 429s are retried by the queue's cooldown/promotion policy,
    // not by sleeping while occupying a synthesis slot for later sentences.
    internal Task<TtsResult> SynthesizePrefetchAsync(string text, TtsOptions options, CancellationToken cancellationToken)
        => SynthesizeCoreAsync(text, options, 1, cancellationToken);

    private async Task<TtsResult> SynthesizeCoreAsync(string text, TtsOptions options, int attempts, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (_networkEnabled?.Invoke() == false) return TtsResult.Failure(NetworkDisabledMessage);
        var key = _key()?.Trim();
        if (string.IsNullOrWhiteSpace(key)) return TtsResult.Failure(MissingKeyMessage);
        // Bind a request snapshot once; retries never pick up another model.
        var normalized = TtsOptions.Normalize(options with { Provider = ProviderId });
        if (normalized.AudioFormat != "mp3") return TtsResult.Failure("Fish Audio 仅支持 MP3 格式。");
        string? path = null;
        var acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            var client = GetHttpClient();
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                await _requestSlots.WaitAsync(timeout.Token).ConfigureAwait(false);
                acquired = true;
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.fish.audio/v1/tts/stream/with-timestamp");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Headers.Add("model", normalized.Model);
                var volume = normalized.VolumePercent <= -90
                    ? -20.0
                    : Math.Clamp(20.0 * Math.Log10((100.0 + normalized.VolumePercent) / 100.0), -20.0, 20.0);
                // Explicit JSON keeps this shared request usable under iOS AOT;
                // anonymous-type serialization would require reflection metadata.
                using var body = new MemoryStream();
                using (var json = new Utf8JsonWriter(body))
                {
                    json.WriteStartObject();
                    json.WriteString("text", text);
                    // The timestamp endpoint's documented BCP-47 language field
                    // guides number/date normalization, not the model's accent:
                    // https://docs.fish.audio/api-reference/endpoint/openapi-v1/text-to-speech-stream-with-timestamps
                    // Without it a short "1988 年" is detected in isolation.
                    // Keep the source text intact for reader/highlight offsets.
                    json.WriteBoolean("normalize", true);
                    if (normalized.Language.Length > 0)
                        json.WriteString("language", normalized.Language);
                    json.WriteString("reference_id", normalized.Voice);
                    json.WriteString("format", "mp3");
                    // Model selection is a header, not a documented body field.
                    json.WriteStartObject("prosody");
                    json.WriteNumber("speed", 1.0 + normalized.RatePercent / 100.0);
                    json.WriteNumber("volume", volume);
                    json.WriteEndObject();
                    json.WriteEndObject();
                }
                request.Content = new ByteArrayContent(body.ToArray());
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var isTransientStatus = response.StatusCode == HttpStatusCode.TooManyRequests
                    || response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                if (isTransientStatus && attempt + 1 < attempts)
                {
                    response.Dispose();
                    _requestSlots.Release();
                    acquired = false;
                    await _delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), timeout.Token).ConfigureAwait(false);
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    return TtsResult.Failure("Fish Audio API Key 无效或权限不足，请检查设置。");
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
                    return TtsResult.Failure(UiText.Get("Fish Audio 模型 {0} 不可用或账号权限不足，请检查模型和 API Key；不会自动切换模型。", normalized.Model));
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return TtsResult.TransientFailure("Fish Audio 请求过于频繁，请稍后再试。");
                if ((int)response.StatusCode >= 500)
                    return TtsResult.TransientFailure(UiText.Get("Fish Audio 语音生成失败（HTTP {0}）。", (int)response.StatusCode));
                if (!response.IsSuccessStatusCode)
                    return TtsResult.Failure(UiText.Get("Fish Audio 语音生成失败（HTTP {0}）。", (int)response.StatusCode));
                var streamed = await ReadTimestampedStreamAsync(text, response, timeout.Token).ConfigureAwait(false);
                var bytes = streamed.Audio;
                if (bytes.Length == 0) return TtsResult.Failure("Fish Audio 未返回有效音频。");
                var directory = Path.Combine(Path.GetTempPath(), "libzora-tts");
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, $"{Guid.NewGuid():N}.mp3");
                var temporaryPath = path + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporaryPath, bytes, timeout.Token).ConfigureAwait(false);
                    File.Move(temporaryPath, path, overwrite: true);
                }
                finally { TryDeleteFile(temporaryPath); }
                return TtsResult.Success(path) with
                {
                    TimingMarkers = streamed.SentenceMarkers,
                    WordTimingMarkers = streamed.WordMarkers
                };
            }
            return TtsResult.TransientFailure("Fish Audio 请求过于频繁，请稍后再试。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { TryDeleteFile(path); throw; }
        catch (OperationCanceledException) { TryDeleteFile(path); return TtsResult.TransientFailure("Fish Audio 请求超时，请稍后再试。"); }
        catch (HttpRequestException) { return TtsResult.TransientFailure("无法连接 Fish Audio，请检查网络后重试。"); }
        catch (IOException) { TryDeleteFile(path); return TtsResult.Failure("保存 Fish Audio 临时音频失败。"); }
        finally { if (acquired) _requestSlots.Release(); }
    }

    private HttpClient GetHttpClient()
    {
        if (!_ownsClient && _client is not null) return _client;
        var proxy = ResolveNormalizedProxy();
        lock (_clientGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is not null && string.Equals(_clientProxy, proxy, StringComparison.Ordinal))
                return _client;

            HttpMessageHandler handler;
            try
            {
                handler = proxy.Length > 0
                    ? TranslationProxy.CreateHandler(proxy)
                    : new HttpClientHandler { UseProxy = true };
            }
            catch (ArgumentException)
            {
                handler = new HttpClientHandler { UseProxy = true };
            }

            var next = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            if (_client is not null) _retiredClients.Add(_client);
            _client = next;
            _clientProxy = proxy;
            return next;
        }
    }

    private string ResolveNormalizedProxy()
    {
        var raw = _proxyAddress?.Invoke();
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try { return TranslationProxy.NormalizeAddress(raw); }
        catch (ArgumentException) { return string.Empty; }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        HttpClient? active = null;
        HttpClient[] retired = [];
        lock (_clientGate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownsClient)
            {
                active = _client;
                _client = null;
                retired = _retiredClients.ToArray();
                _retiredClients.Clear();
            }
        }
        active?.Dispose();
        foreach (var client in retired) client.Dispose();
    }

    private sealed record TokenTime(string Text, double Start);

    /// <summary>
    /// Reads the timestamped SSE stream: concatenates the base64 audio chunks
    /// and turns word-level alignment into both sentence-level and word-level
    /// timing markers for the requested text.
    /// </summary>
    private static async Task<(byte[] Audio, IReadOnlyList<TtsTimingMarker> SentenceMarkers, IReadOnlyList<TtsTimingMarker> WordMarkers)>
        ReadTimestampedStreamAsync(
            string text,
            HttpResponseMessage response,
            CancellationToken cancellationToken)
    {
        using var audio = new MemoryStream();
        var alignments = new SortedDictionary<int, (double Offset, List<TokenTime> Tokens)>();
        await using var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload.Length == 0 || payload == "[DONE]") continue;
            try
            {
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                if (root.TryGetProperty("audio_base64", out var audioElement)
                    && audioElement.ValueKind == JsonValueKind.String
                    && audioElement.GetString() is { Length: > 0 } chunk)
                {
                    await audio.WriteAsync(
                        Convert.FromBase64String(chunk),
                        cancellationToken).ConfigureAwait(false);
                }

                if (!root.TryGetProperty("alignment", out var alignment)
                    || alignment.ValueKind != JsonValueKind.Object
                    || !alignment.TryGetProperty("segments", out var segments)
                    || segments.ValueKind != JsonValueKind.Array)
                    continue;

                var sequence = root.TryGetProperty("chunk_seq", out var sequenceElement)
                    && sequenceElement.TryGetInt32(out var value)
                    ? value
                    : alignments.Count;
                var offset = root.TryGetProperty("chunk_audio_offset_sec", out var offsetElement)
                    && offsetElement.TryGetDouble(out var seconds)
                    ? seconds
                    : 0;
                var tokens = new List<TokenTime>();
                foreach (var segment in segments.EnumerateArray())
                {
                    if (!segment.TryGetProperty("text", out var tokenText)
                        || tokenText.ValueKind != JsonValueKind.String
                        || tokenText.GetString() is not { Length: > 0 } token
                        || !segment.TryGetProperty("start", out var startElement)
                        || !startElement.TryGetDouble(out var start))
                        continue;
                    tokens.Add(new TokenTime(token, start));
                }
                if (tokens.Count > 0)
                    alignments[sequence] = (offset, tokens);
            }
            catch (JsonException) { }
            catch (FormatException) { }
        }

        var (sentenceMarkers, wordMarkers) = BuildMarkers(text, alignments);
        return (audio.ToArray(), sentenceMarkers, wordMarkers);
    }

    private static (IReadOnlyList<TtsTimingMarker> SentenceMarkers, IReadOnlyList<TtsTimingMarker> WordMarkers) BuildMarkers(
        string text,
        SortedDictionary<int, (double Offset, List<TokenTime> Tokens)> alignments)
    {
        if (alignments.Count == 0) return ([], []);
        var normalized = new StringBuilder(text.Length);
        var originalIndexes = new List<int>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var value = NormalizeSpeechChar(text[index]);
            if (value == '\0') continue;
            normalized.Append(value);
            originalIndexes.Add(index);
        }
        if (normalized.Length == 0) return ([], []);
        var normalizedText = normalized.ToString();

        var tokens = new List<(int OriginalStart, double Seconds)>();
        var wordMarkers = new List<TtsTimingMarker>();
        var cursor = 0;
        var lastTokenSeconds = 0d;
        var lastWordStart = 0;
        foreach (var alignment in alignments.Values)
        {
            foreach (var token in alignment.Tokens)
            {
                var tokenText = NormalizeToken(token.Text);
                if (tokenText.Length == 0) continue;
                var match = normalizedText.IndexOf(tokenText, cursor, StringComparison.Ordinal);
                if (match < 0) continue;
                var originalStart = originalIndexes[match];
                var originalEnd = originalIndexes[match + tokenText.Length - 1] + 1;
                var originalLength = Math.Clamp(originalEnd - originalStart, 1, text.Length - originalStart);
                var rawSeconds = alignment.Offset + token.Start;
                var tokenSeconds = double.IsFinite(rawSeconds)
                    ? Math.Max(lastTokenSeconds, Math.Max(0, rawSeconds))
                    : lastTokenSeconds;
                lastTokenSeconds = tokenSeconds;
                tokens.Add((originalStart, tokenSeconds));
                if (originalStart >= lastWordStart && originalLength > 0)
                {
                    wordMarkers.Add(new TtsTimingMarker(originalStart, originalLength, tokenSeconds));
                    lastWordStart = originalStart;
                }
                cursor = match + tokenText.Length;
            }
        }
        if (tokens.Count == 0) return ([], []);

        var sentenceMarkers = new List<TtsTimingMarker>();
        var tokenIndex = 0;
        var lastSeconds = 0d;
        foreach (var sentence in TtsTextSegmenter.SplitPlainTextSentences(
                     text,
                     1000,
                     preserveLongSentences: true))
        {
            while (tokenIndex < tokens.Count
                && tokens[tokenIndex].OriginalStart < sentence.Start)
                tokenIndex++;
            if (tokenIndex >= tokens.Count) break;
            var seconds = Math.Max(lastSeconds, tokens[tokenIndex].Seconds);
            lastSeconds = seconds;
            sentenceMarkers.Add(new TtsTimingMarker(sentence.Start, sentence.Length, seconds));
        }
        return (sentenceMarkers, wordMarkers);
    }

    private static char NormalizeSpeechChar(char value) =>
        char.IsLetterOrDigit(value) ? char.ToLowerInvariant(value) : '\0';

    private static string NormalizeToken(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            var normalized = NormalizeSpeechChar(character);
            if (normalized != '\0') builder.Append(normalized);
        }
        return builder.ToString();
    }
}
