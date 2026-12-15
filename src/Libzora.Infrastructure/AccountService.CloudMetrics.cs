using System.Diagnostics;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    // Session-only, deliberately not a preference: never persisted, backed up or synchronized.
    private CloudSamples? _cloudSamples;
    private void EndCloudMetricsSession()
    {
        Interlocked.Exchange(ref _cloudSamples, null)?.Clear();
    }

    public bool CloudMetricsEnabled(AccountChangeScope scope) =>
        Volatile.Read(ref _cloudSamples)?.Scope == scope && scope is not null;

    public static bool SupportsCloudMetrics(AccountChangeScope scope) =>
        scope is { Region: AccountRegion.International, SessionGeneration: not null,
            ServerUrl: AccountServerEndpoints.InternationalDefaultServerUrl or OfficialCloudQaProviderFactory.SandboxEndpoint }
        && scope.AccountId != Guid.Empty;

    public async Task<bool> SetCloudMetricsAsync(AccountChangeScope scope, bool enabled, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!SupportsCloudMetrics(scope) || !MatchesAccountScope(scope)) return false;
            if (!enabled) EndCloudMetricsSession();
            else if (!CloudMetricsEnabled(scope) && CanSendOfficialCloudUpload(scope, new Uri(scope.ServerUrl)))
                Volatile.Write(ref _cloudSamples, new(scope));
            return CloudMetricsEnabled(scope);
        }
        finally { _gate.Release(); }
    }

    // Only a validated, authenticated first-party control request can carry one previous
    // sample. No new endpoint, retries, request IDs, raw error details or client timestamps.
    private Task<HttpResponseMessage> SendCloudControlAsync(AccountChangeScope scope, HttpRequestMessage request,
        CancellationToken token, CancellationToken caller)
    {
        var samples = Volatile.Read(ref _cloudSamples);
        if (samples?.Scope != scope || request.Headers.Authorization?.Scheme != "Bearer"
            || request.RequestUri is not { Scheme: "https" } url || !string.IsNullOrEmpty(url.UserInfo)
            || url.GetLeftPart(UriPartial.Authority) != scope.ServerUrl)
            return SendControlAsync(request, token);

        var operation = url.AbsolutePath switch
        {
            "/api/cloud-sync/status" or "/api/cloud-sync/uploads/status" => "status",
            "/api/cloud-sync/objects" => "list",
            "/api/cloud-sync/object" when request.Method == HttpMethod.Head => "head",
            "/api/cloud-sync/object" when request.Method == HttpMethod.Delete => "delete",
            "/api/cloud-sync/object" when request.Method == HttpMethod.Get => "get",
            "/api/cloud-sync/uploads/init" => "init",
            "/api/cloud-sync/uploads/part" => "part",
            "/api/cloud-sync/uploads/complete" => "complete",
            "/api/cloud-sync/uploads/abort" => "abort",
            _ => null
        };
        if (operation is null) return SendControlAsync(request, token);
        samples.AttachOne(request);
        return ObserveCloudRequestAsync(samples, operation, _http, request, token, caller);
    }

    // Separate path: never decorate either the Worker's ticket or an R2 signed request.
    internal Task<HttpResponseMessage> SendCloudDataAsync(AccountChangeScope scope,
        HttpClient client, HttpRequestMessage request, CancellationToken token)
    {
        var samples = Volatile.Read(ref _cloudSamples);
        return samples?.Scope != scope
            ? client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            : ObserveCloudRequestAsync(samples, request.Method == HttpMethod.Put ? "worker_put" : "r2_get",
                client, request, token, token);
    }

    // HTTP result at headers, NOT decoded payload integrity, download completion or sync success.
    private async Task<HttpResponseMessage> ObserveCloudRequestAsync(CloudSamples samples, string operation,
        HttpClient client, HttpRequestMessage request, CancellationToken token, CancellationToken caller)
    {
        var start = Stopwatch.GetTimestamp();
        string? outcome = null;
        try
        {
            var response = ReferenceEquals(client, _http)
                ? await SendControlAsync(request, token)
                : await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            outcome = CloudHttpOutcome(operation, (int)response.StatusCode);
            return response;
        }
        catch (OperationCanceledException)
        {
            if (!caller.IsCancellationRequested) outcome = "timeout";
            throw;
        }
        catch (Exception e)
        {
            if (!caller.IsCancellationRequested)
                outcome = e is HttpRequestException or IOException ? "network" : e is TimeoutException ? "timeout" : "other";
            throw;
        }
        finally
        {
            if (outcome is not null && ReferenceEquals(samples, Volatile.Read(ref _cloudSamples)))
                samples.Record(operation, outcome, CloudTimeBucket(Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        }
    }

    internal static string CloudHttpOutcome(string operation, int status) => status switch
    {
        302 when operation == "get" => "success", // Expected signed download redirect.
        404 when operation == "head" => "success", // Expected existence probe.
        401 or 403 => "denied",
        429 or 507 => "limited",
        408 or 504 => "timeout",
        >= 500 and < 600 => "server",
        >= 200 and < 300 when operation != "get" => "success",
        _ => "other"
    };

    internal static string CloudTimeBucket(double ms) => ms switch
    {
        <= 10 => "10", <= 25 => "25", <= 50 => "50", <= 100 => "100", <= 250 => "250",
        <= 500 => "500", <= 1000 => "1000", <= 2500 => "2500", <= 5000 => "5000",
        <= 10000 => "10000", _ => "over"
    };

    private sealed class CloudSamples(AccountChangeScope scope)
    {
        public AccountChangeScope Scope { get; } = scope;
        private readonly Queue<(long At, string Wire)> _pending = new(32);
        private bool _closed;

        public void Clear()
        {
            lock (_pending) { _closed = true; _pending.Clear(); }
        }

        public void Record(string operation, string outcome, string bucket)
        {
            lock (_pending)
            {
                if (_closed) return;
                if (_pending.Count >= 32) _pending.Dequeue();
                _pending.Enqueue((Stopwatch.GetTimestamp(), $"v1;{operation};{outcome};{bucket}"));
            }
        }

        public void AttachOne(HttpRequestMessage request)
        {
            lock (_pending)
            {
                while (_pending.TryDequeue(out var item))
                {
                    if (Stopwatch.GetElapsedTime(item.At) > TimeSpan.FromMinutes(2)) continue;
                    request.Headers.TryAddWithoutValidation("X-Libzora-Sync-Metric", item.Wire);
                    return;
                }
            }
        }
    }
}
