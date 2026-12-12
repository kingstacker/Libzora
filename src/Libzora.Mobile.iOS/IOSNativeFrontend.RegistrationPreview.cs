#if LIBZORA_SWIFT_UI && DEBUG
using System.Text.Json;
using Libzora.Core;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    // Deterministic, in-memory UI fixture. Never contacts an account service,
    // writes a session or grants rights, and does not exist in release builds.
    private AccountRegistrationPending? _registrationPreviewPending;
    private AccountUser? _registrationPreviewUser;
    private string _registrationPreviewUsername = "";
    private string _registrationPreviewEmail = "";
    private long _registrationPreviewGeneration = 1;
    private AccountRegion _registrationPreviewRegion = AccountRegion.International;

    private bool TryRegistrationPreview(string command, JsonElement args, out object result)
    {
        result = null!;
        if (Foundation.NSBundle.MainBundle.BundleIdentifier != "com.kingstacker.libzora.nativepreview" || !Foundation.NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-registration")) return false;
        switch (command)
        {
            case "settings.account.get":
                result = PreviewStatus(); return true;
            case "settings.account.select":
                _registrationPreviewRegion = (AccountRegion)args.GetProperty("region").GetInt32();
                _registrationPreviewGeneration++;
                _registrationPreviewPending = null; _registrationPreviewUser = null;
                result = PreviewStatus(); return true;
            case "settings.account.reset.request":
                // Open the reset form for keyboard tests. Never send mail or accept a reset.
                result = Data(("message", ""), ("retryAfterSeconds", 60)); return true;
            case "settings.account.register":
            {
                var targetRegion = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("region", out var regionArg)
                    ? (AccountRegion)regionArg.GetInt32()
                    : _registrationPreviewRegion;
                if (!AccountAvailability.IsAccountAvailable(targetRegion))
                    throw new InvalidOperationException(UiText.Get("中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。"));
                _registrationPreviewRegion = targetRegion;
                _registrationPreviewUsername = Text(args, "username"); _registrationPreviewEmail = Text(args, "email");
                _registrationPreviewPending = new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(15));
                result = _registrationPreviewPending; return true;
            }
            case "settings.account.register.resume":
                if (_registrationPreviewPending is not { } saved || saved.ExpiresAt <= DateTimeOffset.UtcNow ||
                    !string.Equals(_registrationPreviewEmail, Text(args, "email"), StringComparison.OrdinalIgnoreCase) ||
                    _registrationPreviewRegion != (AccountRegion)args.GetProperty("region").GetInt32() ||
                    _registrationPreviewGeneration != args.GetProperty("expectedSessionGeneration").GetInt64())
                    throw new InvalidOperationException(UiText.Get("没有找到匹配项"));
                result = saved; return true;
            case "settings.account.register.confirm":
                if (!AccountAvailability.IsAccountAvailable(_registrationPreviewRegion))
                    throw new InvalidOperationException(UiText.Get("中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。"));
                if (_registrationPreviewPending?.RegistrationId != Guid.Parse(Text(args, "registrationId")))
                    throw new InvalidOperationException(UiText.Get("注册验证已过期，请返回修改并重新注册。"));
                if (Text(args, "code") is not ("123456" or "12345678"))
                    throw new InvalidOperationException(UiText.Get("注册验证码不正确，请检查邮件中的验证码。"));
                _registrationPreviewGeneration++;
                _registrationPreviewUser = new(Guid.NewGuid(), _registrationPreviewUsername, _registrationPreviewEmail, true);
                _registrationPreviewPending = null; result = PreviewStatus(); return true;
            case "settings.account.register.resend":
                if (!AccountAvailability.IsAccountAvailable(_registrationPreviewRegion))
                    throw new InvalidOperationException(UiText.Get("中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。"));
                if (_registrationPreviewPending?.RegistrationId != Guid.Parse(Text(args, "registrationId")))
                    throw new InvalidOperationException(UiText.Get("注册验证已过期，请返回修改并重新注册。"));
                _registrationPreviewPending = _registrationPreviewPending with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
                result = _registrationPreviewPending; return true;
            case "settings.membership.get":
            case var name when name.StartsWith("settings.account.", StringComparison.Ordinal):
                throw new InvalidOperationException(UiText.Get("账号服务暂时不可用，请稍后重试。"));
        }
        return false;
    }

    private AccountStatus PreviewStatus() => new("http://127.0.0.1:5089", _registrationPreviewUser,
        _registrationPreviewUser is null ? null : DateTimeOffset.UtcNow.AddDays(1), _registrationPreviewRegion) { SessionGeneration = _registrationPreviewGeneration };
}
#endif
