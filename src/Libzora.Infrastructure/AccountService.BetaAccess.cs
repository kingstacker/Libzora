using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record BetaAccess(string BetaState, DateTimeOffset? BetaExpiresAt, DateTimeOffset? BetaExportUntil,
    int? TrialDays = null, DateTimeOffset? TrialExpiresAt = null)
{
    internal bool MayExport(DateTimeOffset now) =>
        BetaState is "active" or "read_only" && BetaExpiresAt < BetaExportUntil && BetaExportUntil > now;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BetaAccess))]
internal sealed partial class BetaAccessJsonContext : JsonSerializerContext;

public sealed partial class AccountService
{
    // Never derive a grant from the local clock, plan or an old server's 404.
    public async Task<BetaAccess> GetBetaAccessAsync(AccountChangeScope scope, CancellationToken token)
    {
        if (!FullBeta || !OfficialCloudProductConfigured || !OfficialCloudUsesSandbox
            || scope.Region != AccountRegion.International || scope.ServerUrl != OfficialCloudProductOrigin)
            throw new InvalidOperationException("Beta access is not configured.");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!CanSendOfficialCloudUpload(scope, new Uri(OfficialCloudProductOrigin)))
                throw new SyncAuthExpiredException("Beta session changed.");
            return await ReadBetaAccessUnderGateAsync(token);
        }
        finally { _gate.Release(); }
    }

    private async Task<BetaAccess> ReadBetaAccessUnderGateAsync(CancellationToken token)
    {
        using var request = Request(HttpMethod.Get, _serverUrl, "beta-access", _session!.Token);
        using var response = await SendControlAsync(request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden && TryGetHeaderErrorCode(response) == "beta_expired")
            return new("expired", null, null);
        await EnsureMemberSuccessAsync(response, token);
        var value = await ReadAsync(response, BetaAccessJsonContext.Default.BetaAccess, token, maximumBytes: 4096);
        var now = _clock.GetUtcNow();
        if (value.TrialDays is < 1 or > 30) throw new InvalidDataException("Invalid trial length.");
        if (value is { BetaState: "internal", BetaExpiresAt: null, BetaExportUntil: null }
            or { BetaState: "unclaimed", TrialDays: not null, TrialExpiresAt: null,
                 BetaExpiresAt: null, BetaExportUntil: null }) return value;
        if (value.BetaExpiresAt is not { } expires || value.BetaExportUntil is not { } end
            || end <= expires || value.BetaState is not ("active" or "read_only"))
            throw new InvalidDataException("Invalid Beta access.");
        if (now >= end) return value with { BetaState = "expired" };
        return now >= expires ? value with { BetaState = "read_only" } : value;
    }
}
