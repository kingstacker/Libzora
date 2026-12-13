#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // The desktop library renders these same IDs; only bundled artwork may be
    // selected. In particular, the bridge cannot save an external image path.
    private static readonly HashSet<string> AccountAvatarIds = new(StringComparer.Ordinal)
    {
        "pine", "camphor", "maple", "willow", "ginkgo", "cypress",
        "sakura", "bamboo", "palm", "plum", "birch", "baobab"
    };

    private async Task<object> DispatchAccountAvatarAsync(string command, JsonElement args, CancellationToken token)
    {
        var scope = ExpectedAccountScope(args);
        var accounts = _shell.Modules.Accounts.Service;
        var status = await accounts.GetStatusAsync(cancellationToken: token);
        if (status.RequiresDataRestart || status.User?.Id != scope.AccountId
            || status.Region != scope.Region || status.SessionGeneration != scope.SessionGeneration
            || !AccountAvailability.IsAccountAvailable(status.Region)
            || !string.Equals(status.ServerUrl, scope.ServerUrl, StringComparison.Ordinal))
            throw new InvalidOperationException(UiText.Get("请先登录当前区域的账号。"));

        // Use installation paths, not the currently presented shelf paths;
        // the desktop store selects the correct regional root itself.
        var store = new AccountAvatarStore(accounts.InstallationPaths);
        if (command == "settings.account.avatar.save")
        {
            var value = args.GetProperty("avatarId");
            var avatar = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (value.ValueKind != JsonValueKind.Null && (avatar is null || !AccountAvatarIds.Contains(avatar)))
                throw new InvalidOperationException(UiText.Get("没有找到匹配项"));

            await store.SaveAvatarIdAsync(scope.Region, scope.AccountId, avatar, token);
            return Data(("avatarId", avatar));
        }

        var saved = await store.LoadAvatarIdAsync(scope.Region, scope.AccountId, token);
        return Data(("avatarId", saved is not null && AccountAvatarIds.Contains(saved) ? saved : null));
    }
}
#endif
