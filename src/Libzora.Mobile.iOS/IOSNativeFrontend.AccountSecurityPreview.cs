#if LIBZORA_SWIFT_UI && DEBUG
using System.Text.Json;
using Libzora.Core;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // Isolated, memory-only UI fixture: no real account, credentials, network or session writes.
    private AccountUser? _securityPreviewUser = new(Guid.NewGuid(), "security_preview",
        "security@example.invalid", true, AppleLinked: true, HasPassword: true);
    private bool _previewDeletionPending;
    private int _previewAccountValidations;
    private string? _securityPreviewAvatar;
    private const string SecurityPreviewPassword = "fictional-ui-password";

    private async Task<object?> TryAccountSecurityPreviewAsync(string command, JsonElement args)
    {
        if (Foundation.NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.nativepreview"
            || !Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-account-security")) return null;
        switch (command)
        {
            case "settings.account.get":
                if (_securityPreviewUser is not null && Flag(args, "validateSession")
                    && Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-account-refresh"))
                {
                    var attempt = Interlocked.Increment(ref _previewAccountValidations);
                    if (attempt % 2 == 0) throw new InvalidOperationException(UiText.Get("账号服务暂时不可用，请稍后重试。"));
                    _securityPreviewUser = _securityPreviewUser with { Username = $"reader_{attempt}", EmailVerified = attempt % 4 == 1 };
                }
                if (PreviewDeletionEnabled && _securityPreviewUser is not null)
                    _securityPreviewUser = _securityPreviewUser with { AppleLinked = false };
                return SecurityPreviewStatus();
            case "settings.account.avatar.get" when _securityPreviewUser is not null:
            case "settings.account.avatar.save" when _securityPreviewUser is not null:
            {
                var scope = ExpectedAccountScope(args);
                if (scope.AccountId != _securityPreviewUser.Id || scope.Region != AccountRegion.International
                    || scope.SessionGeneration != 0 || scope.ServerUrl != SecurityPreviewStatus().ServerUrl)
                    throw new InvalidOperationException(UiText.Get("请先登录当前区域的账号。"));

                if (command == "settings.account.avatar.save")
                {
                    var requestedAvatar = OptionalText(args, "avatarId");
                    if (requestedAvatar is not null && !AccountAvatarIds.Contains(requestedAvatar))
                        throw new InvalidOperationException(UiText.Get("没有找到匹配项"));
                    _securityPreviewAvatar = requestedAvatar;
                    _securityPreviewUser = _securityPreviewUser with { AvatarId = requestedAvatar };
                }
                return Data(("avatarId", _securityPreviewAvatar));
            }
            case "settings.account.removal":
                var days = PreviewDeletionEnabled && _securityPreviewUser is not null ? 7 : 0;
                return Data(("text", AccountRemovalText.For(days)), ("reviewDays", days), ("hasReceipt", _previewDeletionPending));
            case "settings.account.deletion.submit" when PreviewDeletionEnabled && _securityPreviewUser is not null:
                if (Text(args, "currentPassword") != SecurityPreviewPassword
                    || Text(args, "confirmation") != AccountRemovalText.For(7).DeleteToken)
                    throw new InvalidOperationException(UiText.Get("请求已取消。"));
                _securityPreviewUser = null;
                _previewDeletionPending = true;
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                return Data(("message", AccountRemovalText.For(7).Review), ("status", "review"));
            case "settings.account.deletion.status" when PreviewDeletionEnabled:
                if (!_previewDeletionPending) return Data(("message", ""), ("status", "unknown"));
                _previewDeletionPending = false;
                return Data(("message", AccountRemovalText.For(7).Deleted), ("status", "deleted"));
            case "settings.account.profile":
                if (_securityPreviewUser?.HasPassword != true || Text(args, "currentPassword") != SecurityPreviewPassword)
                    throw new InvalidOperationException(UiText.Get("当前密码不正确。"));
                var username = Text(args, "username");
                if (!AccountValidation.IsUsername(username)) throw new InvalidOperationException(UiText.Get("请输入有效的用户名或邮箱。"));
                await Task.Delay(6000);
                _securityPreviewUser = _securityPreviewUser with { Username = username };
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                return SecurityPreviewStatus();
            case "settings.account.password":
                if (_securityPreviewUser is null) throw new InvalidOperationException(UiText.Get("请先登录当前区域的账号。"));
                if (Text(args, "newPassword") != SecurityPreviewPassword)
                    throw new InvalidOperationException(UiText.Get("密码需为 8–128 位，且不能全部为空格。"));
                await Task.Delay(6000);
                _securityPreviewUser = _securityPreviewUser with { HasPassword = true };
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                Publish(Data(("type", "accountDevicesChanged")));
                return SecurityPreviewStatus();
            case "settings.account.close":
                if (Text(args, "currentPassword") != SecurityPreviewPassword
                    || Text(args, "confirmation") != AccountRemovalText.For(0).DisableToken)
                    throw new InvalidOperationException(UiText.Get("请求已取消。"));
                await Task.Delay(6000);
                _securityPreviewUser = null;
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                return Data(("message", AccountRemovalText.For(0).Disabled));
            case "settings.account.logout":
            {
                var scope = ExpectedAccountScope(args);
                if (scope.AccountId != _securityPreviewUser?.Id || scope.Region != AccountRegion.International
                    || scope.SessionGeneration != 0 || scope.ServerUrl != SecurityPreviewStatus().ServerUrl)
                    throw new InvalidOperationException(UiText.Get("请求已取消。"));
                _securityPreviewUser = null;
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                var offline = Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-offline-logout");
                if (offline) await Task.Delay(500); // Local sign-out reaches the view first.
                return AccountLogoutResult(!offline);
            }
            case "settings.membership.officialCloudStatus" when Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-cloud-usage"):
            {
                var now = DateTimeOffset.UtcNow;
                var start = now.AddDays(-3).ToUnixTimeMilliseconds();
                var end = now.AddDays(7).ToUnixTimeMilliseconds();
                return Data(("state", "available"), ("quotaBytes", 5_000_000_000L), ("usedBytes", 1_250_000_000L),
                    ("pendingBytes", 0L), ("remainingBytes", 3_750_000_000L), ("plan", "cloud"),
                    ("subscriptionSource", "app_store"), ("expiresAtMs", end), ("sessionExpiresAtMs", end),
                    ("usage", Data(("periodStartMs", start), ("periodEndMs", end), ("measuredSinceMs", start),
                        ("putRequests", 128L), ("getRequests", 356L), ("headRequests", 72L), ("listRequests", 24L),
                        ("deleteRequests", 3L), ("downloadBytes", 2_400_000_000L), ("downloadUnlimited", true))));
            }
            case "settings.membership.get":
                return new DeviceFeatureStatus(new AccountMembership(_securityPreviewUser?.Id ?? Guid.Empty,
                    AccountRegion.International, "free", false, null, MemberEntitlements.DeviceLimit, 0, 0,
                    0, 0, 0, 0, 0, 0, 0, null), [], Guid.Empty);
        }
        if (command.StartsWith("settings.account.", StringComparison.Ordinal)
            || command.StartsWith("settings.membership.", StringComparison.Ordinal))
            throw new InvalidOperationException(UiText.Get("账号服务暂时不可用，请稍后重试。"));
        return null;
    }

    private static bool PreviewDeletionEnabled =>
        Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-account-deletion");

    private AccountStatus SecurityPreviewStatus() => new("https://accounts.example.test", _securityPreviewUser,
        _securityPreviewUser is null ? null : DateTimeOffset.UtcNow.AddDays(1), AccountRegion.International)
        { SessionGeneration = _securityPreviewUser is null ? 1 : 0 };
}
#endif
