namespace Libzora.Core;

/// <summary>
/// States exposed by the TTS service. Chapter navigation is kept as a
/// separate transient state so the UI can explain why playback is waiting.
/// </summary>
public enum TtsPlaybackState
{
    Stopped,
    Generating,
    Playing,
    Paused,
    Error,
    AdvancingChapter,
}

/// <summary>Options that affect the generated audio and its cache key.</summary>
public sealed record TtsOptions
{
    public const string DefaultProvider = "edge-tts";
    public const string DefaultAudioFormat = "mp3";
    public const string DefaultVoice = "zh-CN-XiaoxiaoNeural";

    public string Provider { get; init; } = DefaultProvider;
    public string Model { get; init; } = string.Empty;
    public string Voice { get; init; } = DefaultVoice;
    public string Language { get; init; } = string.Empty;
    public string AudioFormat { get; init; } = DefaultAudioFormat;
    public int SampleRate { get; init; }
    public int RatePercent { get; init; }
    public int VolumePercent { get; init; }
    public int PitchHz { get; init; }
    public bool SpeedHandledLocally { get; init; }
    public double LocalPlaybackSpeed { get; init; } = 1.0;

    public static TtsOptions Normalize(TtsOptions? options)
    {
        options ??= new TtsOptions();
        var audioFormat = string.IsNullOrWhiteSpace(options.AudioFormat)
            ? DefaultAudioFormat
            : options.AudioFormat.Trim().ToLowerInvariant();
        if (audioFormat is not ("mp3" or "wav" or "ogg" or "opus"))
            audioFormat = DefaultAudioFormat;
        var localSpeed = double.IsFinite(options.LocalPlaybackSpeed)
            ? Math.Clamp(options.LocalPlaybackSpeed, 0.5, 2.0)
            : 1.0;
        return new TtsOptions
        {
            Provider = string.IsNullOrWhiteSpace(options.Provider)
                ? DefaultProvider
                : options.Provider.Trim().ToLowerInvariant(),
            Model = string.Equals(options.Provider?.Trim(), "fish-audio", StringComparison.OrdinalIgnoreCase)
                ? FishAudioModelCatalog.Normalize(options.Model)
                : options.Model?.Trim() ?? string.Empty,
            Voice = string.IsNullOrWhiteSpace(options.Voice)
                ? DefaultVoice
                : options.Voice.Trim(),
            Language = TtsLanguageDetector.NormalizeTag(options.Language),
            AudioFormat = audioFormat,
            SampleRate = options.SampleRate <= 0
                ? 0
                : Math.Clamp(options.SampleRate, 8000, 48000),
            RatePercent = Math.Clamp(options.RatePercent, -50, 100),
            VolumePercent = Math.Clamp(options.VolumePercent, -100, 100),
            PitchHz = Math.Clamp(options.PitchHz, -100, 100),
            SpeedHandledLocally = options.SpeedHandledLocally,
            LocalPlaybackSpeed = localSpeed,
        };
    }

    public string RateArgument => SignedPercent(RatePercent);
    public string VolumeArgument => SignedPercent(VolumePercent);
    public string PitchArgument => $"{(PitchHz >= 0 ? "+" : string.Empty)}{PitchHz}Hz";

    private static string SignedPercent(int value)
        => $"{(value >= 0 ? "+" : string.Empty)}{value}%";
}

/// <summary>
/// User-facing settings. Speed is a multiplier because that is easier to
/// understand in the reader UI; it is converted to edge-tts' relative rate
/// argument when a request is made.
/// </summary>
public sealed class TtsSettings
{
    public const string DefaultProvider = TtsOptions.DefaultProvider;

    public string Provider { get; set; } = DefaultProvider;
    public string Model { get; set; } = string.Empty;
    public string Voice { get; set; } = TtsOptions.DefaultVoice;
    /// <summary>
    /// Culture of the selected voice, when the engine exposes it. Used to pick
    /// a matching preview sentence (for example an English system voice).
    /// </summary>
    public string VoiceCulture { get; set; } = string.Empty;
    public string AudioFormat { get; set; } = TtsOptions.DefaultAudioFormat;
    public int SampleRate { get; set; }
    public double Speed { get; set; } = 1.0;
    public int Volume { get; set; } = 100;
    public int Pitch { get; set; }
    public bool AutoAdvance { get; set; } = true;
    public bool SystemMediaControls { get; set; } = true;
    /// <summary>
    /// When false, the local voice picker shows a short recommended list.
    /// This is deliberately not applied to online providers.
    /// </summary>
    public bool ShowAllVoices { get; set; }
    public int MaxCharactersPerRequest { get; set; } = 420;
    public int PrefetchCount { get; set; } = 2;

