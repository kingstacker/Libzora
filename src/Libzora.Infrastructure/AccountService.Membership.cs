using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    internal async Task<(AccountStatus Scope, T Value, DateTimeOffset? ServerDate)> MemberRequestAsync<T>(HttpMethod method, string action,
        JsonTypeInfo<T> metadata, JsonContent? content, CancellationToken token, string? signInMessage = null,
        AccountChangeScope? expectedScope = null, int? displayedTrialDays = null)
    {
        if (method == HttpMethod.Get && content is null && displayedTrialDays is null)
            return await UnlockedGetMemberRequestAsync(action, metadata, token, signInMessage, expectedScope);

        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireAccountScope(expectedScope);
            if (_session is null) throw new DeviceFeatureRequiredException(signInMessage ?? "请先登录当前区域的会员账号后使用多端同步。");
            var scope = Status();
            using var request = Request(method, _serverUrl, action, _session.Token);
            request.Content = content;
            if (displayedTrialDays is { } days)
            {
                if (days is < 1 or > 30 || method != HttpMethod.Post || action != "trial"
                    || scope.RequiresDataRestart || scope.ExpiresAt is null || scope.ExpiresAt <= _clock.GetUtcNow()
                    || (FullBeta && (expectedScope is null || !IsOfficialCloudProductAccount(scope))))
                    throw new InvalidOperationException(UiText.Get("当前暂未开放试用领取。"));
                request.Headers.Add("X-Libzora-Trial-Days", days.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            using var response = await SendAsync(request, token);
            if (displayedTrialDays is not null && response.StatusCode == HttpStatusCode.Conflict
                && TryGetHeaderErrorCode(response) == "trial_days_changed")
                throw new InvalidOperationException(UiText.Get("试用天数已更新，请确认后重新领取。"));
            await EnsureMemberSuccessAsync(response, token);
            return (scope, await ReadAsync(response, metadata, token, maximumBytes: 64 * 1024), response.Headers.Date);
        }
        finally { _gate.Release(); }
    }

    private async Task<(AccountStatus Scope, T Value, DateTimeOffset? ServerDate)> UnlockedGetMemberRequestAsync<T>(
        string action, JsonTypeInfo<T> metadata, CancellationToken token, string? signInMessage,
        AccountChangeScope? expectedScope)
    {
        AccountStatus scope;
        AccountChangeScope boundScope;
        HttpRequestMessage request;
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireAccountScope(expectedScope);
            if (_session is null) throw new DeviceFeatureRequiredException(signInMessage ?? "请先登录当前区域的会员账号后使用多端同步。");
            scope = Status();
            boundScope = new(scope.User!.Id, scope.Region, scope.ServerUrl, scope.SessionGeneration);
            request = Request(HttpMethod.Get, _serverUrl, action, _session.Token);
        }
        finally { _gate.Release(); }

        using (request)
        using (var response = await SendControlWithoutCaptchaAsync(request, token))
        {
            if (IsSessionInvalidationFailure(response))
            {
                await _gate.WaitAsync(token);
                try
                {
                    if (MatchesAccountScope(boundScope)) await InvalidateAsync(token);
                }
                finally { _gate.Release(); }
                throw new DeviceFeatureRequiredException("此设备已退出登录或账号已失效，请重新登录。");
            }
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                && TryGetHeaderErrorCode(response) is null or "maintenance" or "service_unavailable")
                throw new InvalidOperationException("账号服务暂时不可用，请稍后重试。", new TemporaryAccountOutage(RetrySeconds(response)));
            if (!response.IsSuccessStatusCode) ThrowMemberApiFailure(response, AccountErrorContext.General);
            var value = await ReadAsync(response, metadata, token, maximumBytes: 64 * 1024);
            var serverDate = response.Headers.Date;

            await _gate.WaitAsync(token);
            try
            {
                RequireAccountScope(boundScope);
                return (scope, value, serverDate);
            }
            finally { _gate.Release(); }
        }
    }

    internal async Task KickDeviceAsync(Guid device, CancellationToken token, AccountChangeScope? expectedScope)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireAccountScope(expectedScope);
            if (_session is null) throw new InvalidOperationException("请先登录当前区域的账号。");
            var current = await GetDeviceAsync(token);
            using var request = Request(HttpMethod.Post, _serverUrl, "devices/" + device + "/kick", _session.Token);
            using var response = await SendAsync(request, token);
            await EnsureMemberSuccessAsync(response, token);
            // Keep the action and local invalidation atomic with respect to a new login.
            if (device == current.DeviceId) await InvalidateAsync(CancellationToken.None);
        }
        finally { _gate.Release(); }
    }

    internal async Task MemberActionAsync(string action, CancellationToken token, AccountChangeScope? expectedScope = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireAccountScope(expectedScope);
            if (_session is null) throw new InvalidOperationException("请先登录当前区域的账号。");
            using var request = Request(HttpMethod.Post, _serverUrl, action, _session.Token);
            using var response = await SendAsync(request, token);
            await EnsureMemberSuccessAsync(response, token);
        }
        finally { _gate.Release(); }
    }
}
