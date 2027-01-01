using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Real server authentication, with a protected, device-local session.</summary>
public sealed partial class AccountService : IDisposable
{
    public static string DefaultServerUrl => AccountRegions.DefaultServerUrl(AccountRegion.International);
    private readonly AppPaths _paths;
    private readonly DynamicAccountProxy _proxy = new();
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly AccountSessionStore _store;
    private readonly DeviceIdentityStore _identity;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposal = new();
    internal CancellationToken DisposalToken => _disposal.Token;
    private readonly TimeProvider _clock;
    private readonly AccountRegion? _dataRegion;
    private readonly Func<AccountRegion, string> _defaultServerUrl;
    private readonly bool _enforceRegionalAvailability;
    private readonly bool _productionAccounts;
    private readonly bool _appleStoreKitSandbox;
    private readonly bool _officialCloudSandboxQa;
    private readonly bool _officialCloudProduct;
    private readonly bool _officialCloudProductSandbox;
    private static bool FullBeta => AccountServerEndpoints.IsFullBetaBuild;
    private bool IsOfficialCloudSandbox => FullBeta || _officialCloudSandboxQa || _officialCloudProductSandbox;
    private bool _loaded;
    private AccountStatus? _statusSnapshot;
    internal readonly InFlightQuery<AccountChangeScope, DeviceFeatureStatus> DeviceReads = new();
    private AccountRegion _region = AccountRegion.International;
    private Dictionary<AccountRegion, RegionalAccountConnection> _connections = [];
    private string _serverUrl = "";
    private AccountSessionResponse? _session;
    private long _sessionGeneration;
    private PendingPasswordResetScope? _pendingPasswordReset;
    private bool _localClearPending;

    private sealed record PendingPasswordResetScope(string Endpoint, AccountRegion Region, string Identifier, DateTimeOffset ExpiresAt);

    public AccountService(AppPaths paths, ISecretProtector protector, HttpClient? http = null, TimeProvider? clock = null,
        AccountRegion? dataRegion = null, Func<AccountRegion, string>? defaultServerUrl = null,
        bool enforceRegionalAvailability = true, bool officialCloudSandboxQa = false,
        bool officialCloudProduct = false, bool officialCloudProductSandbox = false,
        bool requireProductionAccounts = false, bool requireAppleStoreKitSandbox = false,
        bool requireInternalBetaForCloudSync = false)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _productionAccounts = AccountServerEndpoints.IsProductionBuild || requireProductionAccounts;
        _appleStoreKitSandbox = AccountServerEndpoints.IsAppleStoreKitSandboxBuild || requireAppleStoreKitSandbox;
        if (FullBeta && (_productionAccounts || _appleStoreKitSandbox || officialCloudSandboxQa
            || (officialCloudProduct && !officialCloudProductSandbox)))
            throw new InvalidOperationException("Full Beta cannot be combined with another account or storage channel.");
        if (_productionAccounts && (_appleStoreKitSandbox || officialCloudSandboxQa || officialCloudProductSandbox)
            || _appleStoreKitSandbox && (officialCloudSandboxQa || officialCloudProduct || officialCloudProductSandbox))
            throw new InvalidOperationException("Production, Apple sandbox and official cloud sandbox cannot be combined.");
        // Re-use the same installed device identity and local library/key
        // root. Only account operation sidecars are partitioned by channel.
        var sidecars = FullBeta || _productionAccounts || _appleStoreKitSandbox
            ? new AppPaths(Path.Combine(paths.Root, "account-local", FullBeta ? "full-beta" : _productionAccounts ? "production" : "apple-sandbox"))
            : paths;
        _personalSync = new(sidecars, protector);
        _deletionReceipts = new(sidecars, protector);
        _identity = new(paths, protector);
        _registrationStore = new(sidecars, protector);
        _ownsHttp = http is null;
        // A redirect must never forward a password or a bearer token to another host.
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = false,
            UseCookies = !FullBeta,
            UseProxy = true,
            Proxy = _proxy
        }) { Timeout = TimeSpan.FromSeconds(30) };
        _clock = clock ?? TimeProvider.System;
        _dataRegion = dataRegion;
        _defaultServerUrl = defaultServerUrl ?? AccountRegions.DefaultServerUrl;
        _enforceRegionalAvailability = enforceRegionalAvailability;
        _officialCloudProduct = officialCloudProduct && dataRegion == AccountRegion.International
            && !officialCloudSandboxQa;
        _officialCloudProductSandbox = _officialCloudProduct && officialCloudProductSandbox;
        RequireInternalBetaForCloudSync = requireInternalBetaForCloudSync;
#if DEBUG
        _officialCloudSandboxQa = officialCloudSandboxQa && OperatingSystem.IsMacOS()
            && Environment.GetEnvironmentVariable("LIBZORA_ENABLE_OFFICIAL_CLOUD_QA") == "1"
            && Guid.TryParseExact(Environment.GetEnvironmentVariable("LIBZORA_OFFICIAL_CLOUD_QA_PROFILE"), "N", out var isolated)
            && isolated != Guid.Empty;
