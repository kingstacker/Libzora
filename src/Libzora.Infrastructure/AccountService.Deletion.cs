using System.Net;
using System.Net.Http.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    private readonly DeletionReceipts _deletionReceipts;

    // Absence, an unsupported server, and invalid configuration must never turn this operation on.
    public async Task<AccountDeletionCapability> GetDeletionCapabilityAsync(AccountChangeScope expectedScope,
        CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireDeletionScope(expectedScope);
            return await ReadDeletionCapabilityAsync(token);
        }
        finally { _gate.Release(); }
    }

    private void RequireDeletionScope(AccountChangeScope scope)
    {
        if (scope?.SessionGeneration is null || !MatchesAccountScope(scope))
            throw new InvalidOperationException("请求已取消。");
        EnsureRegionAvailable(_region);
    }

    private async Task<AccountDeletionCapability> ReadDeletionCapabilityAsync(CancellationToken token)
    {
        using var request = Request(HttpMethod.Get, _serverUrl, "deletion-request", _session!.Token);
        using var response = await SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(false, 0);
        await EnsureAccountChangeSuccessAsync(response, token);
        var value = await ReadAsync(response, AccountJsonContext.Default.AccountDeletionCapability, token);
        return response.StatusCode == HttpStatusCode.OK && value.Enabled && value.ReviewDays is >= 1 and <= 90
            ? value : new(false, 0);
    }

    // The UI must show the target region and the current review window before confirmation.
    // Never fall back to /close: deactivation is not deletion.
    public async Task<string> RequestDeletionAsync(AccountChangeScope expectedScope, int reviewDays,
        string confirmation, string currentPassword, AppleSignInCredential? appleCredential = null,
        CancellationToken token = default)
    {
        if (confirmation != "申请删除账号") throw new ArgumentException("请求已取消。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireDeletionScope(expectedScope);
            var user = _session!.User;
            if (user.HasPassword && !AccountValidation.IsPassword(currentPassword))
                throw new ArgumentException("请输入当前密码。");
            if (!user.HasPassword && !user.AppleLinked) throw new InvalidOperationException("请求已取消。");
            if (user.AppleLinked && (string.IsNullOrWhiteSpace(appleCredential?.IdentityToken)
                || string.IsNullOrWhiteSpace(appleCredential.Nonce) || string.IsNullOrWhiteSpace(appleCredential.AuthorizationCode)))
                throw new ArgumentException("请重新通过 Apple 验证身份后再继续操作。");

            var previous = _deletionReceipts.Files(_region, _serverUrl, user.Id).SingleOrDefault();
            Guid? previousId = null;
            if (previous is not null)
            {
                previousId = _deletionReceipts.Read(previous, _region, _serverUrl).Request;
                var known = await QueryReceiptAsync(previousId.Value, token);
                if (known != "unknown")
                {
                    await FinishDeletionAsync(user.Id, previousId.Value, known);
                    return known;
                }
            }

            var capability = await ReadDeletionCapabilityAsync(token);
            if (!capability.Enabled || capability.ReviewDays != reviewDays)
                throw new InvalidOperationException("请求已取消。");
            token.ThrowIfCancellationRequested();
            // Keep the same protected ID after an ambiguous failure; a second deliberate
            // submission is permitted only after a status check reported no matching request.
            var requestId = previousId ?? await _deletionReceipts.CreateAsync(_region, _serverUrl, user.Id, token);
            using var request = Request(HttpMethod.Post, _serverUrl, "deletion-request", _session.Token);
            request.Content = JsonContent.Create(new AccountDeletionRequest
            {
                RequestId = requestId, Confirmation = confirmation, CurrentPassword = user.HasPassword ? currentPassword : "",
                AppleIdentityToken = user.AppleLinked ? appleCredential!.IdentityToken : null,
                AppleNonce = user.AppleLinked ? appleCredential!.Nonce : null,
                AppleAuthorizationCode = user.AppleLinked ? appleCredential!.AuthorizationCode : null
            }, AccountJsonContext.Default.AccountDeletionRequest);

            // A view may disappear after submission. Never automatically replay this mutation.
            string result;
            var rejected = false;
            try
            {
                using var response = await SendAsync(request, CancellationToken.None);
                var code = TryGetHeaderErrorCode(response);
                if (((int)response.StatusCode is >= 400 and < 500
                     && response.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.RequestTimeout))
                    || code == "apple_exchange_unavailable"
                    || (response.StatusCode == HttpStatusCode.Conflict && code is
                        "apple_credential_refresh_required" or "erasure_apple_operation_pending" or "cloud_purge_pending"))
                {
                    rejected = true;
                    _deletionReceipts.Forget(_region, _serverUrl, user.Id, requestId);
                    await EnsureAccountChangeSuccessAsync(response, CancellationToken.None);
                }
                result = await ReadDeletionResultAsync(response, CancellationToken.None);
            }
            catch (InvalidOperationException) when (!rejected)
            {
                try { result = await QueryReceiptAsync(requestId, CancellationToken.None); }
                catch (InvalidOperationException) { result = "unknown"; }
                if (result == "unknown") return result;
            }
            await FinishDeletionAsync(user.Id, requestId, result);
            return result;
        }
        finally { _gate.Release(); }
    }

    public bool HasDeletionReceipt(AccountStatus status)
    {
        try { return _deletionReceipts.Files(status.Region, status.ServerUrl, status.User?.Id).Any(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public async Task<string[]> CheckDeletionStatusAsync(AccountRegion region, string serverUrl, long sessionGeneration,
        CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            RequireAuthenticationScope(serverUrl, region, sessionGeneration);
            var results = new List<string>();
            foreach (var path in _deletionReceipts.Files(_region, _serverUrl, _session?.User.Id).ToArray())
            {
                var receipt = _deletionReceipts.Read(path, _region, _serverUrl);
                var status = await QueryReceiptAsync(receipt.Request, token);
                results.Add(status);
                if (status != "unknown") await FinishDeletionAsync(receipt.Account, receipt.Request, status);
            }
            return results.Distinct().ToArray();
        }
        finally { _gate.Release(); }
    }

    private async Task FinishDeletionAsync(Guid account, Guid request, string status)
    {
        var endpoint = _serverUrl;
        // An earlier request may have been rejected before the user signed back in.
        // Its receipt is terminal but must not revoke the new session.
        if (status != "rejected" && _session?.User.Id == account)
            await SetAsync(endpoint, null, CancellationToken.None);
        if (status is "deleted" or "rejected") _deletionReceipts.Forget(_region, endpoint, account, request);
    }

    private async Task<string> QueryReceiptAsync(Guid requestId, CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, _serverUrl, "deletion-status");
        request.Content = JsonContent.Create(new AccountDeletionStatusRequest { RequestId = requestId },
            AccountJsonContext.Default.AccountDeletionStatusRequest);
        using var response = await SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return "unknown";
        return await ReadDeletionResultAsync(response, token, checkingReceipt: true);
    }

    private async Task<string> ReadDeletionResultAsync(HttpResponseMessage response, CancellationToken token, bool checkingReceipt = false)
    {
        EnsureSuccess(response, AccountErrorContext.General);
        var reply = await ReadAsync(response, AccountJsonContext.Default.AccountDeletionResult, token);
        return (response.StatusCode, reply.Status) switch
        {
            (HttpStatusCode.OK, "deleted") => "deleted",
            (HttpStatusCode.OK, "rejected") when checkingReceipt => "rejected",
            (HttpStatusCode.Accepted, "pending" or "review") when reply.NeedsAttention => "attention",
            (HttpStatusCode.Accepted, "pending" or "review") => reply.Status,
            _ => throw new InvalidOperationException("账号服务返回了无效的响应。")
        };
    }
}
