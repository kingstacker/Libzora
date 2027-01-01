using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    /// <summary>
    /// Updates the signed-in account's built-in avatar on the account server and caches it locally.
    /// Older servers that do not yet expose <c>/api/accounts/avatar</c> fall back to device-local storage.
    /// </summary>
    public async Task<AccountStatus> UpdateAvatarAsync(
        string? avatarId,
        AccountChangeScope? expectedScope = null,
        CancellationToken token = default)
    {
        var normalized = AccountAvatars.NormalizeBuiltInId(avatarId);
        if (!string.IsNullOrWhiteSpace(avatarId) && normalized is null)
            throw new ArgumentException("所选头像无效，请重新选择。", nameof(avatarId));

        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            await RefreshMutationConnectionAsync(token);
            var session = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            token.ThrowIfCancellationRequested();
            token = CancellationToken.None; // Submitted mutations finish even if their view closes.

            var mutationConnection = _connections.GetValueOrDefault(_region);
            using var request = Request(HttpMethod.Post, _serverUrl, "avatar", session.Token);
            request.Content = JsonContent.Create(
                new AccountAvatarUpdate { AvatarId = normalized },
                AccountJsonContext.Default.AccountAvatarUpdate);
            using var response = await SendAsync(request, token);

            if (IsLegacyMissingAvatarEndpoint(response))
            {
                await SaveLocalAvatarCacheAsync(_region, session.User.Id, normalized, throwOnFailure: true, token);
                await PersistVerifiedUserAsync(new AccountSessionResponse
                {
                    Region = _region,
                    User = session.User with { AvatarId = normalized },
                    Token = session.Token,
                    ExpiresAt = session.ExpiresAt
                }, mutationConnection);
                return Status();
            }

            await EnsureAccountChangeSuccessAsync(response, token);
            var (user, hasAvatarField) = await ReadWithAvatarPresenceAsync(
                response, AccountJsonContext.Default.AccountUser, token);
            var returnedAvatar = AccountAvatars.NormalizeBuiltInId(user.AvatarId);
            if (user.Id != session.User.Id
                || !AccountValidation.IsUsername(user.Username)
                || (hasAvatarField && !string.Equals(returnedAvatar, normalized, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("账号服务返回了无效的账号资料。");
            }

            var canonicalUser = user with { AvatarId = hasAvatarField ? returnedAvatar : normalized };
            await PersistVerifiedUserAsync(new AccountSessionResponse
            {
                Region = _region,
                User = canonicalUser,
                Token = session.Token,
                ExpiresAt = session.ExpiresAt
            }, mutationConnection);
            await SyncLocalAvatarCacheAsync(_region, canonicalUser.Id, canonicalUser.AvatarId, hasServerAvatarField: true, token);
            return Status();
        }
        finally { _gate.Release(); }
    }

    private static bool IsLegacyMissingAvatarEndpoint(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
        && string.IsNullOrEmpty(TryGetHeaderErrorCode(response));

    private static async Task<(T Value, bool HasAvatarField)> ReadWithAvatarPresenceAsync<T>(
        HttpResponseMessage response,
        JsonTypeInfo<T> metadata,
        CancellationToken token,
        int maximumBytes = 16 * 1024)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await response.Content.LoadIntoBufferAsync(maximumBytes).WaitAsync(deadline.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
            var value = JsonSerializer.Deserialize(bytes, metadata)
                ?? throw new InvalidOperationException("账号服务返回了无效的响应。");
            return (value, HasUserAvatarProperty(bytes));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("账号服务连接超时，请稍后重试。"); }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or NotSupportedException)
        { throw new InvalidOperationException("账号服务返回了无效的响应。"); }
    }

    private static bool HasUserAvatarProperty(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new Utf8JsonReader(payload);
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (HasPropertyIgnoreCase(document.RootElement, "avatarId")) return true;
            if (TryGetPropertyIgnoreCase(document.RootElement, "user", out var userElement)
                && userElement.ValueKind == JsonValueKind.Object)
            {
                return HasPropertyIgnoreCase(userElement, "avatarId");
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasPropertyIgnoreCase(JsonElement element, string name) =>
        TryGetPropertyIgnoreCase(element, name, out _);

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private async Task SyncLocalAvatarCacheAsync(
        AccountRegion region,
        Guid userId,
        string? avatarId,
        bool hasServerAvatarField,
        CancellationToken token)
    {
        if (!hasServerAvatarField || userId == Guid.Empty) return;
        await SaveLocalAvatarCacheAsync(region, userId, AccountAvatars.NormalizeBuiltInId(avatarId), throwOnFailure: false, token);
    }

    private async Task SaveLocalAvatarCacheAsync(
        AccountRegion region,
        Guid userId,
        string? normalizedAvatarId,
        bool throwOnFailure,
        CancellationToken token)
    {
        try
        {
            var store = new AccountAvatarStore(_paths);
            await store.SaveAvatarIdAsync(region, userId, normalizedAvatarId, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (throwOnFailure) throw;
        }
        catch (Exception error) when (!throwOnFailure && error is not OutOfMemoryException)
        {
            SoftwareLog.ErrorWithoutMessage("account.avatar.cache", error);
        }
    }
}