    /// <summary>
    /// Legacy property kept for source/settings compatibility with the
    /// earlier Windows-only prototype. New code should use <see cref="Voice"/>.
    /// </summary>
    public string MicrosoftVoice
    {
        get => Voice;
        set => Voice = value;
    }

    public TtsSettings Clone() => Normalize(this);

    public TtsOptions ToOptions()
    {
        var normalized = Normalize(this);
        return TtsOptions.Normalize(new TtsOptions
        {
            Provider = normalized.Provider,
            Model = normalized.Model,
            Voice = normalized.Voice,
            AudioFormat = normalized.AudioFormat,
            SampleRate = normalized.SampleRate,
            RatePercent = (int)Math.Round((normalized.Speed - 1.0) * 100.0),
            VolumePercent = normalized.Volume - 100,
            PitchHz = normalized.Pitch,
        });
    }

    public static TtsSettings Normalize(TtsSettings? settings)
    {
        settings ??= new TtsSettings();
        var voice = string.IsNullOrWhiteSpace(settings.Voice)
            ? TtsOptions.DefaultVoice
            : settings.Voice.Trim();
        var speed = double.IsFinite(settings.Speed)
            ? Math.Clamp(settings.Speed, 0.5, 2.0)
            : 1.0;

        return new TtsSettings
        {
            Provider = DefaultProvider,
            Model = settings.Model?.Trim() ?? string.Empty,
            Voice = voice,
            VoiceCulture = settings.VoiceCulture?.Trim() ?? string.Empty,
            AudioFormat = TtsOptions.Normalize(new TtsOptions
            {
                AudioFormat = settings.AudioFormat
            }).AudioFormat,
            SampleRate = settings.SampleRate <= 0
                ? 0
                : Math.Clamp(settings.SampleRate, 8000, 48000),
            Speed = speed,
            Volume = Math.Clamp(settings.Volume, 0, 200),
            Pitch = Math.Clamp(settings.Pitch, -100, 100),
            AutoAdvance = settings.AutoAdvance,
            SystemMediaControls = settings.SystemMediaControls,
            ShowAllVoices = settings.ShowAllVoices,
            MaxCharactersPerRequest = Math.Clamp(
                settings.MaxCharactersPerRequest,
                120,
                1200),
            PrefetchCount = Math.Clamp(settings.PrefetchCount, 0, 4),
        };
    }
}

public sealed record TtsVoiceInfo(string Id, string Name, string? Culture = null)
{
    /// <summary>0 = Standard, 1 = Enhanced, 2 = Premium.</summary>
    public int QualityTier { get; init; }
}

/// <summary>
/// The result of one engine request. Successful engine results normally point
/// at a temporary file; the playback queue moves that file into the cache.
/// </summary>
public sealed record TtsResult(
    bool IsSuccess,
    string? AudioPath,
    string Format,
    string? ErrorMessage = null,
    bool FromCache = false,
    IReadOnlyList<TtsTimingMarker>? TimingMarkers = null,
    IReadOnlyList<TtsTimingMarker>? WordTimingMarkers = null,
    bool IsTransientFailure = false)
{
    public static TtsResult Success(
        string audioPath,
        string format = "mp3",
        bool fromCache = false)
        => new(true, audioPath, format, null, fromCache);

    public static TtsResult Failure(string message)
        => new(false, null, string.Empty, message);

    public static TtsResult TransientFailure(string message)
        => new(false, null, string.Empty, message, IsTransientFailure: true);
}

/// <summary>A spoken UTF-16 range and its start time within the rendered audio.</summary>
public sealed record TtsTimingMarker(int Start, int Length, double Seconds);

/// <summary>Optional playback clock, measured against the current audio file.</summary>
public interface ITtsPlaybackClock
{
    bool TryGetPosition(out TimeSpan position);
    bool TryGetDuration(out TimeSpan duration)
    {
        duration = default;
        return false;
    }
}

public sealed record TtsAvailability(
    bool IsAvailable,
    string Message,
    string? ExecutablePath = null,
    string? Version = null);

/// <summary>Progress reported while the app prepares its TTS dependencies.</summary>
public sealed record TtsSetupProgress(
    string Message,
    bool IsIndeterminate = true,
    double? Percentage = null);

/// <summary>Result of the automatic TTS dependency setup.</summary>
public sealed record TtsSetupResult(
    bool IsSuccess,
    string Message,
    bool ChangedSystem = false);

