using System.Net;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record OfficialCloudChangeSignal(
    long Seq,
    long SyncGeneration,
    string? SourceDeviceId,
    string Reason);

/// <summary>
/// Maintains one authenticated SSE stream to <c>/api/cloud-sync/events</c> while
/// Official Cloud automatic sync is active, waking local sync within ~1 second
/// when another device publishes a new snapshot or resets cloud generation.
/// </summary>
public sealed class OfficialCloudChangeListener : IDisposable
{
    private static readonly TimeSpan[] BackoffSteps =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60)
    ];

    private readonly AccountService _accounts;
    private readonly Action<OfficialCloudChangeSignal> _onRemoteChange;
    private readonly Action? _onReconnected;
    private readonly Func<AccountChangeScope, Uri, CancellationToken, Task<HttpResponseMessage>>? _openStreamOverride;
    private readonly object _lock = new();
    private CancellationTokenSource? _runCts;
    private AccountChangeScope? _activeScope;
    private string _activeDeviceId = string.Empty;
    private bool _profileOnly;
    private volatile bool _isConnected;
    private bool _disposed;
    private CancellationTokenRegistration _serviceDisposal;

    public OfficialCloudChangeListener(
        AccountService accounts,
        Action<OfficialCloudChangeSignal> onRemoteChange,
        Action? onReconnected = null)
        : this(accounts, onRemoteChange, null, onReconnected)
    {
    }

    internal OfficialCloudChangeListener(
        AccountService accounts,
        Action<OfficialCloudChangeSignal> onRemoteChange,
        Func<AccountChangeScope, Uri, CancellationToken, Task<HttpResponseMessage>>? openStreamOverride,
        Action? onReconnected = null)
    {
        _accounts = accounts;
        _onRemoteChange = onRemoteChange;
        _onReconnected = onReconnected;
        _openStreamOverride = openStreamOverride;
        _accounts.StatusChanged += OnAccountStatusChanged;
        _serviceDisposal = _accounts.DisposalToken.Register(Dispose);
    }

    public static bool IsAvailable(AccountService accounts) => accounts.OfficialCloudProductConfigured;

    public bool IsActive
    {
        get { lock (_lock) return !_disposed && _runCts is not null; }
    }

    /// <summary>True while an authenticated SSE stream is actively open and receiving events.</summary>
    public bool IsConnected => IsActive && _isConnected;

    public void Configure(bool active, AccountChangeScope? scope, string? localDeviceId, bool profileOnly = false)
    {
        CancellationTokenSource? previous = null;
        CancellationTokenSource? next = null;
        var normalizedDeviceId = NormalizeDeviceId(localDeviceId);
        lock (_lock)
        {
            if (_disposed) return;
            if (!active || scope is null || scope.Region != AccountRegion.International || (!profileOnly && !_accounts.OfficialCloudProductConfigured))
            {
                if (_runCts is null) return;
                previous = _runCts;
                _runCts = null;
                _activeScope = null;
                _activeDeviceId = string.Empty;
            }
            else if (_runCts is not null && _activeScope == scope && _profileOnly == profileOnly && string.Equals(_activeDeviceId, normalizedDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            else
            {
                previous = _runCts;
                next = new CancellationTokenSource();
                _runCts = next;
                _activeScope = scope;
                _profileOnly = profileOnly;
                _activeDeviceId = normalizedDeviceId;
            }
        }

        if (previous is not null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }
        if (next is not null && scope is not null)
            _ = Task.Run(() => RunLoopAsync(scope, normalizedDeviceId, next, profileOnly));
    }

    private void OnAccountStatusChanged(object? sender, AccountStatus status)
    {
        CancellationTokenSource? toCancel = null;
        lock (_lock)
        {
            if (_disposed || _runCts is null || _activeScope is not { } scope) return;
            var matches = status.IsLoggedIn
                && !status.RequiresDataRestart
                && status.Region == scope.Region
                && status.User?.Id == scope.AccountId
                && string.Equals(status.ServerUrl, scope.ServerUrl, StringComparison.Ordinal)
                && status.SessionGeneration == scope.SessionGeneration;
            if (matches) return;
            toCancel = _runCts;
            _runCts = null;
            _activeScope = null;
            _activeDeviceId = string.Empty;
        }
        if (toCancel is not null)
            _ = Task.Run(() =>
            {
                try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
                toCancel.Dispose();
            });
    }

    private async Task RunLoopAsync(AccountChangeScope scope, string localDeviceId, CancellationTokenSource owner, bool profileOnly)
    {
        CancellationToken token;
        try { token = owner.Token; } catch (ObjectDisposedException) { return; }
        var origin = profileOnly ? AccountValidation.ServerUri(scope.ServerUrl) : new Uri(OfficialCloudEndpoints.Control(_accounts.OfficialCloudUsesSandbox) + "/");
        var attempt = 0;
        var hadConnected = false;

        try
        {
            var localAccountDeviceId = await TryGetLocalAccountDeviceIdAsync(token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                var connectedAt = DateTimeOffset.UtcNow;
                var stopLoop = false;
                try
                {
                    if (string.IsNullOrEmpty(localAccountDeviceId))
                        localAccountDeviceId = await TryGetLocalAccountDeviceIdAsync(token).ConfigureAwait(false);
                    using var response = _openStreamOverride is not null
                        ? await _openStreamOverride(scope, origin, token).ConfigureAwait(false)
                        : await _accounts.OpenOfficialCloudEventsAsync(scope, origin, token, profileOnly).ConfigureAwait(false);

                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                    {
                        stopLoop = true;
                        break;
                    }

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        connectedAt = DateTimeOffset.UtcNow;
                        // A clean EOF also leaves a gap in the event stream.
                        var wasReconnect = hadConnected;
                        hadConnected = true;
                        attempt = 0;
                        _isConnected = true;
                        // Re-read the account only after subscribing, closing the login/open race.
                        // A profile-only stream must never trigger library synchronization.
                        if (profileOnly) _onRemoteChange(new OfficialCloudChangeSignal(0, 0, null, "profile-ready"));
                        else if (wasReconnect)
                        {
                            try { _onReconnected?.Invoke(); }
                            catch { }
                        }
                        try
                        {
                            await ReadStreamAsync(response, localDeviceId, localAccountDeviceId, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            _isConnected = false;
                        }
                    }
                    else
                    {
                        attempt = Math.Min(attempt + 1, BackoffSteps.Length - 1);
                    }
                }
                catch (SyncAuthExpiredException)
                {
                    stopLoop = true;
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    attempt = Math.Min(attempt + 1, BackoffSteps.Length - 1);
                }
                finally
                {
                    _isConnected = false;
                }

                if (stopLoop || token.IsCancellationRequested) break;

                // Clean EOF after a healthy stream (e.g. server ~10-minute session rotation) reconnects
                // promptly with randomized jitter to prevent synchronized reconnect storms on restarts.
                var delay = attempt == 0 && DateTimeOffset.UtcNow - connectedAt >= TimeSpan.FromSeconds(30)
                    ? TimeSpan.FromMilliseconds(Random.Shared.Next(1000, 3501))
                    : AddJitter(BackoffSteps[Math.Clamp(attempt, 0, BackoffSteps.Length - 1)]);
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            _isConnected = false;
            lock (_lock)
            {
                if (ReferenceEquals(_runCts, owner))
                {
                    _runCts = null;
                    _activeScope = null;
                    _activeDeviceId = string.Empty;
                    owner.Dispose();
                }
            }
        }
    }

    private static TimeSpan AddJitter(TimeSpan baseDelay)
    {
        var ms = baseDelay.TotalMilliseconds;
        var factor = 0.75 + Random.Shared.NextDouble() * 0.5;
        return TimeSpan.FromMilliseconds(Math.Max(500, ms * factor));
    }

    private async Task<string> TryGetLocalAccountDeviceIdAsync(CancellationToken token)
    {
        try
        {
            var device = await _accounts.GetDeviceAsync(token).ConfigureAwait(false);
            return device.DeviceId == Guid.Empty ? string.Empty : device.DeviceId.ToString("N");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return string.Empty;
        }
    }

    private async Task ReadStreamAsync(HttpResponseMessage response, string localDeviceId, string localAccountDeviceId, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? eventName = null;
        var dataBuilder = new StringBuilder();
        while (!token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (string.Equals(eventName, "change", StringComparison.Ordinal) && dataBuilder.Length > 0)
                    HandleChangePayload(dataBuilder.ToString(), localDeviceId, localAccountDeviceId);
                eventName = null;
                dataBuilder.Clear();
                continue;
            }
            if (line[0] == ':') continue;
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataBuilder.Length > 0) dataBuilder.Append('\n');
                dataBuilder.Append(line["data:".Length..].Trim());
            }
        }
    }

    private void HandleChangePayload(string json, string localDeviceId, string localAccountDeviceId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var seq = root.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var s) ? s : 0L;
            var gen = root.TryGetProperty("syncGeneration", out var genEl) && genEl.TryGetInt64(out var g) ? g : 0L;
            var source = root.TryGetProperty("sourceDeviceId", out var devEl) && devEl.ValueKind == JsonValueKind.String
                ? NormalizeDeviceId(devEl.GetString())
                : null;
            var reason = root.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                ? reasonEl.GetString() ?? "snapshot"
                : "snapshot";

            if (string.Equals(reason, "snapshot", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(source)
                && !string.IsNullOrEmpty(localDeviceId)
                && string.Equals(source, localDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(reason, "avatar", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(source)
                && ((!string.IsNullOrEmpty(localAccountDeviceId) && string.Equals(source, localAccountDeviceId, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(localDeviceId) && string.Equals(source, localDeviceId, StringComparison.OrdinalIgnoreCase))))
            {
                return;
            }

            _onRemoteChange(new OfficialCloudChangeSignal(seq, gen, source, reason));
        }
        catch (JsonException)
        {
        }
    }

    internal static string NormalizeDeviceId(string? deviceId) =>
        Guid.TryParse(deviceId, out var parsed)
            ? parsed.ToString("N")
            : (deviceId ?? string.Empty).Trim();

    public void Dispose()
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            toCancel = _runCts;
            _runCts = null;
            _activeScope = null;
            _activeDeviceId = string.Empty;
        }
        _accounts.StatusChanged -= OnAccountStatusChanged;
        _serviceDisposal.Unregister();
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
            toCancel.Dispose();
        }
    }
}
