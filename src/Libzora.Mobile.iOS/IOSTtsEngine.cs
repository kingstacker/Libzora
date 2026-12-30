using System.Runtime.InteropServices;
using AVFoundation;
using Libzora.Core;

namespace Libzora.iOSHead;

/// <summary>
/// Renders speech with AVSpeechSynthesizer into a PCM WAV file so the shared
/// read-aloud service can cache and prefetch sentences exactly as it does on
/// Android. iOS has no downloadable edge-tts voices; system voices are used
/// offline and stay available in airplane mode.
/// </summary>
internal sealed class IOSTtsEngine : ITtsEngine, ITtsEngineCapabilities
{
    private static readonly TimeSpan SynthesisTimeout = TimeSpan.FromSeconds(60);
    private static readonly object VoiceCacheGate = new();
    private static AVSpeechSynthesisVoice[]? _cachedVoices;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AVSpeechSynthesizer _speech = new();
    private readonly string _directory;
    private readonly bool _requireExactVoice;
    private bool _disposed;

    public IOSTtsEngine(string directory, bool requireExactVoice = false)
    {
        _directory = directory;
        _requireExactVoice = requireExactVoice;
        Directory.CreateDirectory(directory);
    }

    public string Id => TtsSettings.DefaultProvider;

    public bool IsAvailable => !_disposed;

    public bool SupportsSsml => false;

    public int MaxCharactersPerRequest => 600;

    public bool IsNetworkEngine => false;

