using System.Net;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    /// <returns>False when the device signed out but the server could not revoke the session.</returns>
    public async Task<bool> SignOutAsync(CancellationToken cancellationToken = default, bool revokeRemote = true,
        AccountChangeScope? expectedScope = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            if (expectedScope is not null && !MatchesAccountScope(expectedScope))
                throw new InvalidOperationException(UiText.Get("请求已取消。"));
            var revoked = _lockedSession is null; // An unreadable bearer cannot be revoked remotely.
            var previousSession = _session;
            // Stop in-flight and queued account-scoped work before waiting for
            // the network. An offline logout must pause sync immediately too.
            try { await SetAsync(_serverUrl, null, CancellationToken.None); }
            finally
            {
                // Still revoke the server token if persisting the local sign-out failed.
                if (previousSession is { } session)
                {
                    if (!revokeRemote)
                    {
                        revoked = false;
                    }
                    else
                    {
                        try
                        {
                            using var request = Request(HttpMethod.Post, _serverUrl, "logout", session.Token);
                            using var response = await SendAsync(request, cancellationToken);
                            revoked = response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Unauthorized;
                        }
                        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or InvalidOperationException)
                        {
                            revoked = false;
                        }
                    }
                }
            }
            return revoked;
        }
        finally { _gate.Release(); }
    }
}
