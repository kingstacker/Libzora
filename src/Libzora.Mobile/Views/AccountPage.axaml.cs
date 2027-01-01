using Avalonia.Controls;
using Avalonia.Interactivity;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile.Views;

public partial class AccountPage : UserControl, IShellPage
{
    private enum MembershipLoadState { Idle, Loading, Loaded, Unavailable, TimedOut }

    private readonly AccountService? _accounts;
    private readonly DeviceMembershipService? _membership;
    private readonly MobileShell? _shell;
    private readonly bool? _registrationAvailableOverride;
    private readonly Func<string, string, Task>? _showNoticeDialog;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _loaded;
    private bool _register;
    private bool _busy;
    private bool _membershipLoading;
    private bool _presentingTrial;
    private bool _resetMode;
    private (AccountRegion Region, string ServerUrl, string Identifier)? _resetContext;
    private bool _emailCodeSent;
    private readonly global::Libzora.AccountMailCooldown _mailCooldown = new();
    private AccountStatus? _status;
    private DeviceFeatureStatus? _memberStatus;
    private MembershipLoadState _membershipState;
    private string _membershipError = "";
    private int _membershipGeneration;
    private CancellationTokenSource? _membershipCts;

    public TimeSpan MembershipLoadTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public AccountPage()
    {
        InitializeComponent();
        ApplySecurityLocalization();
    }

    public AccountPage(AccountService accounts, MobileShell shell, DeviceMembershipService? membership = null,
        bool? registrationAvailable = null, Func<string, string, Task>? showNoticeDialog = null)
    {
        _accounts = accounts;
        accounts.CaptchaProvider = ShowAccountCaptchaAsync;
        _membership = membership;
        _shell = shell;
        _registrationAvailableOverride = registrationAvailable;
        _showNoticeDialog = showNoticeDialog;
        InitializeComponent();
        ApplySecurityLocalization();
        UiText.LanguageChanged += OnSecurityLanguageChanged;
        accounts.DeviceInvalidated += OnDeviceInvalidated;
        UsernameBox.TextChanged += OnPasswordResetContextEdited;
        ServerUrlBox.TextChanged += OnPasswordResetContextEdited;
        KeyboardAvoidance.Attach(this, FormScroller, ActionBar);
        Loaded += async (_, _) =>
        {
            SetBusy(true);
            try
            {
                Present(await accounts.GetStatusAsync(validateSession: true, cancellationToken: _lifetime.Token));
                await LoadMembershipAsync(sectionOnly: false);
                _loaded = true;
                if (!IsRegionAccountAvailable && _status?.IsLoggedIn != true)
                    ShowChinaAccountUnavailableNotice(openDialog: true);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (!_lifetime.IsCancellationRequested)
                {
                    try { Present(await accounts.GetStatusAsync(cancellationToken: _lifetime.Token)); }
                    catch (Exception fallback) when (fallback is not OutOfMemoryException) { }
                    _loaded = true;
                    var localized = UiText.Localize(exception.Message);
                    ShowStatus(localized);
                    if (_status?.IsLoggedIn == true && _membership is not null && _memberStatus is null)
                    {
                        _membershipState = MembershipLoadState.Unavailable;
                        _membershipError = localized;
                        PresentMembershipState();
                    }
                    else if (!IsRegionAccountAvailable && _status?.IsLoggedIn != true)
                    {
                        _ = ShowRegionAccountUnavailableDialogAsync();
                    }
                }
            }
            finally { SetBusy(false); }
        };
    }

    private AccountRegion CurrentRegion =>
        _status?.Region
        ?? (ChinaRegionButton?.Classes.Contains("on") == true ? AccountRegion.China : AccountRegion.International);

    private bool IsRegionAccountAvailable => AccountAvailability.IsAccountAvailable(CurrentRegion);

    private bool IsRegistrationAvailable =>
        IsRegionAccountAvailable && (_registrationAvailableOverride ?? AccountAvailability.IsRegistrationAvailable(CurrentRegion));