    public TtsEnginePausePolicy PausePolicy => TtsEnginePausePolicy.NaturalPunctuation;

    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var voices = GetCachedSpeechVoices(refresh: true);
        return Task.FromResult(voices.Length > 0
            ? new TtsAvailability(true, "系统语音已就绪。")
            : new TtsAvailability(false, "这台设备没有可用的系统语音，请在系统设置中下载语音后重试。"));
    }

    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var matching = GetCachedSpeechVoices(refresh: true)
            .Where(IsSupportedLanguage)
            .ToArray();
        // Hide Apple's novelty/sound-effect and legacy robotic Eloquence voices
        // unless a device somehow exposes nothing else.
        var curated = matching.Where(voice => !IsExcludedVoice(voice)).ToArray();
        var source = curated.Length > 0 ? curated : matching;

        var deduplicated = source
            .Select(voice => new TtsVoiceInfo(
                voice.Identifier,
                string.IsNullOrWhiteSpace(voice.Name) ? voice.Identifier : voice.Name,
                voice.Language ?? string.Empty)
            {
                QualityTier = MapQualityTier(voice.Quality)
            })
            .GroupBy(
                voice => (Name: voice.Name, Culture: voice.Culture ?? string.Empty))
            .Select(group => group
                .OrderByDescending(voice => voice.QualityTier)
                .First())
            .ToArray();

        var chineseVoices = deduplicated
            .Where(voice => LanguageSortRank(voice.Culture) == 0)
            .OrderBy(voice => LocaleSortRank(voice.Culture))
            .ThenByDescending(voice => voice.QualityTier)
            .ThenBy(voice => voice.Name, StringComparer.Ordinal);

        var englishVoices = deduplicated
            .Where(voice => LanguageSortRank(voice.Culture) == 1)
            .OrderByDescending(voice => voice.QualityTier)
            .ThenBy(voice => LocaleSortRank(voice.Culture))
            .ThenBy(voice => voice.Name, StringComparer.Ordinal)
            .Take(3);

        IReadOnlyList<TtsVoiceInfo> voices = chineseVoices
            .Concat(englishVoices)
            .ToList();
        return Task.FromResult(voices);
    }

    public async Task<TtsResult> SynthesizeAsync(
        string text,
        TtsOptions options,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return TtsResult.Failure("系统语音不可用。");
        }

        // One utterance at a time: WriteUtterance buffers belong to the
        // synthesizer until its callback completes.
        await _gate.WaitAsync(cancellationToken);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_directory, id + ".wav");
        try
        {
            var explicitVoice = _requireExactVoice && options.Voice != TtsOptions.DefaultVoice;
            var voice = explicitVoice ? AVSpeechSynthesisVoice.FromIdentifier(options.Voice)
                : SelectVoice(options.Voice, text, options.Language);
            if (explicitVoice && voice is null)
                return TtsResult.Failure("所选系统语音未下载，请在系统设置中下载后重试。");
            var utterance = new AVSpeechUtterance(text)
            {
                Voice = voice,
                Rate = MapRate(options.RatePercent),
                PitchMultiplier = Math.Clamp(1f + options.PitchHz / 100f, 0.5f, 2f),
                Volume = Math.Clamp((options.VolumePercent + 100) / 100f, 0f, 1f),
                PreUtteranceDelay = 0,
                PostUtteranceDelay = 0,
            };

            var audio = new PcmCollector();
            var callbackGate = new object();
            var rawMarkers = new List<(int Start, int Length, ulong Offset)>();
            var bufferCount = 0;
            var bytesPerFrame = 0;
            var sampleRate = 0d;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void ReceiveBuffer(AVAudioBuffer buffer)
            {
                lock (callbackGate)
                {
                    if (done.Task.IsCompleted) return;
                    try
                    {
                        if (buffer is not AVAudioPcmBuffer pcm)
                        {
                            done.TrySetResult(false);
                            return;
                        }
                        // AVSpeech on iOS 27 sends a single-frame terminator instead of
                        // a zero-length buffer, with and without the marker callback.
                        // Neither terminator is speech or evidence of a playable file.
                        if (pcm.FrameLength <= 1)
                        {
                            done.TrySetResult(audio.FrameCount > 0);
                            return;
                        }
                        bytesPerFrame = audio.Append(pcm);
                        sampleRate = pcm.Format.SampleRate;
                        bufferCount++;
                    }
                    catch (Exception exception) { done.TrySetException(exception); }
                }
            }

            // AVSpeech may finish an unspoken utterance without any buffer callback.
            // Ignore delayed events for earlier utterances; only a PCM end marker
            // can publish a non-empty render, never a cancellation or partial file.
            void OnFinished(object? sender, AVSpeechSynthesizerUteranceEventArgs e)
            {
                if (e.Utterance.Handle != utterance.Handle) return;
                lock (callbackGate)
                    if (audio.FrameCount == 0) done.TrySetResult(false);
            }
            void OnCanceled(object? sender, AVSpeechSynthesizerUteranceEventArgs e)
            {
                if (e.Utterance.Handle == utterance.Handle) done.TrySetResult(false);
            }

            _speech.DidFinishSpeechUtterance += OnFinished;
            _speech.DidCancelSpeechUtterance += OnCanceled;
            try
            {
                if (OperatingSystem.IsIOSVersionAtLeast(16))
                {
                    _speech.WriteUtterance(utterance, ReceiveBuffer, markers =>
                    {
                        if (!OperatingSystem.IsIOSVersionAtLeast(16)) return;
                        lock (callbackGate)
                        {
                            if (done.Task.IsCompleted) return;
                            foreach (var marker in markers)
                            {
                                if (marker.Mark != AVSpeechSynthesisMarkerMark.Word) continue;
                                var range = marker.TextRange;
                                if ((ulong)range.Location > int.MaxValue || (ulong)range.Length > int.MaxValue) continue;
                                rawMarkers.Add(((int)range.Location, (int)range.Length, (ulong)marker.ByteSampleOffset));
                            }
                        }
                    });
                }
                else _speech.WriteUtterance(utterance, ReceiveBuffer);

                var succeeded = await done.Task.WaitAsync(SynthesisTimeout, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!succeeded) return TtsResult.Failure("系统语音合成失败，请稍后重试。");
                // Keep filesystem work off the native audio callback. The temporary
                // directory can be purged separately from the persistent cache.
                Directory.CreateDirectory(_directory);
                audio.WriteWav(path);
            }
            catch
            {
                lock (callbackGate) done.TrySetCanceled();
                try { _speech.StopSpeaking(AVSpeechBoundary.Immediate); } catch { }
                try { File.Delete(path); } catch { }
                throw;
            }
            finally
            {
                _speech.DidFinishSpeechUtterance -= OnFinished;
                _speech.DidCancelSpeechUtterance -= OnCanceled;
            }

            // Apple does not specify how separate callbacks associate markers with
            // multiple buffers. Only a single non-empty buffer is unambiguous.
            IReadOnlyList<TtsTimingMarker>? timing = null;
            lock (callbackGate)
            {
                if (bufferCount == 1 && bytesPerFrame > 0 && sampleRate > 0
                    && rawMarkers.All(m => m.Offset % (ulong)bytesPerFrame == 0
                        && m.Offset / (ulong)bytesPerFrame < (ulong)audio.FrameCount))
                {
                    timing = rawMarkers.Select(m => new TtsTimingMarker(m.Start, m.Length,
                        m.Offset / (double)bytesPerFrame / sampleRate)).ToArray();
                }
            }
            return TtsResult.Success(path, "wav") with { TimingMarkers = timing };
        }
        catch (InvalidDataException)
        {
            return TtsResult.Failure("系统语音合成失败，请稍后重试。");
        }
        catch (TimeoutException)
        {
            return TtsResult.Failure("系统语音合成超时。");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsSupportedLanguage(AVSpeechSynthesisVoice voice) =>
        voice.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true
        || voice.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsExcludedVoice(AVSpeechSynthesisVoice voice)
    {
        if (OperatingSystem.IsIOSVersionAtLeast(17)
            && voice.VoiceTraits.HasFlag(AVSpeechSynthesisVoiceTraits.IsNoveltyVoice))
        {
            return true;
        }

        var identifier = voice.Identifier;
        return !string.IsNullOrEmpty(identifier)
            && (identifier.StartsWith("com.apple.eloquence.", StringComparison.OrdinalIgnoreCase)
                || identifier.StartsWith("com.apple.speech.synthesis.voice.", StringComparison.OrdinalIgnoreCase));
    }

    private static int LanguageSortRank(string? culture)
    {
        if (culture?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true) return 0;
        if (culture?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true) return 1;
        return 2;
    }

    private static int LocaleSortRank(string? culture)
    {
        if (string.Equals(culture, "zh-CN", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(culture, "zh-HK", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(culture, "zh-TW", StringComparison.OrdinalIgnoreCase)) return 2;
        if (culture?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true) return 3;
        if (string.Equals(culture, "en-US", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(culture, "en-GB", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(culture, "en-AU", StringComparison.OrdinalIgnoreCase)) return 2;
        if (culture?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true) return 3;
        return 4;
    }

    private static int MapQualityTier(AVSpeechSynthesisVoiceQuality quality) => (int)quality switch
    {
        >= 3 => 2, // Premium
        2 => 1,    // Enhanced
        _ => 0     // Default / Compact
    };

    private static AVSpeechSynthesisVoice[] GetCachedSpeechVoices(bool refresh = false)
    {
        lock (VoiceCacheGate)
        {
            if (!refresh && _cachedVoices is { Length: > 0 })
                return _cachedVoices;
        }
        var loaded = AVSpeechSynthesisVoice.GetSpeechVoices();
        lock (VoiceCacheGate)
        {
            _cachedVoices = loaded;
            return loaded;
        }
    }

    internal static AVSpeechSynthesisVoice? SelectVoice(string requested, string? text = null, string? language = null)
    {
        if (!string.IsNullOrWhiteSpace(requested)
            && !string.Equals(requested, TtsOptions.DefaultVoice, StringComparison.Ordinal))
        {
            var exact = AVSpeechSynthesisVoice.FromIdentifier(requested);
            if (exact is not null)
                return exact;
        }

        var all = GetCachedSpeechVoices();
        if (!string.IsNullOrWhiteSpace(requested)
            && !string.Equals(requested, TtsOptions.DefaultVoice, StringComparison.Ordinal))
        {
            // Desktop voices are edge-tts names such as zh-CN-XiaoxiaoNeural.
            // Pick the highest-quality installed voice for the matching locale.
            var parts = requested.Split('-');
            if (parts.Length >= 2)
            {
                var requestedLanguage = $"{parts[0]}-{parts[1]}";
                var bestForLocale = all
                    .Where(v => string.Equals(v.Language, requestedLanguage, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(v => IsExcludedVoice(v) ? 1 : 0)
                    .ThenByDescending(v => MapQualityTier(v.Quality))
                    .FirstOrDefault()
                    ?? AVSpeechSynthesisVoice.FromLanguage(requestedLanguage);
                if (bestForLocale is not null)
                    return bestForLocale;
            }
        }

        var effectiveLang = TtsLanguageDetector.NormalizeTag(language);
        if (effectiveLang.Length == 0)
            effectiveLang = TtsLanguageDetector.DetectFromText(text);

        if (effectiveLang.Length > 0)
        {
            var primary = TtsLanguageDetector.GetPrimarySubtag(effectiveLang);
            var matched = all
                .Where(v => string.Equals(v.Language, effectiveLang, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(TtsLanguageDetector.GetPrimarySubtag(v.Language), primary, StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => IsExcludedVoice(v) ? 1 : 0)
                .ThenBy(v => string.Equals(v.Language, effectiveLang, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenByDescending(v => MapQualityTier(v.Quality))
                .ThenBy(v => LocaleSortRank(v.Language))
                .FirstOrDefault()
                ?? AVSpeechSynthesisVoice.FromLanguage(effectiveLang)
                ?? (primary.Length > 0 ? AVSpeechSynthesisVoice.FromLanguage(primary) : null);
            if (matched is not null)
                return matched;
        }

        return all
            .Where(v => v.Language?.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(v => IsExcludedVoice(v) ? 1 : 0)
            .ThenByDescending(v => MapQualityTier(v.Quality))
            .FirstOrDefault()
            ?? AVSpeechSynthesisVoice.FromLanguage("zh-CN")
            ?? AVSpeechSynthesisVoice.FromLanguage("zh-TW")
            ?? all.FirstOrDefault();
    }

    internal static float MapRate(int ratePercent)
    {
        var multiplier = Math.Clamp(1f + ratePercent / 100f, 0.5f, 2f);
        var defaultRate = AVSpeechUtterance.DefaultSpeechRate;
        var mapped = multiplier <= 1f
            ? defaultRate * (0.55f + 0.45f * multiplier)
            : defaultRate + (AVSpeechUtterance.MaximumSpeechRate - defaultRate) * ((multiplier - 1f) * 0.52f);
        return Math.Clamp(
            mapped,
            AVSpeechUtterance.MinimumSpeechRate,
            AVSpeechUtterance.MaximumSpeechRate);
    }

    internal static double SentencePostDelaySeconds(int ratePercent)
    {
        var speed = Math.Clamp(1.0 + ratePercent / 100.0, 0.5, 2.0);
        return Math.Clamp(0.18 / speed, 0.05, 0.40);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _speech.StopSpeaking(AVSpeechBoundary.Immediate);
        _speech.Dispose();
        _gate.Dispose();
    }

    /// <summary>
    /// Accumulates AVSpeechSynthesizer PCM buffers into 16-bit mono samples and
    /// writes a canonical RIFF/WAVE file. The synthesizer emits float buffers
    /// on current iOS versions, but all common formats are accepted.
    /// </summary>
    private sealed class PcmCollector
    {
        private readonly MemoryStream _samples = new();
        private readonly BinaryWriter _writer;
        private int _sampleRate;
        private int _frameCount;

        public PcmCollector()
        {
            _writer = new BinaryWriter(_samples);
        }

        public long FrameCount => _frameCount;

        public int Append(AVAudioPcmBuffer buffer)
        {
            var format = buffer.Format;
            var frames = checked((int)buffer.FrameLength);
            var channels = checked((int)format.ChannelCount);
            var rate = checked((int)Math.Round(format.SampleRate));
            if (channels <= 0 || rate <= 0 || (_sampleRate != 0 && _sampleRate != rate))
                throw new InvalidDataException();
            _sampleRate = rate;
            var sampleBytes = format.CommonFormat switch
            {
                AVAudioCommonFormat.PCMInt16 => 2,
                AVAudioCommonFormat.PCMInt32 or AVAudioCommonFormat.PCMFloat32 => 4,
                AVAudioCommonFormat.PCMFloat64 => 8,
                _ => throw new InvalidDataException(),
            };
            var interleaved = format.Interleaved;
            var samples = checked(interleaved ? frames * channels : frames);
            var mixed = new float[frames];
            // ChannelData pointers already include the channel offset for interleaved
            // audio, and FloatChannelData is nil for Float64. Copy from the start of
            // each underlying AudioBuffer instead, within its declared byte count.
            using var buffers = buffer.AudioBufferList;
            if (buffers.Count != (interleaved ? 1 : channels)) throw new InvalidDataException();
            for (var channel = 0; channel < channels; channel++)
            {
                var source = buffers[interleaved ? 0 : channel];
                if (source.Data == IntPtr.Zero || source.DataByteSize < checked(samples * sampleBytes))
                    throw new InvalidDataException();
                ReadChannel(source.Data, format, channel, interleaved, samples, mixed, channels);
            }

            for (var frame = 0; frame < frames; frame++)
            {
                var value = Math.Clamp(mixed[frame] / channels, -1f, 1f);
                _writer.Write((short)MathF.Round(value * short.MaxValue));
            }

            _frameCount += frames;
            return checked(sampleBytes * (interleaved ? channels : 1));
        }

        private static void ReadChannel(
            IntPtr pointer,
            AVAudioFormat format,
            int channel,
            bool interleaved,
            int sampleCount,
            float[] mixed,
            int channels)
        {
            switch (format.CommonFormat)
            {
                case AVAudioCommonFormat.PCMInt16:
                {
                    var samples = new short[sampleCount];
                    Marshal.Copy(pointer, samples, 0, sampleCount);
                    for (var frame = 0; frame < mixed.Length; frame++)
                    {
                        var index = interleaved ? frame * channels + channel : frame;
                        mixed[frame] += samples[index] / (float)short.MaxValue;
                    }

                    break;
                }
                case AVAudioCommonFormat.PCMInt32:
                {
                    var samples = new int[sampleCount];
                    Marshal.Copy(pointer, samples, 0, sampleCount);
                    for (var frame = 0; frame < mixed.Length; frame++)
                    {
                        var index = interleaved ? frame * channels + channel : frame;
                        mixed[frame] += samples[index] / 2147483648f;
                    }

                    break;
                }
                case AVAudioCommonFormat.PCMFloat64:
                {
                    var samples = new double[sampleCount];
                    Marshal.Copy(pointer, samples, 0, sampleCount);
                    for (var frame = 0; frame < mixed.Length; frame++)
                    {
                        var index = interleaved ? frame * channels + channel : frame;
                        mixed[frame] += (float)samples[index];
                    }

                    break;
                }
                default:
                {
                    var samples = new float[sampleCount];
                    Marshal.Copy(pointer, samples, 0, sampleCount);
                    for (var frame = 0; frame < mixed.Length; frame++)
                    {
                        var index = interleaved ? frame * channels + channel : frame;
                        mixed[frame] += samples[index];
                    }

                    break;
                }
            }
        }

        public void WriteWav(string path)
        {
            if (_frameCount == 0 || _sampleRate == 0)
                throw new InvalidDataException();

            var dataLength = checked((int)_samples.Length);
            using var file = File.Create(path);
            using var writer = new BinaryWriter(file);
            const short channels = 1;
            const short bitsPerSample = 16;

            writer.Write("RIFF"u8.ToArray());
            writer.Write(36 + dataLength);
            writer.Write("WAVE"u8.ToArray());
            writer.Write("fmt "u8.ToArray());
            writer.Write(16);
            writer.Write((short)1); // PCM
            writer.Write(channels);
            writer.Write(_sampleRate);
            writer.Write(_sampleRate * channels * bitsPerSample / 8);
            writer.Write((short)(channels * bitsPerSample / 8));
            writer.Write(bitsPerSample);
            writer.Write("data"u8.ToArray());
            writer.Write(dataLength);
            _samples.Position = 0;
            _samples.CopyTo(file);
            writer.Flush();
        }
    }
}