/// <summary>
/// Installs or repairs the local dependencies required by a TTS engine and
/// audio output. The UI only sees this abstraction; it does not know how a
/// platform package manager works.
/// </summary>
public interface ITtsEnvironmentSetup
{
    Task<TtsSetupResult> EnsureReadyAsync(
        IProgress<TtsSetupProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ITtsEngine : IDisposable
{
    string Id { get; }

    /// <summary>Fast local check; use CheckAvailabilityAsync for diagnostics.</summary>
    bool IsAvailable { get; }

    Task<TtsAvailability> CheckAvailabilityAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(
        CancellationToken cancellationToken = default);

    Task<TtsResult> SynthesizeAsync(
        string text,
        TtsOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>One item that can be prefetched or played by the queue.</summary>
public sealed record TtsQueueItem(
    string BookKey,
    string ChapterKey,
    TtsTextSegment Segment,
    TtsOptions Options);

/// <summary>One text range sent to the TTS engine.</summary>
public readonly record struct TtsTextSegment(int Start, int Length, string Text)
{
    public int End => Start + Length;
}

/// <summary>Optional capabilities exposed by a TTS engine for SSML, chunk sizing, and network/pause policy.</summary>
public interface ITtsEngineCapabilities
{
    bool SupportsSsml { get; }
    int MaxCharactersPerRequest { get; }
    bool IsNetworkEngine { get; }
    TtsEnginePausePolicy PausePolicy { get; }
}

/// <summary>Optional SSML synthesis path when <see cref="ITtsEngineCapabilities.SupportsSsml"/> is true.</summary>
public interface ISsmlTtsEngine
{
    Task<TtsResult> SynthesizeSsmlAsync(
        string ssml,
        TtsOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>Optional native speech playback with a current UTF-16 text position.</summary>
public interface ITtsLiveSpeechPlayer
{
    Task SpeakAsync(string text, TtsOptions options, CancellationToken cancellationToken = default);
    bool TryGetSpeechPosition(out int offset);
    void PrepareNext(string text, TtsOptions options) { }

    Task SpeakAsync(string text, TtsOptions options, TimeSpan trailingPause, CancellationToken cancellationToken = default)
        => SpeakAsync(text, options, cancellationToken);

    void PrepareNext(string text, TtsOptions options, TimeSpan trailingPause)
        => PrepareNext(text, options);
}

/// <summary>Optional look-ahead audio preloader to eliminate cold-start gaps between files.</summary>
public interface ITtsAudioPreloader
{
    void PrepareNextAudio(string audioPath);
    void ClearPreparedAudio() { }
}

/// <summary>Optional audio player capability that appends exact-format trailing silence after an audio file.</summary>
public interface ITtsAudioPausePlayer
{
    Task PlayWithPauseAsync(
        string audioPath,
        TimeSpan trailingPause,
        CancellationToken cancellationToken = default);
}

/// <summary>Optional notifications raised when the platform audio session pauses or resumes externally.</summary>
public interface ITtsExternalPlaybackObserver
{
    event Action<bool>? ExternalPauseStateChanged;
}

/// <summary>Audio output is deliberately separate from the TTS engine.</summary>
public interface ITtsAudioPlayer : IDisposable
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    bool IsPaused { get; }

    Task PlayAsync(
        string audioPath,
        CancellationToken cancellationToken = default);

    void Pause();
    void Resume();
    void Stop();
}

/// <summary>Optional hook for unloading cached neural model packages before deleting their files.</summary>
public interface ITtsModelPackageHost
{
    void UnloadModelPackage(string packageId);
}

public sealed record TtsCacheStatistics(int FileCount, long TotalBytes);

public enum TtsCacheEntryStatus
{
    Generating = 0,
    Ready = 1,
    Failed = 2,
}

public sealed record TtsCacheEntryMetadata(
    string CacheKey,
    string BookKey,
    string ChapterKey,
    string RelativePath,
    string Provider,
    string Model,
    string Voice,
    string Language,
    string AudioFormat,
    int TextLength,
    long FileSize,
    TtsCacheEntryStatus Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastAccessedAtUtc);

public sealed record TtsCacheMetricsSnapshot(
    long TotalRequests,
    long CacheHits,
    long TotalGeneratedCharacters,
    long CacheTotalBytes,
    int CacheFileCount,
    long DownloadFailures,
    long PrefetchSuccesses,
    long CancelledBySeek)
{
    public double CacheHitRate => TotalRequests <= 0 ? 0.0 : (double)CacheHits / TotalRequests;
}

public sealed record TtsPlaybackCheckpoint(
    string BookKey,
    string ChapterKey,
    int TextOffset,
    int SegmentIndex,
    DateTimeOffset UpdatedAtUtc);
