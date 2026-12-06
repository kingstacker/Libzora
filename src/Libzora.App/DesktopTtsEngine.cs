using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>Desktop-only selector around the platform engine and Fish Audio.</summary>
internal sealed class DesktopTtsEngine(
    ITtsEngine platform,
    FishAudioTtsEngine fish,
    Func<bool>? networkEnabled = null) : ITtsEngine, ITtsEngineCapabilities, ISsmlTtsEngine, ITtsModelPackageHost
{
    public const string OnlineDisabledMessage = "已禁用联网功能，无法使用在线语音。";

    public bool FishSelected { get; set; }
    public string PlatformId => platform.Id;
    private ITtsEngine Current => FishSelected ? fish : platform;
    private bool IsOnlineEngine(string? providerId) =>
        string.Equals(providerId, FishAudioTtsEngine.ProviderId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(providerId, TtsSettings.DefaultProvider, StringComparison.OrdinalIgnoreCase);
    private bool IsCurrentOnlineDisabled => IsOnlineEngine(Id) && networkEnabled?.Invoke() == false;

    public string Id => Current.Id;
    public bool IsAvailable => !IsCurrentOnlineDisabled && Current.IsAvailable;
    public bool SupportsSsml => Current is ISsmlTtsEngine && Current is ITtsEngineCapabilities { SupportsSsml: true };
    public int MaxCharactersPerRequest => TtsEngineAdapter.GetMaxCharactersPerRequest(Current, 1000);
    public bool IsNetworkEngine => TtsEngineAdapter.IsNetworkEngine(Current);
    public TtsEnginePausePolicy PausePolicy
        => (Current as ITtsEngineCapabilities)?.PausePolicy ?? TtsPauseCalculator.GetEnginePolicy(Current.Id);

    public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        if (IsCurrentOnlineDisabled)
        {
            return Task.FromResult(new TtsAvailability(
                false,
                FishSelected ? FishAudioTtsEngine.NetworkDisabledMessage : OnlineDisabledMessage));
        }
        return Current.CheckAvailabilityAsync(cancellationToken);
    }

    public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default) => Current.GetVoicesAsync(cancellationToken);

    public Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
    {
        var useFish = string.Equals(options.Provider, FishAudioTtsEngine.ProviderId, StringComparison.OrdinalIgnoreCase);
        if (IsOnlineEngine(options.Provider) && networkEnabled?.Invoke() == false)
        {
            return Task.FromResult(TtsResult.Failure(
                useFish ? FishAudioTtsEngine.NetworkDisabledMessage : OnlineDisabledMessage));
        }
        return (useFish ? fish : platform).SynthesizeAsync(text, options, cancellationToken);
    }

    public Task<TtsResult> SynthesizeSsmlAsync(string ssml, TtsOptions options, CancellationToken cancellationToken = default)
    {
        var useFish = string.Equals(options.Provider, FishAudioTtsEngine.ProviderId, StringComparison.OrdinalIgnoreCase);
        if (IsOnlineEngine(options.Provider) && networkEnabled?.Invoke() == false)
        {
            return Task.FromResult(TtsResult.Failure(
                useFish ? FishAudioTtsEngine.NetworkDisabledMessage : OnlineDisabledMessage));
        }
        var target = useFish ? (ITtsEngine)fish : platform;
        return target is ISsmlTtsEngine ssmlEngine
            ? ssmlEngine.SynthesizeSsmlAsync(ssml, options, cancellationToken)
            : target.SynthesizeAsync(ssml, options, cancellationToken);
    }

    public void UnloadModelPackage(string packageId)
        => (platform as ITtsModelPackageHost)?.UnloadModelPackage(packageId);

    public void Dispose() { fish.Dispose(); platform.Dispose(); }
}

internal sealed class DesktopTtsEnvironment(
    DesktopTtsEngine engine,
    ITtsEnvironmentSetup? platform,
    Func<bool>? networkEnabled = null) : ITtsEnvironmentSetup
{
    public Task<TtsSetupResult> EnsureReadyAsync(IProgress<TtsSetupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (engine.FishSelected || platform is null)
            return Task.FromResult(new TtsSetupResult(true, "TTS 环境已就绪。"));
        if (networkEnabled?.Invoke() == false)
            return Task.FromResult(new TtsSetupResult(false, "已禁用联网功能，无法准备在线语音环境。"));
        return platform.EnsureReadyAsync(progress, cancellationToken);
    }
}