#endif
        _store = new(paths, protector, _productionAccounts,
            _productionAccounts || _appleStoreKitSandbox || IsOfficialCloudSandbox || AccountServerEndpoints.IsDesktopFixture ? AllowsAccountEndpoint : null,
            appleSandbox: _appleStoreKitSandbox, fullBeta: FullBeta);
    }

    internal TimeProvider Clock => _clock;
    public AppPaths InstallationPaths => _paths;
    /// <summary>True when memory session was cleared but the disk write failed; next mutation retries persistence.</summary>
    public bool HasPendingLocalClear => _localClearPending;

    public event EventHandler<AccountDeviceInvalidatedEventArgs>? DeviceInvalidated;
    /// <summary>Canonical local status, including successful changes and signed-out region/endpoint.</summary>
    public event EventHandler<AccountStatus>? StatusChanged;
    // Under the account gate: discard the previous local-only grant. Only a
    // structurally valid session reaching its own expiry may detach a buyout.
    public event Action<AccountStatus?, string?>? LocalGrantEnding;
    // Also receives device checks made by the monitor, which has its own membership service.
    public event Action<AccountStatus, DeviceFeatureStatus>? MembershipChecked;
    internal void NotifyMembershipChecked(AccountStatus scope, DeviceFeatureStatus status) =>
        MembershipChecked?.Invoke(scope, status);
    public Task<DeviceEnrollmentRequest> GetDeviceAsync(CancellationToken token = default) => _identity.GetAsync(token);

    private void EnsureRegionAvailable(AccountRegion region)
    {
        if ((_enforceRegionalAvailability || _productionAccounts || _appleStoreKitSandbox || IsOfficialCloudSandbox)
            && !AccountAvailability.IsAccountAvailable(region))
            throw new InvalidOperationException("中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。");
    }

    // Only an explicit selection can change the active region. Check under _gate.
    private void RequireAuthenticationScope(string endpoint, AccountRegion? expectedRegion, long? generation)
    {
        EnsureRegionAvailable(_region);
        CheckAccountEndpoint(_region, AccountValidation.ServerUri(endpoint));
        if ((expectedRegion != null || generation != null)
            && (expectedRegion != _region || generation != _sessionGeneration || endpoint != _serverUrl))
            throw new InvalidOperationException("请求已取消。");
    }

    private async Task EnsureMemberSuccessAsync(HttpResponseMessage response, CancellationToken token,
        AccountErrorContext context = AccountErrorContext.General)
    {
        if (response.IsSuccessStatusCode) return;
        if (IsSessionInvalidationFailure(response))
        {
            await InvalidateAsync(token);
            throw new DeviceFeatureRequiredException("此设备已退出登录或账号已失效，请重新登录。");
        }
        ThrowMemberApiFailure(response, context);
    }

    private void ThrowMemberApiFailure(HttpResponseMessage response, AccountErrorContext context)
    {
        var code = TryGetHeaderErrorCode(response);
        if (SecurityApiMessage(code, context) is { } securityMessage)
            throw new AccountApiException(securityMessage, code!, RetrySeconds(response));
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new AccountApiException(ApiMessage(code) ?? "尝试次数过多，请稍后再试。", code ?? "rate_limited", RetrySeconds(response));
        var message = ApiMessage(code);
        if (code is "membership_required" or "plus_required") throw new DeviceFeatureRequiredException(message!);
        throw new InvalidOperationException(message ?? "账号服务暂时不可用，请稍后重试。");
    }

    private async Task InvalidateAsync(CancellationToken token, bool expiredNaturally = false, string? reason = null)
    {
        var hadSession = _session is not null;
        try
        {
            await SetAsync(_serverUrl, null, token, expiredNaturally);
        }
        catch (InvalidOperationException)
        {
            if (!_localClearPending) throw;
            return; // The persistence failure already notified observers.
        }
        if (hadSession)
            DeviceInvalidated?.Invoke(this, new(_localClearPending
                ? "此设备已退出登录或会话已过期，但清除本地缓存失败，请检查存储空间后重新登录。"
                : reason ?? "此设备已退出登录或会话已过期，请重新登录。"));
    }

    private static string? TryGetHeaderErrorCode(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Libzora-Error", out var values) ? values.FirstOrDefault() : null;

    private static bool IsSessionInvalidationFailure(HttpResponseMessage response)
    {
        var code = TryGetHeaderErrorCode(response);
        if (code is "account_banned" or "device_mismatch" or "session_revoked" or "session_expired" or "token_invalid")
            return true;
        return response.StatusCode == HttpStatusCode.Unauthorized
            && !IsAppleReauthenticationFailure(response)
            && !IsPasswordVerificationFailure(response);
    }

    private static bool IsAppleReauthenticationFailure(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Libzora-Error", out var codes)
        && codes.Any(code => code is "apple_token_invalid" or "apple_reauth_required" or "apple_account_mismatch" or "apple_challenge_invalid");

    private static bool IsPasswordVerificationFailure(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Libzora-Error", out var codes)
        && codes.Any(code => code is "current_password_incorrect" or "current_password_required");

    private static string? ApiMessage(string? code) => code switch
    {
        "profile_changes_daily_limit" => "头像和伙伴名称每天合计最多修改 10 次，UTC 00:00 后可再试。",
        "device_limit_reached" => UiText.Get("此账号已登录 {0} 台设备，请在已登录设备的账号页踢出旧设备，再登录。", MemberEntitlements.DeviceLimit),
        "device_blocked" => "此设备已被管理员停用，请联系管理员。",
        "device_mismatch" => "本机设备身份已改变，请重新登录。",
        "session_revoked" or "session_expired" or "token_invalid" => "会话已失效，请重新登录。",
        "invalid_device" => "设备信息无效，请检查系统密钥库或更新客户端。",
        "beta_invitation_required" => UiText.Get("此账号未获公测邀请。"),
        "beta_capacity_reached" => UiText.Get("本轮测试名额已满，仍可使用本地阅读功能。"),
        "beta_account_access_expired" => UiText.Get("测试资格已到期，仍可使用本地阅读功能。"),
        "beta_expired" => UiText.Get("公测已结束，本地书库仍可使用。"),
        "beta_read_only" => UiText.Get("公测云空间已只读，请及时导出备份。"),
        "beta_purchase_disabled" => UiText.Get("公测账号不支持购买。"),
        "membership_required" => MemberEntitlements.SyncRequirement,
        "official_cloud_removed" or "plus_required" or "pro_required" or "traffic_quota_exceeded"
            or "new_user_traffic_exceeded" or "metadata_traffic_exceeded" or "storage_quota_exceeded"
            or "download_link_used" or "transfer_expired" or "download_rate_limited" or "cloud_retention_due"
            => MemberEntitlements.AccountCloudRequirement,
        "invalid_membership" => "账号服务返回了无效的响应。",
        "rate_limited" => "请求过于频繁，请稍后再试。",
        "registration_disabled" => UiText.Get("注册暂未上线，仍可使用本地阅读和备份。"),
        "apple_credential_refresh_required" => UiText.Get("请先用已绑定的 Apple 账户重新登录，再申请注销。"),
        "erasure_apple_operation_pending" => UiText.Get("正在处理 Apple 解绑，请稍后再申请注销。"),
        "cloud_purge_pending" => UiText.Get("正在清理云数据，请稍后再申请注销。"),
        "registration_not_allowed" => UiText.Get("当前仅开放受邀邮箱注册，请联系管理员。"),
        "registration_limit_reached" => "此网络的注册次数已达上限，请稍后再试或联系管理员。",
        "registration_blocked" => "此网络或账号信息暂不支持注册，请联系管理员。",
        "invalid_registration_code" => "注册验证码不正确，请检查邮件中的验证码。",
        "registration_delivery_pending" => "验证码发送请求已受理，请查收邮件。",
        "registration_expired" => "注册验证已过期，请返回修改并重新注册。",
        "email_rate_limited" => "验证码发送过于频繁，请等待冷却结束后重试。",
        "registration_pending_limit" => "此网络待验证的注册过多，请稍后再试。",
        "registration_already_completed" => "注册已完成，请返回登录。",
        "username_blocked" => "此用户名暂不可用，请选择其他用户名。",
        "trial_unavailable" => "此账号已领取过试用、已有买断订阅或历史功能权益，不能再次领取。",
        "region_mismatch" => "账号服务区域不匹配，请检查所选区域。",
        "username_exists" => "该用户名已注册，请换一个用户名。",
        "email_exists" => "该邮箱已被其他账号使用。",
        "email_required" => "注册时必须填写邮箱。",
        "email_change_not_allowed" => "注册邮箱不可修改。",
        "invalid_email" => "请输入有效的邮箱地址。",
        "invalid_username" => "用户名需为 3–32 位字母、数字、点、下划线或连字符。",
        "invalid_avatar" => "所选头像无效，请重新选择。",
        "current_password_required" => "请输入当前密码。",
        "current_password_incorrect" => "当前密码不正确。",
        "invalid_password" => "密码需为 8–128 位，且不能全部为空格。",
        "confirmation_password_required" => "请输入确认登录密码。",
        "passwords_do_not_match" => "两次输入的密码不一致。",
        "password_unchanged" => "新密码不能与当前密码相同。",
        "invalid_reset_code" => "验证码无效或已过期，请重新获取。",
        "invalid_email_code" => "邮箱验证码无效或已过期，请重新获取。",
        "email_unavailable" => "邮件服务暂不可用，请稍后再试。",
        "email_not_set" => "此账号未设置注册邮箱，无法验证或找回密码。",
        "confirmation_required" => "请输入“注销账号”确认文字。",
        "apple_authorization_code_required" => "未能获取 Apple 授权码，请重试。",
        "apple_challenge_invalid" => "Apple 验证请求已过期或无效，请重试。",
        "apple_token_invalid" => "Apple 身份验证无效或已过期，请重试。",
        "apple_already_bound" => "此 Apple 账号已绑定其他 Libzora 账号。",
        "apple_not_bound" => "当前账号尚未绑定 Apple ID。",
        "apple_unbind_requires_password" => "请先设置登录密码后再解绑 Apple ID，以免无法登录。",
        "apple_login_disabled" => "当前账号服务暂未开启 Apple 登录。",
        "apple_login_unavailable" => "Apple 登录暂时不可用，请稍后重试。",
        "apple_exchange_unavailable" => "Apple 身份验证服务暂时不可用，请稍后重试。",
        "apple_reauth_required" => "请重新通过 Apple 验证身份后再继续操作。",
        "apple_account_mismatch" => "验证的 Apple ID 与当前账号不匹配，请使用绑定此账号的 Apple ID。",
        _ => null
    };

    public async Task<AccountStatus> SelectRegionAsync(AccountRegion region, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(region)) throw new ArgumentOutOfRangeException(nameof(region));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            return await SelectRegionCoreAsync(region, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private async Task<AccountStatus> SelectRegionCoreAsync(AccountRegion region, CancellationToken cancellationToken)
    {
        var connection = ResolveConnection(region, _connections.GetValueOrDefault(region));
        var updated = new Dictionary<AccountRegion, RegionalAccountConnection>(_connections) { [region] = connection };
        var saved = await _store.SaveAsync(region, updated, cancellationToken, newAuthentication: false, updateConnection: false,
            selectRegion: true);
        connection = ResolveConnection(region, saved.GetValueOrDefault(region));
        if (_region != region || _session?.Token != connection.Session?.Token || _session?.User.Id != connection.Session?.User.Id
            || connection.Session is not null && _connections.GetValueOrDefault(region)?.AuthenticationRevision != connection.AuthenticationRevision)
        {
            LocalGrantEnding?.Invoke(null, null);
            _pendingRegistration = null;
            _pendingPasswordReset = null;
            AdvanceAccountSession();
        }
        _lockedSession = null;
        _localClearPending = false;
        _connections = saved; _region = region;
        _serverUrl = connection.ServerUrl; _session = connection.Session;
        await LoadAsync(cancellationToken);
        var status = Status();
        StatusChanged?.Invoke(this, status);
        return status;
    }

    /// <summary>Legacy callers cannot create an official-cloud connection.</summary>
    public Task<S3SyncSettings> CreateSyncSettingsAsync(S3SyncSettings current, CancellationToken cancellationToken = default) =>
        Task.FromException<S3SyncSettings>(new InvalidOperationException(MemberEntitlements.AccountCloudRequirement));

    public async Task EnsureSyncRegionAsync(AccountRegion dataRegion, CancellationToken token = default)
    {
        var status = await GetStatusAsync(cancellationToken: token);
        if (status.Region != dataRegion || status.RequiresDataRestart)
            throw new InvalidOperationException("区域已切换，请重新打开应用后使用该区域的独立书库和同步。");
    }

    /// <summary>Fail-closed source compatibility: no feedback content is read or sent.</summary>
    public Task<FeedbackReceipt> SubmitFeedbackAsync(FeedbackDraft draft, IReadOnlyList<FeedbackImage> images,
        CancellationToken cancellationToken = default) =>
        SubmitFeedbackAsync(draft, images, softwareLog: null, cancellationToken);

    public Task<FeedbackReceipt> SubmitFeedbackAsync(FeedbackDraft draft, IReadOnlyList<FeedbackImage> images,
        string? softwareLog, CancellationToken cancellationToken = default) =>
        Task.FromException<FeedbackReceipt>(FeedbackRemoved());

    /// <summary>The retired account-server feedback list is never requested.</summary>
    public Task<FeedbackItem[]> GetFeedbackAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<FeedbackItem[]>([]);

    public Task<FeedbackItem> GetFeedbackAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromException<FeedbackItem>(FeedbackRemoved());

    private static InvalidOperationException FeedbackRemoved() =>
        new(UiText.Get("账号服务不接收反馈、截图或日志，请使用 GitHub Issues。"));

    public async Task<AccountStatus> SignInAsync(string serverUrl, string username, string password,
        bool register = false, CancellationToken cancellationToken = default, string? email = null, string? confirmPassword = null,
        string? captcha = null, AccountRegion? expectedRegion = null, long? expectedSessionGeneration = null)
    {
        // Fail closed for callers of the former immediate-registration API.
        if (register) throw new InvalidOperationException("请先完成邮箱验证码验证后再登录。");
        var endpoint = AccountValidation.ServerUri(serverUrl).AbsoluteUri.TrimEnd('/');
        username = username.Trim();
        if (!AccountValidation.IsLogin(username))
            throw new ArgumentException("请输入有效的用户名或邮箱。");
        email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        if (email is not null && !AccountValidation.IsEmail(email)) throw new ArgumentException("请输入有效的邮箱地址。");
        if (!AccountValidation.IsPassword(password))
            throw new ArgumentException("密码需为 8–128 位，且不能全部为空格。");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await LoadAsync(cancellationToken);
            RequireAuthenticationScope(endpoint, expectedRegion, expectedSessionGeneration);
            var device = await _identity.GetAsync(cancellationToken);
            using var request = Request(HttpMethod.Post, endpoint, "login");
            request.Content = JsonContent.Create(new AccountCredentials
            {
                Username = username, Email = email, Password = password,
                Region = _region,
                DeviceId = device.DeviceId, DeviceName = device.DeviceName, Platform = device.Platform, TurnstileToken = captcha
            }, AccountJsonContext.Default.AccountCredentials);
            using var response = await SendAsync(request, cancellationToken);
            EnsureSuccess(response, AccountErrorContext.Login);
            var (session, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionResponse, cancellationToken);
            ValidateSessionResponse(session, _region);
            await SetAsync(endpoint, session, cancellationToken, newAuthentication: true);
            await SyncLocalAvatarCacheAsync(_region, session.User.Id, session.User.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountStatus> UpdateProfileAsync(string username, string currentPassword, CancellationToken token = default,
        AppleSignInCredential? appleCredential = null, AccountChangeScope? expectedScope = null)
    {
        username = username.Trim();
        if (!AccountValidation.IsUsername(username)) throw new ArgumentException("用户名需为 3–32 位字母、数字、点、下划线或连字符。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            await RefreshMutationConnectionAsync(token);
            var session = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            token.ThrowIfCancellationRequested();
            token = CancellationToken.None; // Submitted mutations must finish even if their view disappears.
            string? appleToken = null;
            string? appleNonce = null;
            if (session.User.HasPassword)
            {
                if (!AccountValidation.IsPassword(currentPassword)) throw new ArgumentException("请输入当前密码。");
            }
            else
            {
                appleToken = appleCredential?.IdentityToken?.Trim();
                appleNonce = appleCredential?.Nonce?.Trim();
                if (string.IsNullOrEmpty(appleToken))
                    throw new ArgumentException("请通过 Apple 验证身份后再修改用户名。");
                if (string.IsNullOrEmpty(appleNonce))
                    throw new ArgumentException("Apple 验证请求已过期或无效，请重试。");
                currentPassword = "";
            }
            var mutationConnection = _connections.GetValueOrDefault(_region);
            using var request = Request(HttpMethod.Post, _serverUrl, "profile", session.Token);
            request.Content = JsonContent.Create(new AccountProfileUpdate
            {
                Username = username,
                CurrentPassword = currentPassword,
                AppleIdentityToken = appleToken,
                AppleNonce = appleNonce
            }, AccountJsonContext.Default.AccountProfileUpdate);
            using var response = await SendAsync(request, token);
            await EnsureAccountChangeSuccessAsync(response, token);
            var (user, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountUser, token);
            if (user.Id != session.User.Id || user.Username != username || user.Email != session.User.Email)
                throw new InvalidOperationException("账号服务返回了无效的账号资料。");
            var canonicalUser = hasAvatarField ? user : user with { AvatarId = session.User.AvatarId };
            await PersistVerifiedUserAsync(new AccountSessionResponse { Region = _region, User = canonicalUser,
                Token = session.Token, ExpiresAt = session.ExpiresAt }, mutationConnection);
            await SyncLocalAvatarCacheAsync(_region, canonicalUser.Id, canonicalUser.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    public async Task<AccountStatus> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken token = default,
        AccountChangeScope? expectedScope = null, AppleSignInCredential? appleCredential = null)
    {
        if (!AccountValidation.IsPassword(newPassword)) throw new ArgumentException("密码需为 8–128 位，且不能全部为空格。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            await RefreshMutationConnectionAsync(token);
            var current = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            token.ThrowIfCancellationRequested();
            token = CancellationToken.None;
            string? appleToken = null;
            string? appleNonce = null;
            if (current.User.HasPassword)
            {
                if (!AccountValidation.IsPassword(currentPassword)) throw new ArgumentException("请输入当前密码。");
                if (currentPassword == newPassword) throw new ArgumentException("新密码不能与当前密码相同。");
            }
            else
            {
                appleToken = appleCredential?.IdentityToken?.Trim();
                appleNonce = appleCredential?.Nonce?.Trim();
                if (string.IsNullOrEmpty(appleToken))
                    throw new ArgumentException("请通过 Apple 验证身份后再设置登录密码。");
                if (string.IsNullOrEmpty(appleNonce))
                    throw new ArgumentException("Apple 验证请求已过期或无效，请重试。");
                currentPassword = "";
            }
            using var request = Request(HttpMethod.Post, _serverUrl, "password", current.Token);
            request.Content = JsonContent.Create(new AccountPasswordChange
            {
                CurrentPassword = currentPassword,
                NewPassword = newPassword,
                AppleIdentityToken = appleToken,
                AppleNonce = appleNonce
            }, AccountJsonContext.Default.AccountPasswordChange);
            using var response = await SendAsync(request, token);
            await EnsureAccountChangeSuccessAsync(response, token);
            var (session, hasAvatarField) = await ReadWithAvatarPresenceAsync(response, AccountJsonContext.Default.AccountSessionResponse, token);
            ValidateSessionResponse(session, _region, expectedUserId: current.User.Id);
            // The server rotated this device's token and revoked the other devices.
            var canonicalUser = session.User with
            {
                HasPassword = true,
                AvatarId = hasAvatarField ? session.User.AvatarId : current.User.AvatarId
            };
            await SetAsync(_serverUrl, new AccountSessionResponse
            {
                Region = session.Region,
                User = canonicalUser,
                Token = session.Token,
                ExpiresAt = session.ExpiresAt
            }, CancellationToken.None);
            await SyncLocalAvatarCacheAsync(_region, canonicalUser.Id, canonicalUser.AvatarId, hasAvatarField, CancellationToken.None);
            return Status();
        }
        finally { _gate.Release(); }
    }

    public async Task CloseAccountAsync(string currentPassword, string confirmation, CancellationToken token = default,
        AppleSignInCredential? appleCredential = null, AccountChangeScope? expectedScope = null)
    {
        if (confirmation != "停用账号") throw new ArgumentException("请输入“注销账号”确认文字。");
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            await RefreshMutationConnectionAsync(token);
            var session = _session ?? throw new InvalidOperationException("请先登录当前区域的账号。");
            RequireAccountScope(expectedScope);
            token.ThrowIfCancellationRequested();
            token = CancellationToken.None; // Submitted mutations must finish even if their view disappears.
            string? appleToken = null;
            string? appleNonce = null;
            string? appleAuthCode = null;
            if (session.User.HasPassword)
            {
                if (!AccountValidation.IsPassword(currentPassword)) throw new ArgumentException("请输入当前密码。");
            }
            else
            {
                appleToken = appleCredential?.IdentityToken?.Trim();
                appleNonce = appleCredential?.Nonce?.Trim();
                if (string.IsNullOrEmpty(appleToken))
                    throw new ArgumentException("请通过 Apple 验证身份后再注销账号。");
                if (string.IsNullOrEmpty(appleNonce))
                    throw new ArgumentException("Apple 验证请求已过期或无效，请重试。");
                appleAuthCode = string.IsNullOrWhiteSpace(appleCredential?.AuthorizationCode) ? null : appleCredential!.AuthorizationCode!.Trim();
                currentPassword = "";
            }
            using var request = Request(HttpMethod.Post, _serverUrl, "close", session.Token);
            request.Content = JsonContent.Create(new AccountClosureRequest
            {
                CurrentPassword = currentPassword,
                Confirmation = confirmation,
                AppleIdentityToken = appleToken,
                AppleNonce = appleNonce,
                AppleAuthorizationCode = appleAuthCode
            }, AccountJsonContext.Default.AccountClosureRequest);
            using var response = await SendAsync(request, token);
            await EnsureAccountChangeSuccessAsync(response, token);
            await SetAsync(_serverUrl, null, CancellationToken.None);
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureAccountChangeSuccessAsync(HttpResponseMessage response, CancellationToken token,
        AccountErrorContext context = AccountErrorContext.General)
    {
        if (IsSessionInvalidationFailure(response))
        {
            await InvalidateAsync(token);
            if (TryGetHeaderErrorCode(response) == "account_banned")
                throw new InvalidOperationException("此账号已被封禁，请联系管理员。");
            if (TryGetHeaderErrorCode(response) == "device_mismatch")
                throw new InvalidOperationException("本机设备身份已改变，请重新登录。");
            throw new InvalidOperationException("会话已失效，请重新登录。");
        }
        EnsureSuccess(response, context);
    }

    private async Task RefreshMutationConnectionAsync(CancellationToken token)
    {
        // Coordinate the content revision before sending a mutation. Do not
        // adopt another login or region's bearer token merely to finish an old form.
        var (_, persisted) = await _store.LoadAsync(token);
        var previous = _connections.GetValueOrDefault(_region);
        var latest = persisted.GetValueOrDefault(_region);
        if (previous?.Session is { } current && latest?.Session is { } saved
            && current.Token == saved.Token && current.User.Id == saved.User.Id
            && previous.ServerUrl == latest.ServerUrl && previous.AuthenticationRevision == latest.AuthenticationRevision)
        {
            _connections[_region] = latest;
            _session = latest.Session;
            _serverUrl = latest.ServerUrl;
        }
    }

    private string DefaultEndpoint(AccountRegion region) => _productionAccounts
        ? AccountServerEndpoints.Resolve(region, environmentOverride: null)
        : (IsOfficialCloudSandbox || _appleStoreKitSandbox) && region == AccountRegion.International
            ? OfficialCloudEndpoints.Control(sandbox: true)
            : AccountValidation.ServerUri(_defaultServerUrl(region)).AbsoluteUri.TrimEnd('/');

    private bool AllowsAccountEndpoint(AccountRegion region, Uri endpoint) =>
        AccountServerEndpoints.IsDesktopFixture && AccountServerEndpoints.IsProductionHost(endpoint)
        ? false
        : _productionAccounts
        ? AccountServerEndpoints.IsProductionOrigin(region, endpoint)
        : !IsOfficialCloudSandbox && !_appleStoreKitSandbox
            || OfficialCloudQaProviderFactory.IsSandboxAccountEndpoint(region, endpoint);

    private void CheckAccountEndpoint(AccountRegion region, Uri endpoint)
    {
        if (!AllowsAccountEndpoint(region, endpoint))
            throw new InvalidOperationException(UiText.Get("当前构建仅支持本环境的官方账号服务。"));
    }

    private RegionalAccountConnection ResolveConnection(AccountRegion region, RegionalAccountConnection? connection)
    {
        if (connection is null || !AllowsAccountEndpoint(region, AccountValidation.ServerUri(connection.ServerUrl)))
            return new(DefaultEndpoint(region), null, true);
        // Keep the original endpoint and revisions for a possible clear while locked.
        if (connection.SecretUnavailable) return connection;
        var followsDefault = connection.UsesDefaultServerUrl
            ?? AccountServerEndpoints.IsLegacyDevelopmentDefault(region, connection.ServerUrl);
        // A stored token is always bound to its stored server, even if a release
        // or environment override changes the configured default endpoint.
        if (connection.Session is null && followsDefault)
            return new(DefaultEndpoint(region), null, true, revision: connection.Revision, authenticationRevision: connection.AuthenticationRevision);
        return new(connection.ServerUrl, connection.Session, followsDefault, connection.ProtectedSession, connection.Revision, connection.AuthenticationRevision);
    }

    private async Task SetAsync(string server, AccountSessionResponse? session, CancellationToken token,
        bool expiredNaturally = false, bool newAuthentication = false, RegionalAccountConnection? expectedConnection = null)
    {
        var previous = expectedConnection ?? _connections.GetValueOrDefault(_region);
        var followsDefault = previous is not null && string.Equals(previous.ServerUrl, server, StringComparison.Ordinal)
            ? previous.UsesDefaultServerUrl == true
            : string.Equals(DefaultEndpoint(_region), server, StringComparison.Ordinal);

        // Clearing a session disables the in-memory credential and notifies UI first,
        // so disk/lock failures can never leave a revoked or signed-out token active in memory.
        if (session is null)
        {
            if (expiredNaturally && _session is not null)
                LocalGrantEnding?.Invoke(Status(), LocalPerksSessionBinding());
            else
                LocalGrantEnding?.Invoke(null, null);
            var cleared = new RegionalAccountConnection(server, null, followsDefault, protectedSession: null, previous?.Revision, previous?.AuthenticationRevision);
            var updated = new Dictionary<AccountRegion, RegionalAccountConnection>(_connections) { [_region] = cleared };
            if (_session is not null || _lockedSession is not null || _serverUrl != server)
                AdvanceAccountSession();
            _lockedSession = null;
            _connections = updated;
            _serverUrl = cleared.ServerUrl;
            _session = null;
            ForgetRegistration();
            _pendingPasswordReset = null;
            _localClearPending = true;
            NotifyStatusChanged();
            Exception? persistFailure = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    _connections = await _store.SaveAsync(_region, _connections, CancellationToken.None, newAuthentication: false, expectedConnection: previous);
                    _localClearPending = false;
                    persistFailure = null;
                    break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
                {
                    persistFailure = error;
                }
            }
            if (persistFailure is not null)
            {
                _localClearPending = true;
                const string message = "本机当前登录已停用，但清除本地会话文件失败，请检查存储空间后重试。";
                DeviceInvalidated?.Invoke(this, new(message));
                throw new InvalidOperationException(message, persistFailure.InnerException is AggregateException aggregate ? aggregate : persistFailure);
            }
            return;
        }

        if (session.User.CompanionNames is { } names && !CompanionNames.Valid(names))
            throw new InvalidOperationException("账号服务返回了无效的账号资料。");
        if (session.User.CompanionNames is null && !newAuthentication && _session?.User.Id == session.User.Id
            && _session.Token == session.Token && _serverUrl == server && _session.User.CompanionNames is { } cachedNames)
            session = new AccountSessionResponse { Region = session.Region, User = session.User with { CompanionNames = cachedNames },
                Token = session.Token, ExpiresAt = session.ExpiresAt };
        var connection = new RegionalAccountConnection(server, session, followsDefault, protectedSession: null, previous?.Revision, previous?.AuthenticationRevision);
        var next = new Dictionary<AccountRegion, RegionalAccountConnection>(_connections) { [_region] = connection };
        var saved = await _store.SaveAsync(_region, next, token, newAuthentication: newAuthentication, expectedConnection: previous);
        connection = ResolveConnection(_region, saved.GetValueOrDefault(_region));
        _lockedSession = null;
        _localClearPending = false;
        if (_session?.User.Id != connection.Session?.User.Id || _serverUrl != connection.ServerUrl) LocalGrantEnding?.Invoke(null, null);
        // A new authentication also invalidates confirmations when a server reuses the token.
        if (_session?.Token != connection.Session?.Token || _session?.User.Id != connection.Session?.User.Id || _serverUrl != connection.ServerUrl
            || _connections.GetValueOrDefault(_region)?.AuthenticationRevision != connection.AuthenticationRevision)
            AdvanceAccountSession();
        _connections = saved;
        _serverUrl = connection.ServerUrl;
        _session = connection.Session;
        ForgetRegistration();
        _pendingPasswordReset = null;
        NotifyStatusChanged();
    }

    private void NotifyStatusChanged()
    {
        var status = Status(); // Publish even when there are no event subscribers.
        StatusChanged?.Invoke(this, status);
    }

    private AccountStatus Status()
    {
        var status = new AccountStatus(_serverUrl, _session?.User, _session?.ExpiresAt, _region,
            _dataRegion is { } region && region != _region) { SessionGeneration = _sessionGeneration };
        // A locked cold start is provisional. Even a local-only read after unlock must retry.
        Volatile.Write(ref _statusSnapshot, _lockedSession is null ? status : null);
        return status;
    }

    private HttpRequestMessage Request(HttpMethod method, string server, string action, string? bearer = null)
    {
        EnsureRegionAvailable(_region);
        var endpoint = AccountValidation.ServerUri(server);
        if (_enforceRegionalAvailability && endpoint.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("请输入有效的账号服务地址。");
        CheckAccountEndpoint(_region, endpoint);
        var request = new HttpRequestMessage(method, new Uri(endpoint, "api/accounts/" + action));
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (IsOfficialCloudSandbox && !FullBeta) request.Headers.Add("X-Libzora-Official-Cloud-QA", "1");
        request.Headers.Add("X-Libzora-Region", AccountRegions.Slug(_region));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(UiText.CurrentLanguage));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        try { return await SendCaptchaAwareAsync(request, token); }
        catch (HttpRequestException) { throw new InvalidOperationException("无法连接账号服务，请检查服务地址和网络。"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("账号服务连接超时，请稍后重试。"); }
    }

    // For unlocked read-only requests that never enter the interactive CAPTCHA retry path.
    private async Task<HttpResponseMessage> SendControlWithoutCaptchaAsync(HttpRequestMessage request, CancellationToken token)
    {
        try { return await SendControlAsync(request, token); }
        catch (HttpRequestException e) when (e.StatusCode is null && e.HttpRequestError is
            HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown)
        { throw new InvalidOperationException("无法连接账号服务，请检查服务地址和网络。", new TemporaryAccountOutage()); }
        catch (HttpRequestException) { throw new InvalidOperationException("无法连接账号服务，请检查服务地址和网络。"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("账号服务连接超时，请稍后重试。", new TemporaryAccountOutage()); }
    }

    private void EnsureSuccess(HttpResponseMessage response, AccountErrorContext context)
    {
        if (response.IsSuccessStatusCode) return;
        var code = TryGetHeaderErrorCode(response);
        if (code == "account_banned")
            throw new InvalidOperationException("此账号已被封禁，请联系管理员。");
        if (SecurityApiMessage(code, context) is { } securityMessage)
            throw new AccountApiException(securityMessage, code!, RetrySeconds(response));
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var rateLimitMessage = ApiMessage(code) ?? "尝试次数过多，请稍后再试。";
            throw new AccountApiException(rateLimitMessage, code ?? "rate_limited", RetrySeconds(response));
        }
        if (ApiMessage(code) is { } message)
            throw new InvalidOperationException(message);
        throw new InvalidOperationException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "用户名、邮箱或密码错误。",
            HttpStatusCode.Forbidden => "账号服务区域不匹配，请检查所选区域和服务地址。",
            HttpStatusCode.Conflict when context == AccountErrorContext.Registration => "该用户名已注册，请登录或换一个用户名。",
            HttpStatusCode.BadRequest => "账号信息无效，请检查用户名和密码。",
            _ => "账号服务暂时不可用，请检查地址或稍后重试。"
        });
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> metadata, CancellationToken token,
        int maximumBytes = 16 * 1024)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            // Bound replies, including replies from a mistakenly configured server.
            await response.Content.LoadIntoBufferAsync(maximumBytes).WaitAsync(deadline.Token);
            return await response.Content.ReadFromJsonAsync(metadata, deadline.Token)
                ?? throw new InvalidOperationException("账号服务返回了无效的响应。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException("账号服务连接超时，请稍后重试。", new TemporaryAccountOutage()); }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
        { throw new InvalidOperationException("账号服务返回了无效的响应。", new TemporaryAccountOutage()); }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or NotSupportedException)
        { throw new InvalidOperationException("账号服务返回了无效的响应。"); }
    }

    private void AdvanceAccountSession()
    {
        if (_loaded && _session is not null) _personalSync.Clear();
        _sessionGeneration++;
    }

    public void Dispose()
    {
        // Listeners can be created while the shell is shutting down; a
        // cancelled token also immediately stops such late subscriptions.
        _disposal.Cancel();
        OfficialCloudHttpPool.DisposeFor(this);
        if (_ownsHttp) _http.Dispose();
    }
}

public sealed class AccountDeviceInvalidatedEventArgs(string message) : EventArgs
{
    public string Message { get; } = message;
}