    private bool CanSubmitCurrentAuthAction =>
        !_busy && (!IsRegionAccountAvailable || !_register || IsRegistrationAvailable);

    private void UpdateAuthInputState()
    {
        var allowInput = !_busy && IsRegionAccountAvailable;
        ServerUrlBox.IsEnabled = allowInput;
        UsernameBox.IsEnabled = allowInput;
        RegistrationEmailBox.IsEnabled = allowInput;
        RegistrationResumeButton.Content = "↪ " + UiText.Get("邮箱验证");
        RegistrationResumeButton.IsVisible = IsRegistrationAvailable;
        RegistrationResumeButton.IsEnabled = allowInput;
        PasswordBox.IsEnabled = allowInput;
        ConfirmPasswordBox.IsEnabled = allowInput;
        RegistrationCodeBox.IsEnabled = allowInput && IsRegistrationAvailable;
    }

    private void ShowChinaAccountUnavailableNotice(bool openDialog)
    {
        ShowStatus("中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。");
        if (openDialog) _ = ShowRegionAccountUnavailableDialogAsync();
    }

    private Task ShowRegionAccountUnavailableDialogAsync()
    {
        if (_lifetime.IsCancellationRequested) return Task.CompletedTask;
        var title = UiText.Get("中国区账号暂未上线");
        var message = UiText.Get("中国区账号注册与登录功能暂未上线。当前版本无需账号即可免费使用全部本地功能；如需使用账号功能，请切换到国际区。");
        if (_showNoticeDialog is not null)
            return _showNoticeDialog(title, message);
        if (_shell is not null)
            return _shell.NoticeAsync(title, message);
        return Task.CompletedTask;
    }

    private void ApplySecurityLocalization()
    {
        SetPasswordTitleText.Text = UiText.Get("设置登录密码");
        SetPasswordHintText.Text = UiText.Get("当前账号尚未设置登录密码。设置密码后可在其他平台登录，或解绑 Apple ID。");
        SetPasswordBox.PlaceholderText = UiText.Get("新密码（8–128 位）");
        SetPasswordConfirmBox.PlaceholderText = UiText.Get("确认新密码");
        SetPasswordButton.Content = UiText.Get("设置登录密码");
    }

