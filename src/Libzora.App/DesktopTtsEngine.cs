using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>Desktop-only selector around the platform engine and Fish Audio.</summary>
internal sealed class DesktopTtsEngine(ITtsEngine platform, FishAudioTtsEngine fish) : ITtsEngine
{
    public bool FishSelected { get; set; }
    public string PlatformId => platform.Id;
    private ITtsEngine Current => FishSelected ? fish : platform;
    public string Id => Current.Id;
    public bool IsAvailable => Current.IsAvailable;
    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) => Current.CheckAvailabilityAsync(cancellationToken);
    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Current.GetVoicesAsync(cancellationToken);
    public Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        => (options.Provider == FishAudioTtsEngine.ProviderId ? fish : platform).SynthesizeAsync(text, options, cancellationToken);
    public void Dispose() { fish.Dispose(); platform.Dispose(); }
}

internal sealed class DesktopTtsEnvironment(DesktopTtsEngine engine, ITtsEnvironmentSetup? platform) : ITtsEnvironmentSetup
{
    public Task<TtsSetupResult> EnsureReadyAsync(IProgress<TtsSetupProgress>? progress = null, CancellationToken cancellationToken = default)
        => engine.FishSelected || platform is null
            ? Task.FromResult(new TtsSetupResult(true, "TTS 环境已就绪。"))
            : platform.EnsureReadyAsync(progress, cancellationToken);
}
