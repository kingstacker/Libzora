namespace Libzora.Core;

/// <summary>
/// Reports network connectivity to the TTS queue and service so offline devices
/// skip remote synthesis requests while still playing locally cached audio.
/// </summary>
public interface ITtsNetworkMonitor
{
    bool IsOnline { get; }
    event Action<bool>? NetworkAvailabilityChanged;
}