    private void OnSecurityLanguageChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_lifetime.IsCancellationRequested) ApplySecurityLocalization();
        });

    private void OnDeviceInvalidated(object? sender, AccountDeviceInvalidatedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (_lifetime.IsCancellationRequested) return;
            try { Present(await _accounts!.GetStatusAsync(cancellationToken: _lifetime.Token)); ShowStatus(e.Message); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        });

    private void Present(AccountStatus status)
    {
        if (_status?.User?.Id != status.User?.Id || _status?.Region != status.Region || _status?.ServerUrl != status.ServerUrl
            || _status?.SessionGeneration != status.SessionGeneration)
        {
            CancelMembershipLoad();
            _memberStatus = null;
            _membershipState = MembershipLoadState.Idle;
            _membershipError = "";
            _emailCodeSent = false;
            _resetContext = null;
            _resetMode = false;
            _mailCooldown.Clear();
            EmailCodeBox.Text = "";
            TrialCard.IsVisible = false;
            DeviceListPanel.Children.Clear();
            _presentingTrial = true;
            try { TrialClaimSwitch.IsChecked = false; } finally { _presentingTrial = false; }
        }
        _status = status;
        if (status.User is null || status.User.EmailVerified) { _emailCodeSent = false; EmailCodeBox.Text = ""; }
        ChinaRegionButton.Classes.Set("on", status.Region == AccountRegion.China);
        InternationalRegionButton.Classes.Set("on", status.Region == AccountRegion.International);
        RestartText.IsVisible = status.RequiresDataRestart;
        ServerUrlBox.Text = status.ServerUrl;
        AccountPanel.IsVisible = status.IsLoggedIn;
        SignInPanel.IsVisible = !status.IsLoggedIn;
        RegionPanel.IsVisible = !status.IsLoggedIn;
        ApplyResetMode();
        SignOutButton.IsVisible = status.IsLoggedIn;
        var hasPassword = status.User?.HasPassword ?? true;
        SetPasswordSection.IsVisible = status.IsLoggedIn && !hasPassword;
        CloseAccountSection.IsVisible = status.IsLoggedIn;
        if (!status.IsLoggedIn || !hasPassword)
        {
            CloseAccountFormBorder.IsVisible = false;
            ClosePasswordBox.Text = "";
            CloseConfirmationBox.Text = "";
        }
        MembershipPanel.IsVisible = status.IsLoggedIn && _membership is not null;
        ActivationPanel.IsVisible = true;
        UsernameText.Text = status.User?.Username;
        ServerText.Text = AccountRegions.DisplayName(status.Region) + " · " + status.ServerUrl;
        ExpiryText.Text = status.ExpiresAt is { } expiry ? $"会话有效至 {expiry.LocalDateTime:yyyy/MM/dd}" : "";
        if (status.IsLoggedIn) { _resetMode = false; _resetContext = null; ClearPasswords(); ClearRegistration(); ApplyResetMode(); }
        PresentEmailVerification();
        PresentMembershipState();
    }

    private void ApplyResetMode()
    {
        var regionAvailable = IsRegionAccountAvailable;
        var registrationAvailable = IsRegistrationAvailable;
        var pending = _registration.Pending is not null;
        ResetPanel.IsVisible = _resetMode && !pending && regionAvailable;
        RegistrationCodePanel.IsVisible = pending && regionAvailable;
        ServerAddressPanel.IsVisible = !pending;
        LoginIdentifierPanel.IsVisible = !pending;
        LoginPasswordPanel.IsVisible = !pending && !_resetMode;
        LoginModeButton.IsEnabled = !pending;
        RegisterModeButton.IsEnabled = !pending;
        SubmitButton.IsVisible = _status?.IsLoggedIn != true && !_resetMode && !pending;
        ForgotPasswordButton.IsVisible = _status?.IsLoggedIn != true && !_register && !_resetMode && !pending && regionAvailable;
        ConfirmPasswordPanel.IsVisible = _register && !_resetMode && !pending;
        RegistrationEmailPanel.IsVisible = _register && !_resetMode && !pending;
        RegistrationNoticeBorder.IsVisible = (!regionAvailable || (_register && !registrationAvailable)) && !_resetMode;
        RegistrationNoticeText.Text = UiText.Get(!regionAvailable
            ? "中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。"
            : "注册暂未上线。当前版本无需注册即可免费使用全部功能。");
        SubmitButton.Content = UiText.Get(!regionAvailable
            ? "暂未上线"
            : _register
                ? (registrationAvailable ? "发送注册验证码" : "注册暂未上线")
                : "登录");
        SubmitButton.IsEnabled = CanSubmitCurrentAuthAction;
        UpdateAuthInputState();
        UpdateRegistrationCountdown();
    }

    private void PresentEmailVerification()
    {
        var user = _status?.User;
        var available = _status?.IsLoggedIn == true && user?.Email is not null;
        var verified = user?.EmailVerified == true;
        EmailVerifiedText.Text = available
            ? (verified ? "注册邮箱已验证。" : "注册邮箱尚未验证。验证后可找回密码。")
            : "此账号未设置注册邮箱，无法验证或找回密码。";
        SendEmailCodeButton.IsVisible = available && !verified;
        var buttonLabel = _emailCodeSent ? "重新发送验证码" : "发送验证码";
        SendEmailCodeButton.Tag = buttonLabel;
        if (!_mailCooldown.IsCoolingDown(SendEmailCodeButton))
            SendEmailCodeButton.Content = UiText.Get(buttonLabel);
        EmailCodePanel.IsVisible = available && !verified && _emailCodeSent;
    }

    private AccountChangeScope? CurrentAccountScope() =>
        _status is { IsLoggedIn: true, User: { } user }
            ? new AccountChangeScope(user.Id, _status.Region, _status.ServerUrl, _status.SessionGeneration)
            : null;

    private void SetBusy(bool value)
    {
        _busy = value;
        RegionPanel.IsEnabled = !value && _registration.Pending is null;
        SignInPanel.IsEnabled = !value;
        SubmitButton.IsEnabled = CanSubmitCurrentAuthAction;
        SignOutButton.IsEnabled = !value;
        SetPasswordSection.IsEnabled = !value;
        CloseAccountSection.IsEnabled = !value;
        UpdateAuthInputState();
        UpdateMembershipInteractiveState();
        UpdateRegistrationCountdown();
    }

    private void UpdateMembershipInteractiveState()
    {
        var interactive = !_busy && !_membershipLoading;
        MembershipPanel.IsEnabled = interactive;
        DevicesRetryButton.IsEnabled = interactive;
        MembershipRetryButton.IsEnabled = interactive;
        LifetimeRightsButton.IsEnabled = interactive;
        MembershipSectionRefreshButton.IsEnabled = interactive;
    }

    private async void OnRegionClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        var region = sender is Button { Name: nameof(InternationalRegionButton) } ? AccountRegion.International : AccountRegion.China;
        if (_status?.Region == region) return;
        CancelMembershipLoad();
        SetBusy(true);
        _resetMode = false;
        _resetContext = null;
        ClearRegistration();
        _emailCodeSent = false;
        ClearPasswords();
        UsernameBox.Text = "";
        RegistrationEmailBox.Text = "";
        ShowStatus(null);
        try
        {
            _mailCooldown.Clear();
            Present(await _accounts.SelectRegionAsync(region, _lifetime.Token));
            Present(await _accounts.GetStatusAsync(validateSession: true, cancellationToken: _lifetime.Token));
            await LoadMembershipAsync(sectionOnly: false);
            if (!IsRegionAccountAvailable && _status?.IsLoggedIn != true)
                ShowChinaAccountUnavailableNotice(openDialog: false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try { Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token)); }
            catch (Exception fallback) when (fallback is not OutOfMemoryException) { ApplyResetMode(); }
            ShowStatus(exception.Message);
        }
        finally { SetBusy(false); }
        if (region == AccountRegion.China && _status?.IsLoggedIn != true && !_lifetime.IsCancellationRequested)
            _ = ShowRegionAccountUnavailableDialogAsync();
    }

    private void ShowStatus(string? message)
    {
        StatusText.Text = string.IsNullOrEmpty(message) ? message : UiText.Localize(message);
        StatusText.IsVisible = !string.IsNullOrEmpty(message);
    }

    private void OnModeClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _registration.InvalidatePending();
        RegistrationCodeBox.Text = "";
        _register = sender is Button { Name: nameof(RegisterModeButton) };
        _resetMode = false;
        _resetContext = null;
        LoginModeButton.Classes.Set("on", !_register);
        RegisterModeButton.Classes.Set("on", _register);
        ApplyResetMode();
        LoginIdentifierLabel.Text = _register ? "用户名" : "用户名或邮箱";
        UsernameHintText.Text = _register ? "3–32 位字母、数字、点、下划线或连字符" : "使用用户名或邮箱登录同一个账号";
        UsernameBox.MaxLength = _register ? 32 : 254;
        ClearPasswords();
        ShowStatus(null);
        if (_loaded && !IsRegionAccountAvailable && _status?.IsLoggedIn != true && _register)
            ShowChinaAccountUnavailableNotice(openDialog: true);
    }

    private async void OnSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (_register && !IsRegistrationAvailable)
        { ShowStatus("注册暂未上线。当前版本无需注册即可免费使用全部功能。"); return; }
        if (_register && PasswordBox.Text != ConfirmPasswordBox.Text)
        { ShowStatus("两次输入的密码不一致。"); return; }
        if (_register)
        {
            var cooldown = _registration.ResendSeconds(DateTimeOffset.UtcNow);
            if (cooldown > 0)
            {
                ShowStatus(UiText.Get("{0} 秒后可重新发送", cooldown));
                UpdateRegistrationCountdown();
                return;
            }
        }
        SetBusy(true);
        ShowStatus(_register ? "正在注册…" : "正在登录…");
        try
        {
            if (_register)
            {
                var pending = await _accounts.BeginRegistrationAsync(ServerUrlBox.Text ?? "", UsernameBox.Text ?? "",
                    PasswordBox.Text ?? "", RegistrationEmailBox.Text ?? "", ConfirmPasswordBox.Text ?? "", _lifetime.Token);
                BeginRegistrationVerification(pending);
                ShowStatus("验证码发送请求已受理，请查收邮件。");
                return;
            }
            Present(await _accounts.SignInAsync(ServerUrlBox.Text ?? "", UsernameBox.Text ?? "", PasswordBox.Text ?? "", cancellationToken: _lifetime.Token));
            ShowStatus("登录成功。");
            await LoadMembershipAsync(sectionOnly: false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AccountApiException failure)
        {
            if (_register && failure.RetryAfterSeconds is { } retry)
            {
                _registration.ApplyRetryAfter(retry, DateTimeOffset.UtcNow);
                EnsureRegistrationTimer();
            }
            ShowStatus(failure.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private async void OnSignOutClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        CancelMembershipLoad();
        SetBusy(true);
        ShowStatus("正在退出…");
        try
        {
            var revoked = await _accounts.SignOutAsync(_lifetime.Token);
            Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token));
            ShowStatus(revoked ? "已退出登录。" : "已在本机退出；服务器暂时不可用，远端会话将在到期后失效。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { SetBusy(false); }
    }

    private void OnOpenCloseAccountClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_status?.User?.HasPassword == false)
        {
            ShowStatus(UiText.Get("请先设置登录密码后再注销账号。"));
            SetPasswordBox.Focus();
            return;
        }
        ClosePasswordBox.Text = "";
        CloseConfirmationBox.Text = "";
        CloseAccountFormBorder.IsVisible = true;
        ClosePasswordBox.Focus();
    }

    private async void OnSetPasswordClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (SetPasswordBox.Text != SetPasswordConfirmBox.Text)
        {
            ShowStatus("两次输入的密码不一致。");
            return;
        }
        CancelMembershipLoad();
        SetBusy(true);
        ShowStatus("正在保存…");
        try
        {
            Present(await _accounts.ChangePasswordAsync("", SetPasswordBox.Text ?? "", _lifetime.Token));
            ShowStatus("登录密码已设置。");
            await LoadMembershipAsync(sectionOnly: false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { ClearPasswords(); SetBusy(false); }
    }

    private void OnCancelCloseAccountClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        CloseAccountFormBorder.IsVisible = false;
        ClosePasswordBox.Text = "";
        CloseConfirmationBox.Text = "";
    }

    private async void OnConfirmCloseAccountClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        var currentPassword = ClosePasswordBox.Text ?? "";
        var confirmation = (CloseConfirmationBox.Text ?? "").Trim();
        if (confirmation != "注销账号" && !string.Equals(confirmation, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            ShowStatus("请输入“注销账号”确认文字。");
            return;
        }
        if (!AccountValidation.IsPassword(currentPassword))
        {
            ShowStatus("请输入当前密码。");
            return;
        }
        CancelMembershipLoad();
        SetBusy(true);
        ShowStatus("正在注销账号…");
        try
        {
            await _accounts.CloseAccountAsync(currentPassword, "停用账号", _lifetime.Token);
            CloseAccountFormBorder.IsVisible = false;
            ClosePasswordBox.Text = "";
            CloseConfirmationBox.Text = "";
            Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token));
            ShowStatus("账号已注销并退出登录。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowStatus(exception.Message); }
        finally { SetBusy(false); }
    }

    private void ClearPasswords()
    {
        PasswordBox.Text = ""; ConfirmPasswordBox.Text = "";
        ResetCodeBox.Text = ""; ResetPasswordBox.Text = ""; ResetConfirmPasswordBox.Text = "";
        SetPasswordBox.Text = ""; SetPasswordConfirmBox.Text = "";
    }

    private void OnBackClick(object? sender, RoutedEventArgs e) => _shell?.GoBack();

    private Task<string?> ShowAccountCaptchaAsync(Uri page, CancellationToken token) => global::Libzora.AccountCaptchaPresenter.ShowAsync(this, page, token);

    public void OnClosed()
    {
        _mailCooldown.Clear();
        if (_accounts?.CaptchaProvider == ShowAccountCaptchaAsync) _accounts.CaptchaProvider = null;
        UiText.LanguageChanged -= OnSecurityLanguageChanged;
        if (_accounts is not null) _accounts.DeviceInvalidated -= OnDeviceInvalidated;
        CancelMembershipLoad();
        _lifetime.Cancel();
        ClearPasswords();
        ClearRegistration();
    }

    private void CancelMembershipLoad()
    {
        _membershipGeneration++;
        var cts = Interlocked.Exchange(ref _membershipCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        _membershipLoading = false;
        if (MembershipLoadingBar is not null) MembershipLoadingBar.IsVisible = false;
    }

    private Task LoadMembershipAsync() => LoadMembershipAsync(sectionOnly: false);

    private async Task LoadMembershipAsync(bool sectionOnly)
    {
        if (_membership is null || _status?.IsLoggedIn != true || !MembershipPanel.IsVisible) return;
        CancelMembershipLoad();
        var generation = ++_membershipGeneration;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cts.CancelAfter(MembershipLoadTimeout);
        _membershipCts = cts;
        _membershipLoading = true;
        _membershipState = MembershipLoadState.Loading;
        _membershipError = "";
        MembershipLoadingBar.IsVisible = sectionOnly;
        UpdateMembershipInteractiveState();
        PresentMembershipState();

        try
        {
            var status = await _membership.RefreshAsync(cts.Token);
            if (_lifetime.IsCancellationRequested || generation != _membershipGeneration) return;
            var member = status.Membership;
            if (_status?.User?.Id != member.AccountId || _status.Region != member.Region) return;
            _memberStatus = status;
            _membershipState = MembershipLoadState.Loaded;
            _membershipError = "";
            PresentMembership(status);
            SetMembershipStatus("");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || generation != _membershipGeneration) { }
        catch (OperationCanceledException)
        {
            _membershipState = MembershipLoadState.TimedOut;
            _membershipError = UiText.Get("读取会员信息超时，请重试。");
            SetMembershipStatus(_membershipError);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_lifetime.IsCancellationRequested || generation != _membershipGeneration || _status?.IsLoggedIn != true) return;
            _membershipState = MembershipLoadState.Unavailable;
            _membershipError = UiText.Localize(error.Message);
            SetMembershipStatus(_membershipError);
        }
        finally
        {
            if (ReferenceEquals(_membershipCts, cts)) _membershipCts = null;
            cts.Dispose();
            if (generation == _membershipGeneration)
            {
                _membershipLoading = false;
                MembershipLoadingBar.IsVisible = false;
                UpdateMembershipInteractiveState();
                PresentMembershipState();
            }
        }
    }

    private void PresentMembership(DeviceFeatureStatus status)
    {
        var member = status.Membership;
        var tier = MemberEntitlements.EffectiveTier(member, DateTimeOffset.UtcNow);
        MembershipSummary.Text = $"{MemberEntitlements.TierName(tier)} · 已登录 {member.LoggedInDeviceCount}/{member.DeviceLimit} 台\n"
            + (status.CanUseFeatures ? "自备 S3 / WebDAV 多端同步已解锁" : "Free 不支持多端同步")
            + "\n所有方案均不提供官方云同步。"
            + (tier != "lifetime" && member.FeatureExpiresAt is { } expiry
                ? expiry > DateTimeOffset.UtcNow
                    ? $"\n试用订阅有效至 {expiry.LocalDateTime:yyyy/MM/dd}"
                        + (MemberEntitlements.TrialRenewalReminder(expiry, DateTimeOffset.UtcNow) is not null
                            ? "\n" + MemberEntitlements.TrialRenewalMessage(expiry, DateTimeOffset.UtcNow) : "")
                    : "\n" + MemberEntitlements.TrialExpiryMessage(expiry, DateTimeOffset.UtcNow)
                : "");
        PresentTrial(member);
        DeviceListPanel.Children.Clear();
        foreach (var device in status.Devices.Where(item => item.State == "active"))
        {
            var row = new StackPanel { Spacing = 5 };
            row.Children.Add(new TextBlock { Text = device.Name + (device.DeviceId == status.CurrentDeviceId ? "（当前设备）" : ""), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            row.Children.Add(new TextBlock { Text = $"{device.Platform} · 最近访问 {device.LastSeenAt.LocalDateTime:MM/dd HH:mm}", FontSize = 11 });
            var button = new Button { Content = "踢出设备", Tag = device.DeviceId }; button.Classes.Add("secondary"); button.Click += OnKickDeviceClick;
            row.Children.Add(button); DeviceListPanel.Children.Add(row);
        }
    }

    private void PresentMembershipState()
    {
        var failed = _membershipState is MembershipLoadState.Unavailable or MembershipLoadState.TimedOut;
        var timedOut = _membershipState == MembershipLoadState.TimedOut;
        var regionName = UiText.Get(AccountRegions.DisplayName(_status?.Region ?? AccountRegion.International));

        if (_memberStatus is { } status)
        {
            var member = status.Membership;
            var tier = MemberEntitlements.EffectiveTier(member, DateTimeOffset.UtcNow);
            var remaining = Math.Max(0, member.DeviceLimit - member.LoggedInDeviceCount);
            var capacitySummary = remaining > 0
                ? UiText.Get("还可登录 {0} 台设备", remaining)
                : UiText.Get("设备名额已满");
            DevicesHeaderText.Text = UiText.Get("已登录设备 · {0} 台", member.LoggedInDeviceCount);
            DevicesStatusText.Text = failed
                ? UiText.Get(timedOut ? "设备信息读取超时" : "设备信息暂不可用")
                : UiText.Get("{0} / {1} 台 · {2}", member.LoggedInDeviceCount, member.DeviceLimit, capacitySummary);
            PlansRegionText.Text = $"{UiText.Get("会员方案")} · {regionName} · {FormatPlanSummary(tier, member.FeatureExpiresAt)}";
            AccountMembershipStateText.IsVisible = false;
            AccountMembershipStateText.Text = "";
        }
        else
        {
            DevicesHeaderText.Text = UiText.Get("已登录设备");
            DevicesStatusText.Text = _membershipState switch
            {
                MembershipLoadState.TimedOut => UiText.Get("设备信息读取超时"),
                MembershipLoadState.Unavailable => UiText.Get("设备信息暂不可用"),
                _ => UiText.Get("正在读取设备信息…")
            };
            PlansRegionText.Text = $"{UiText.Get("会员方案")} · {regionName}";
            if (_status?.IsLoggedIn == true && _membership is not null)
            {
                var summary = _membershipState switch
                {
                    MembershipLoadState.TimedOut => UiText.Get("会员信息读取超时"),
                    MembershipLoadState.Unavailable => UiText.Get("会员信息暂不可用"),
                    _ => UiText.Get("正在读取会员信息…")
                };
                MembershipSummary.Text = summary;
                AccountMembershipStateText.Text = summary;
                AccountMembershipStateText.IsVisible = true;
            }
            else
            {
                AccountMembershipStateText.Text = "";
                AccountMembershipStateText.IsVisible = false;
            }
        }

        DevicesRetryButton.IsVisible = failed;
        MembershipRetryButton.IsVisible = failed;
        SetMembershipStatus(failed ? _membershipError : "");
    }

    private static string FormatPlanSummary(string tier, DateTimeOffset? featureExpiresAt)
    {
        if (tier == "lifetime") return UiText.Get("永久买断");
        if (tier == "trial")
        {
            var days = MemberEntitlements.TrialRemainingDays(featureExpiresAt, DateTimeOffset.UtcNow);
            if (days is > 1) return UiText.Get("试用剩余 {0} 天", days.Value);
            return UiText.Get("试用不足 1 天");
        }
        return "Free";
    }

    private void SetMembershipStatus(string message)
    {
        MembershipStatus.Text = message;
        MembershipStatus.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private async void OnMembershipRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _membershipLoading) return;
        await LoadMembershipAsync(sectionOnly: true);
    }

    private async void OnKickDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _membershipLoading || _membership is null || sender is not Button { Tag: Guid device }) return;
        if (_shell is not null && !await _shell.ConfirmAsync("踢出设备", "此设备将退出登录并释放名额。", "踢出")) return;
        CancelMembershipLoad();
        SetBusy(true);
        try
        {
            await _membership.KickAsync(device, _lifetime.Token);
            Present(await _accounts!.GetStatusAsync(cancellationToken: _lifetime.Token));
            await LoadMembershipAsync(sectionOnly: false);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { SetMembershipStatus(UiText.Localize(error.Message)); }
        finally { SetBusy(false); }
    }

    private void PresentTrial(AccountMembership member)
    {
        var tier = MemberEntitlements.EffectiveTier(member, DateTimeOffset.UtcNow);
        var active = tier == "trial" && member.TrialClaimed && member.TrialExpiresAt is { } until && until > DateTimeOffset.UtcNow;
        TrialCard.IsVisible = tier != "lifetime" && (member.TrialAvailable || member.TrialClaimed);
        _presentingTrial = true;
        try
        {
            TrialClaimSwitch.IsChecked = member.TrialClaimed;
            TrialClaimSwitch.IsEnabled = tier == "free" && member.TrialAvailable && !member.TrialClaimed;
        }
        finally { _presentingTrial = false; }
        var actualTerm = member.TrialDays is >= 1 and <= 30 ? member.TrialDays : null;
        TrialStatusText.IsVisible = member.TrialClaimed || member.TrialAvailable && actualTerm != null;
        TrialStatusText.Text = active
            ? UiText.Get("试用期至 {0}", member.TrialExpiresAt!.Value.LocalDateTime.ToString("yyyy/MM/dd"))
            : member.TrialClaimed ? UiText.Get("已试用")
            : actualTerm is { } days ? UiText.Get("本次实际试用期限：{0} 天", days) : "";
    }

    private async void OnTrialClaimChanged(object? sender, RoutedEventArgs e)
    {
        if (_presentingTrial || _busy || _membershipLoading || _membership is null || _status?.IsLoggedIn != true
            || TrialClaimSwitch.IsChecked != true) return;
        CancelMembershipLoad();
        SetBusy(true);
        SetMembershipStatus("正在领取免费试用…");
        try
        {
            if (_status?.User is not { } user || _memberStatus?.Membership is not { } observed
                || observed.AccountId != user.Id || observed.Region != _status.Region || observed.TrialClaimed)
                return;
            int? actualDays = observed.TrialDays is >= 1 and <= 30 ? observed.TrialDays : null;
            var scope = new AccountChangeScope(user.Id, _status.Region, _status.ServerUrl, _status.SessionGeneration);
            var member = await _membership.ClaimTrialAsync(_lifetime.Token, scope, actualDays);
            if (_status?.User?.Id != member.AccountId || _status.Region != member.Region) return;
            await LoadMembershipAsync(sectionOnly: false);
            SetMembershipStatus("免费试用已开通。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _presentingTrial = true;
            try { TrialClaimSwitch.IsChecked = false; } finally { _presentingTrial = false; }
            SetMembershipStatus(UiText.Localize(error.Message));
        }
        finally { SetBusy(false); }
    }
}
