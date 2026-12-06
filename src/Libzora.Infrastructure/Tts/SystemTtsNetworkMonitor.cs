using System.Net.NetworkInformation;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Combines OS network interface availability with the user's app-level
/// network toggle so online TTS requests pause offline and recover cleanly.
/// </summary>
public sealed class SystemTtsNetworkMonitor : ITtsNetworkMonitor, IDisposable
{
    private readonly Func<bool>? _networkEnabled;
    private bool _subscribed;
    private bool _disposed;

    public SystemTtsNetworkMonitor(Func<bool>? networkEnabled = null)
    {
        _networkEnabled = networkEnabled;
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            _subscribed = true;
        }
        catch
        {
            // Minimal environments or sandboxes may not expose network change events.
        }
    }

    public event Action<bool>? NetworkAvailabilityChanged;

    public bool IsOnline
    {
        get
        {
            if (_disposed) return false;
            if (_networkEnabled?.Invoke() == false) return false;
            return SafeGetIsNetworkAvailable();
        }
    }

    public void NotifyPolicyChanged()
    {
        if (!_disposed)
            NetworkAvailabilityChanged?.Invoke(IsOnline);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!_disposed)
            NetworkAvailabilityChanged?.Invoke(IsOnline);
    }

    private static bool SafeGetIsNetworkAvailable()
    {
        try
        {
            return NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subscribed)
        {
            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; }
            catch { }
            _subscribed = false;
        }
    }
}
