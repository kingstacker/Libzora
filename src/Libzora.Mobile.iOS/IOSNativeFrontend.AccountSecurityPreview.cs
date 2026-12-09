#if LIBZORA_SWIFT_UI && DEBUG
using System.Text.Json;
using Libzora.Core;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // Isolated, memory-only UI fixture: no real account, credentials, network or session writes.
    private AccountUser? _securityPreviewUser = new(Guid.NewGuid(), "security_preview",
        "security@example.invalid", true, AppleLinked: true, HasPassword: false);
    private const string SecurityPreviewPassword = "fictional-ui-password";

    private async Task<object?> TryAccountSecurityPreviewAsync(string command, JsonElement args)
    {
        if (Foundation.NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.nativepreview"
            || !Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-account-security")) return null;
        switch (command)
        {
            case "settings.account.get": return SecurityPreviewStatus();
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
                    || Text(args, "confirmation") is not ("注销账号" or "DELETE"))
                    throw new InvalidOperationException(UiText.Get("请输入“注销账号”确认文字。"));
                await Task.Delay(6000);
                _securityPreviewUser = null;
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                return Data(("message", UiText.Get("账号已注销并退出登录。")));
            case "settings.account.logout":
                _securityPreviewUser = null;
                Publish(Data(("type", "accountChanged"), ("account", SecurityPreviewStatus())));
                return Data(("message", UiText.Get("已退出登录。")));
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

    private AccountStatus SecurityPreviewStatus() => new("https://accounts.example.test", _securityPreviewUser,
        _securityPreviewUser is null ? null : DateTimeOffset.UtcNow.AddDays(1), AccountRegion.International);
}
#endif
