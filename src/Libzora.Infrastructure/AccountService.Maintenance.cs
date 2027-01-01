using System.Net;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    public const string MaintenanceMessage = "服务器正在维护，部分同步功能和新购买暂不可用。可继续本地阅读和编辑，请保留本机数据，已付款无需重复购买。";
    public const string AvailableMessage = "服务器已恢复，已开启自动同步的设备将重试。";
    private sealed record Outage(Uri Origin, string Region, DateTimeOffset RetryAt);
    private readonly object _maintenanceLock = new();
    private Outage? _outage;
    private CancellationTokenSource? _availabilityCheck;
    public event Action<bool>? MaintenanceChanged;
    public bool InMaintenance { get { lock (_maintenanceLock) return _outage != null; } }

    private AccountApiException MaintenanceError(Outage outage)
    {
        // Maintenance intercepts the 503 before device verification sees it.
        // Preserve the typed outage for personal sync, without forwarding the response.
        var retry = (int)Math.Clamp(Math.Ceiling((outage.RetryAt - _clock.GetUtcNow()).TotalSeconds), 1, 86400);
        return new(MaintenanceMessage, "maintenance", retry, new TemporaryAccountOutage(retry));
    }

    private async Task<HttpResponseMessage> SendControlAsync(HttpRequestMessage request, CancellationToken token,
        HttpClient? transport = null)
    {
        var uri = request.RequestUri!;
        var origin = new Uri(uri.GetLeftPart(UriPartial.Authority));
        var region = request.Headers.TryGetValues("X-Libzora-Region", out var headers) ? headers.FirstOrDefault() : null;
        lock (_maintenanceLock)
            if (_outage is { } paused && paused.Origin == origin && paused.Region == region && (_availabilityCheck is { IsCancellationRequested: false } || _clock.GetUtcNow() < paused.RetryAt))
                throw MaintenanceError(paused);
        var response = await SendRoutedControlAsync(request, token, transport);
        if (region is not null) CheckMaintenance(response, origin, region);
        return response;
    }

    // Only an explicit maintenance response can suspend the origin. A provider outage,
    // a disabled Cloud product and an expired session all have different semantics.
    private void CheckMaintenance(HttpResponseMessage response, Uri origin, string region)
    {
        if (response.StatusCode != HttpStatusCode.ServiceUnavailable || TryGetHeaderErrorCode(response) != "maintenance") return;
        using (response)
        {
            var retry = Math.Clamp(RetrySeconds(response) ?? 60, 5, 86400);
            var next = new Outage(origin, region, _clock.GetUtcNow().AddSeconds(retry));
            bool changed;
            lock (_maintenanceLock)
            {
                changed = _outage is null || _outage.Origin != origin || _outage.Region != region;
                if (changed || _outage!.RetryAt < next.RetryAt) _outage = next;
                else next = _outage;
            }
            if (changed) MaintenanceChanged?.Invoke(true);
            throw MaintenanceError(next);
        }
    }

    // Called by the foreground UI with its revocable network permit. Never replay the
    // failed request, a purchase, or credentials. Only the normal scheduler can sync.
    public async Task WatchAvailabilityAsync(CancellationToken permit)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(permit, DisposalToken);
        lock (_maintenanceLock)
        {
            // A rapid foreground transition can precede the previous watcher's finally block.
            if (_availabilityCheck is { IsCancellationRequested: false } || _outage is null || stop.IsCancellationRequested) return;
            _availabilityCheck = stop;
        }
        var token = stop.Token;
        try
        {
            var backoff = 5;
            while (!token.IsCancellationRequested)
            {
                Outage? current;
                lock (_maintenanceLock) current = _outage;
                if (current is null) return;
                var wait = current.RetryAt - _clock.GetUtcNow();
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait + TimeSpan.FromMilliseconds(Random.Shared.Next(1500)), _clock, token);
                    continue;
                }
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    using var probe = new HttpRequestMessage(HttpMethod.Get, new Uri(current.Origin, "api/accounts/availability"));
                    probe.Headers.Add("X-Libzora-Region", current.Region);
                    using var reply = await SendRoutedControlAsync(probe, deadline.Token);
                    token.ThrowIfCancellationRequested();
                    CheckMaintenance(reply, current.Origin, current.Region);
                    if (reply.StatusCode == HttpStatusCode.NoContent && reply.Headers.TryGetValues("X-Libzora-Available", out var values)
                        && values.SequenceEqual(["1"]))
                    {
                        token.ThrowIfCancellationRequested();
                        lock (_maintenanceLock)
                        {
                            if (!ReferenceEquals(current, _outage)) continue;
                            _outage = null;
                            _availabilityCheck = null;
                        }
                        MaintenanceChanged?.Invoke(false);
                        return;
                    }
                    backoff = Math.Max(backoff, RetrySeconds(reply) ?? 0);
                }
                catch (AccountApiException ex) when (ex.Code == "maintenance") { continue; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { }
                token.ThrowIfCancellationRequested();
                lock (_maintenanceLock)
                    if (ReferenceEquals(current, _outage)) _outage = current with { RetryAt = _clock.GetUtcNow().AddSeconds(backoff) };
                backoff = Math.Min(300, backoff * 2);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_maintenanceLock)
                if (ReferenceEquals(_availabilityCheck, stop)) _availabilityCheck = null;
        }
    }
}
