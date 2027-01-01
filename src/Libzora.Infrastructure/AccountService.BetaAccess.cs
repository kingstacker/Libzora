using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record BetaAccess(string BetaState, DateTimeOffset? BetaExpiresAt, DateTimeOffset? BetaExportUntil,
    int? TrialDays = null, DateTimeOffset? TrialExpiresAt = null)
{
    internal bool MaySync(DateTimeOffset now) =>
        BetaState == "internal" || BetaState == "active" && BetaExpiresAt > now && BetaExpiresAt < BetaExportUntil;

    internal bool MayExport(DateTimeOffset now) =>
        BetaState is "active" or "read_only" && BetaExpiresAt < BetaExportUntil && BetaExportUntil > now;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(BetaAccess))]
internal sealed partial class BetaAccessJsonContext : JsonSerializerContext;

public sealed partial class AccountService
{
    internal bool RequireInternalBetaForCloudSync { get; }
    internal static string BetaSyncRequirement => UiText.Get("iCloud 和官方云同步需要有效的内测或公测资格。");

    internal async Task<BetaAccess?> GetBetaCloudSyncAccessAsync(AccountChangeScope scope, CancellationToken token)
    {
        if (!FullBeta || !OfficialCloudProductConfigured || !OfficialCloudUsesSandbox
            || scope.Region != AccountRegion.International || scope.ServerUrl != OfficialCloudProductOrigin)
            return null;
        var access = await GetBetaAccessAsync(scope, token);
        return access.MaySync(_clock.GetUtcNow()) ? access : null;
    }

    // Never derive a grant from the local clock, plan or an old server's 404.
    public async Task<BetaAccess> GetBetaAccessAsync(AccountChangeScope scope, CancellationToken token)
    {
        if (!FullBeta || !OfficialCloudProductConfigured || !OfficialCloudUsesSandbox
            || scope.Region != AccountRegion.International || scope.ServerUrl != OfficialCloudProductOrigin)
            throw new InvalidOperationException("Beta access is not configured.");
        AccountChangeScope boundScope;
        HttpRequestMessage request;
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            if (!CanSendOfficialCloudUpload(scope, new Uri(OfficialCloudProductOrigin)))
                throw new SyncAuthExpiredException("Beta session changed.");
            boundScope = new(_session!.User.Id, _region, _serverUrl, _sessionGeneration);
            request = Request(HttpMethod.Get, _serverUrl, "beta-access", _session.Token);
        }
        finally { _gate.Release(); }

        using (request)
        using (var response = await SendControlAsync(request, token))
        {
            BetaAccess result;
            if (response.StatusCode == HttpStatusCode.Forbidden && TryGetHeaderErrorCode(response) == "beta_expired")
            {
                result = new("expired", null, null);
            }
            else
            {
                await CheckReadSessionAsync(response, boundScope, token, checkAdmission: true);
                if (!response.IsSuccessStatusCode) ThrowMemberApiFailure(response, AccountErrorContext.General);
                var value = await ReadAsync(response, BetaAccessJsonContext.Default.BetaAccess, token, maximumBytes: 4096);
                result = ParseBetaAccess(value);
            }

            await _gate.WaitAsync(token);
            try
            {
                if (!CanSendOfficialCloudUpload(scope, new Uri(OfficialCloudProductOrigin)))
                    throw new SyncAuthExpiredException("Beta session changed.");
                return result;
            }
            finally { _gate.Release(); }
        }
    }

    private async Task<BetaAccess> ReadBetaAccessUnderGateAsync(CancellationToken token)
    {
        using var request = Request(HttpMethod.Get, _serverUrl, "beta-access", _session!.Token);
        using var response = await SendControlAsync(request, token);
        if (response.StatusCode == HttpStatusCode.Forbidden && TryGetHeaderErrorCode(response) == "beta_expired")
            return new("expired", null, null);
        if (BetaAdmissionDenial(response) is { } denial)
            await InvalidateAsync(token, reason: denial);
        await EnsureMemberSuccessAsync(response, token);
        var value = await ReadAsync(response, BetaAccessJsonContext.Default.BetaAccess, token, maximumBytes: 4096);
        return ParseBetaAccess(value);
    }

    private static InvalidDataException InvalidBetaReply() =>
        new(UiText.Get("无法确认测试资格，请稍后刷新账号状态。"));

    private BetaAccess ParseBetaAccess(BetaAccess value)
    {
        var now = _clock.GetUtcNow();
        if (value.TrialDays is < 1 or > 30) throw InvalidBetaReply();
        if (value is { BetaState: "internal", BetaExpiresAt: null, BetaExportUntil: null }) return value;
        // Older servers leaked the separate account trial deadline into an unstarted invitation.
        // It must never become proof of an active invitation, internal role or export window.
        if (value is { BetaState: "unclaimed", TrialDays: not null, BetaExpiresAt: null, BetaExportUntil: null })
            return value with { TrialExpiresAt = null };
        if (value.BetaExpiresAt is not { } expires || value.BetaExportUntil is not { } end
            || end <= expires || value.BetaState is not ("active" or "read_only"))
            throw InvalidBetaReply();
        if (now >= end) return value with { BetaState = "expired" };
        return now >= expires ? value with { BetaState = "read_only" } : value;
    }
}
