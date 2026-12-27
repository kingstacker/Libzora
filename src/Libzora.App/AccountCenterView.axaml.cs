using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

public partial class AccountCenterView : UserControl, IDisposable
{
    private readonly AccountService? _accounts;
    private readonly DeviceMembershipService? _membership;
    private readonly IAppleSignInProvider? _appleSignIn;
    private readonly AppleCredentialIdentifierStore? _appleCredentials;
    private readonly bool? _registrationAvailableOverride;
    private readonly Func<string, string, Task>? _showNoticeDialog;
    private readonly Func<bool>? _isNetworkEnabled;
    private readonly Action? _restartApplication;
    private readonly Func<AccountChangeScope, string, CancellationToken, Task<AppBackupExportResult>>? _exportBetaCloud;
    private readonly Action<string, bool>? _showCapsule;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _refreshCancellation;
    private bool _sessionRefreshing;
    private AccountStatus? _status;
    private DeviceFeatureStatus? _memberStatus;
    private bool _loaded;
    private bool _busy;
    private bool _presenting;
    private bool _resetMode;
    private bool _emailCodeSent;
    private (AccountRegion Region, string ServerUrl, string Identifier)? _resetContext;
    private readonly global::Libzora.AccountMailCooldown _mailCooldown = new();
    private readonly RotateTransform _refreshRotation = new();
    private DispatcherTimer? _refreshSpinTimer;
    private bool _refreshSpinning;
    private Task? _refreshTask;

    internal bool IsRefreshSpinning => _refreshSpinning;

    internal event EventHandler<AccountStateChangedEventArgs>? AccountStateChanged;
    // Authentication notification only; never requests provider selection or sync.
    internal event EventHandler<AccountStateChangedEventArgs>? AccountSignedIn;

    private bool IsNetworkEnabled => _isNetworkEnabled?.Invoke() ?? true;

    private bool EnsureNetworkEnabledForAction()
    {
        if (IsNetworkEnabled) return true;
        SetAccountStatus(UiText.Get("请先开启“允许网络功能”。"), isError: true);
        return false;
    }

    /// <summary>Design-time constructor; the form stays disabled without an account service.</summary>
    public AccountCenterView()
    {
        InitializeComponent();
        InitializePasswordVisibility();
        InitializeKeyboardSubmission();
        PresentAccountSubtitles();
        MembershipAvatarIcon.Data = AccountVisuals.User;
        MembershipRefreshIcon.RenderTransform = _refreshRotation;
        MembershipRefreshIcon.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
        PresentMembershipState();
    }

    public AccountCenterView(AccountService accounts, DeviceMembershipService? membership = null,
        bool? registrationAvailable = null, IAppleSignInProvider? appleSignIn = null,
        Func<string, string, Task>? showNoticeDialog = null, AppleCredentialIdentifierStore? appleCredentials = null,
        Func<bool>? isNetworkEnabled = null, Action? restartApplication = null,
        Func<AccountChangeScope, string, CancellationToken, Task<AppBackupExportResult>>? exportBetaCloud = null,
        Action<string, bool>? showCapsule = null) : this()
    {
        _registrationAvailableOverride = registrationAvailable;
        _appleSignIn = appleSignIn;
        _appleCredentials = appleCredentials;
        _showNoticeDialog = showNoticeDialog;
        _isNetworkEnabled = isNetworkEnabled;
        _restartApplication = restartApplication;
        _exportBetaCloud = exportBetaCloud;
        _showCapsule = showCapsule;
        _accounts = accounts;
        accounts.CaptchaProvider = ShowAccountCaptchaAsync;
        _avatarStore = new AccountAvatarStore(accounts.InstallationPaths);
        _membership = membership;
        PresentAccountSubtitles();
        PresentMembershipState();
        accounts.DeviceInvalidated += OnDeviceInvalidated;
        accounts.StatusChanged += OnOfficialCloudAccountChanged;
        UiText.LanguageChanged += OnLanguageChanged;
        AttachedToVisualTree += async (_, _) => await RefreshAsync();
        DetachedFromVisualTree += (_, _) => Deactivate();
    }

    private void InitializeKeyboardSubmission()
    {
        void BindEnter(TextBox box, Action submit)
        {
            box.KeyDown += (_, args) =>
            {
                if (args.Key != Key.Enter || args.KeyModifiers != KeyModifiers.None) return;
                args.Handled = true;
                submit();
            };
        }

        BindEnter(UsernameBox, () =>
        {
            if (_resetMode) return;
            if (!Register && string.IsNullOrEmpty(PasswordBox.Text))
            {
                PasswordBox.Focus();
                return;
            }
            if (!_busy && SubmitButton.IsVisible && SubmitButton.IsEnabled)
                OnSubmitClick(SubmitButton, new RoutedEventArgs(Button.ClickEvent));
        });
        foreach (var authBox in new[] { RegistrationEmailBox, PasswordBox, ConfirmPasswordBox, RegistrationCodeBox })
        {
            BindEnter(authBox, () =>
            {
                if (!_busy && !_resetMode && SubmitButton.IsVisible && SubmitButton.IsEnabled)
                    OnSubmitClick(SubmitButton, new RoutedEventArgs(Button.ClickEvent));
            });
        }
        foreach (var resetBox in new[] { ResetCodeBox, ResetPasswordBox, ResetConfirmPasswordBox })
        {
            BindEnter(resetBox, () =>
            {
                if (!_busy && _resetMode && ResetSubmitButton.IsVisible && ResetSubmitButton.IsEnabled)
                    OnResetSubmitClick(ResetSubmitButton, new RoutedEventArgs(Button.ClickEvent));
            });
        }
        BindEnter(EmailCodeBox, () =>
        {
            if (!_busy && EmailCodePanel.IsVisible && ConfirmEmailCodeButton.IsEnabled)
                OnConfirmEmailCodeClick(ConfirmEmailCodeButton, new RoutedEventArgs(Button.ClickEvent));
        });
        foreach (var profileBox in new[] { ProfileUsernameBox, ProfilePasswordBox })
        {
            BindEnter(profileBox, () =>
            {
                if (!_busy && ProfileSaveButton.IsEnabled)
                    OnProfileSaveClick(ProfileSaveButton, new RoutedEventArgs(Button.ClickEvent));
            });
        }
        foreach (var passwordBox in new[] { NewPasswordBox, ConfirmNewPasswordBox })
        {
            BindEnter(passwordBox, () =>
            {
                if (!_busy && PasswordSaveButton.IsEnabled)
                    OnPasswordSaveClick(PasswordSaveButton, new RoutedEventArgs(Button.ClickEvent));
            });
        }
    }

    internal Task RefreshAsync()
    {
        if (_lifetime.IsCancellationRequested || _accounts is null) return Task.CompletedTask;
        _accounts.CaptchaProvider = ShowAccountCaptchaAsync;
        var reopening = !_officialCloudActive;
        _officialCloudActive = true;
        if (Bounds.Width > 0) ApplyResponsiveLayout(Bounds.Width);
        if (_busy || _refreshTask is { IsCompleted: false })
        {
            if (reopening && _status is { } shown) RefreshOfficialCloudStorage(shown);
            return _refreshTask is { IsCompleted: false } refreshing ? refreshing : Task.CompletedTask;
        }
        return _refreshTask = LoadAsync();
    }

    private Task<string?> ShowAccountCaptchaAsync(Uri page, CancellationToken token) => AccountCaptchaPresenter.ShowAsync(this, page, token);

    internal void Deactivate()
    {
        CancelAccountRefresh();
        _officialCloudActive = false;
        ClearOfficialCloudStorage();
        _mailCooldown.Clear();
        if (_accounts?.CaptchaProvider == ShowAccountCaptchaAsync) _accounts.CaptchaProvider = null;
        CloseAvatarPicker();
        CancelMembershipLoad();
        DevicesExpander.IsExpanded = false;
        ClearPasswords();
        _registrationTimer?.Stop();
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        if (_accounts is not null)
        {
            _accounts.DeviceInvalidated -= OnDeviceInvalidated;
            _accounts.StatusChanged -= OnOfficialCloudAccountChanged;
        }
        UiText.LanguageChanged -= OnLanguageChanged;
        CancelMembershipLoad();
        _lifetime.Cancel();
        Deactivate();
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (_lifetime.IsCancellationRequested) return;
        PresentAccountSubtitles();
        RefreshAvatarPickerLocalization();
        if (_status is { } status) Present(status);
        if (_memberStatus is { } member) PresentMembership(member);
        PresentLoginMode();
        PresentSecuritySections();
        PresentMembershipState();
    });

    private void OnDeviceInvalidated(object? sender, AccountDeviceInvalidatedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (_lifetime.IsCancellationRequested) return;
            try
            {
                Present(await _accounts!.GetStatusAsync(cancellationToken: _lifetime.Token));
                SetAccountStatus(UiText.Localize(e.Message), isError: true);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        });

    private bool Register => ModeBox.SelectedIndex == 1;

    private async Task LoadAsync()
    {
        if (_accounts is null) return;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _refreshCancellation = refresh;
        _sessionRefreshing = true;
        UpdateRefreshSpinState();
        ClearOfficialCloudStorage();
        SetBusy(true);
        var ownsBusy = true;
        var shouldLoadMembership = false;
        try
        {
            var localStatus = await _accounts.GetStatusAsync(false, refresh.Token);
            refresh.Token.ThrowIfCancellationRequested();
            Present(localStatus);
            SetBusy(false);
            ownsBusy = false;
            if (!IsNetworkEnabled)
            {
                SetAccountStatus("");
                await AwaitAvatarOperationSafeAsync();
                if (localStatus.IsLoggedIn && _membership is not null)
                    MarkMembershipUnavailable(UiText.Get("请先开启“允许网络功能”。"));
                return;
            }
            var status = await _accounts.GetStatusAsync(true, refresh.Token);
            refresh.Token.ThrowIfCancellationRequested();
            SetAccountStatus("");
            Present(status);
            await AwaitAvatarOperationSafeAsync();
            shouldLoadMembership = status.IsLoggedIn && _membership is not null && MembershipPanel.IsVisible;
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (refresh.IsCancellationRequested) return;
            try { Present(await _accounts.GetStatusAsync(cancellationToken: _lifetime.Token)); }
            catch (Exception fallback) when (fallback is not OutOfMemoryException) { }
            var localized = UiText.Localize(exception.Message);
            SetAccountStatus(localized, isError: true);
            if (_status?.IsLoggedIn == true && _membership is not null && _memberStatus is null)
                MarkMembershipUnavailable(localized);
        }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, refresh)) _refreshCancellation = null;
            _sessionRefreshing = false;
            UpdateRefreshSpinState();
            _loaded = true;
            if (ownsBusy) SetBusy(false);
            else UpdateMembershipInteractiveState();
        }
        if (shouldLoadMembership && !refresh.IsCancellationRequested)
            await LoadMembershipAsync();
    }

    private void CancelAccountRefresh()
    {
        _refreshCancellation?.Cancel();
        _sessionRefreshing = false;
        UpdateRefreshSpinState();
    }

    private void UpdateRefreshSpinState()
    {
        var spinning = _sessionRefreshing || _membershipLoading;
        if (MembershipRefreshButton is null || MembershipRefreshIcon is null) return;
        if (_refreshSpinning == spinning) return;
        _refreshSpinning = spinning;
        MembershipRefreshButton.Classes.Set("spinning", spinning);
        if (spinning)
        {
            if (_refreshSpinTimer is null)
            {
                _refreshSpinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                _refreshSpinTimer.Tick += (_, _) =>
                    _refreshRotation.Angle = (_refreshRotation.Angle + 12) % 360;
            }
            _refreshRotation.Angle = 0;
            _refreshSpinTimer.Start();
        }
        else
        {
            _refreshSpinTimer?.Stop();
            _refreshRotation.Angle = 0;
        }
    }

    internal void NotifyNetworkSettingsChanged()
    {
        if (IsNetworkEnabled) return;
        CancelAccountRefresh();
        CancelMembershipLoad();
        ClearOfficialCloudStorage();
        if (_status?.IsLoggedIn == true && _membership is not null)
            MarkMembershipUnavailable(UiText.Get("请先开启“允许网络功能”。"));
    }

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
            ExpiryNoticeBorder.IsVisible = false;
            DeviceListPanel.Children.Clear();
            DeviceSlotsPanel.Children.Clear();
            DeviceCountText.Text = "";
            DeviceCapacityText.Text = "";
            ClearPasswords();
            DevicesExpander.IsExpanded = false;
            ProfileExpander.IsExpanded = false;
            PasswordExpander.IsExpanded = false;
            AccountScrollViewer.ScrollToHome();
        }
        _status = status;
        RefreshOfficialCloudStorage(status);
        _loaded = true;
        if (status.IsLoggedIn) { _resetMode = false; _resetContext = null; ClearRegistration(); }
        if (status.User is null || status.User.EmailVerified) { _emailCodeSent = false; EmailCodeBox.Text = ""; }
        _presenting = true;
        try { RegionBox.SelectedIndex = (int)status.Region; }
        finally { _presenting = false; }
        RestartText.IsVisible = status.RequiresDataRestart;
        RestartAppButton.IsVisible = status.RequiresDataRestart && _restartApplication is not null;
        PresentRemovalActions(status);
        AccountCard.IsVisible = status.IsLoggedIn;
        AccountPanel.IsVisible = status.IsLoggedIn;
        AccountSettingsCard.IsVisible = status.IsLoggedIn;
        SignInPanel.IsVisible = !status.IsLoggedIn;
        PresentAccountSubtitles();
        PresentLoginMode();
        ApplyResetMode();
        SignOutButton.IsVisible = status.IsLoggedIn;
        MembershipRefreshButton.IsVisible = status.IsLoggedIn && _accounts is not null;
        MembershipPanel.IsVisible = status.IsLoggedIn && _membership is not null;
        UsernameText.Text = status.User?.Username;
        AccountRegionText.Text = UiText.Get(AccountRegions.DisplayName(status.Region));
        var emailVerified = status.IsLoggedIn && status.User?.EmailVerified == true;
        EmailVerifiedDot.IsVisible = emailVerified;
        EmailVerifiedText.IsVisible = emailVerified;
        ProfileUsernameBox.Text = status.User?.Username ?? "";
        var email = status.User?.Email ?? "";
        ProfileEmailText.Text = email;
        ProfileEmailText.IsVisible = !string.IsNullOrWhiteSpace(email);
        ProfileEmailPlaceholderText.IsVisible = string.IsNullOrWhiteSpace(email);
        SyncAvatarForAccount(status);
        PresentSecuritySections();
        PresentMembershipState();
        if (status.IsLoggedIn) ClearPasswords();
        PresentEmailVerification();
        PublishAccountState();
    }

    private void PresentSecuritySections()
    {
        if (CurrentPasswordPanel is null || PasswordExpander is null || PasswordSaveButton is null) return;
        var hasPassword = _status?.User?.HasPassword ?? true;
        var appleLinked = _status?.User?.AppleLinked == true;
        var appleSupported = _appleSignIn?.IsSupported == true;

        CurrentPasswordPanel.IsVisible = hasPassword;
        PasswordExpander.Header = UiText.Get(hasPassword ? "修改登录密码" : "设置登录密码");
        PasswordSaveButton.Content = UiText.Get(hasPassword ? "修改登录密码" : "设置登录密码");
        PasswordChangeHintText.Text = UiText.Get(hasPassword
            ? "修改成功后，其他设备会退出登录，本机保持登录。"
            : "设置密码后可使用用户名或邮箱登录，并可安全解绑 Apple ID。");

        ProfilePasswordPanel.IsVisible = hasPassword;
        ProfileNoPasswordHintText.IsVisible = !hasPassword;
        if (!hasPassword)
        {
            ProfileNoPasswordHintText.Text = UiText.Get(appleSupported && appleLinked
                ? "保存用户名时将通过 Apple ID 验证身份。"
                : "请先在下方设置登录密码后再修改用户名。");
            ProfileSaveButton.IsEnabled = !_busy && appleSupported && appleLinked;
        }
        else
        {
            ProfileSaveButton.IsEnabled = !_busy;
        }

        AppleLinkBorder.IsVisible = _status?.IsLoggedIn == true && (appleSupported || appleLinked);
        AppleBindButton.IsVisible = !appleLinked && appleSupported;
        AppleUnbindButton.IsVisible = appleLinked;
        AppleLinkPasswordPanel.IsVisible = AppleLinkBorder.IsVisible && hasPassword && (appleLinked || appleSupported);
        AppleLinkStatusText.Text = UiText.Get(appleLinked
            ? (hasPassword
                ? "已绑定 Apple ID，可在支持的设备上直接使用 Apple ID 登录此账号。"
                : "已绑定 Apple ID。请先设置登录密码后再解绑。")
            : "绑定后可直接使用 Apple ID 登录当前账号。");
    }

    private void ApplyResetMode()
    {
        var regionAvailable = IsRegionAccountAvailable;
        ResetPanel.IsVisible = _resetMode;
        RegistrationCodePanel.IsVisible = !_resetMode && Register;
        SubmitButton.IsVisible = !_resetMode && _status?.IsLoggedIn != true;
        ForgotPasswordButton.IsVisible = !_resetMode && !Register && regionAvailable;
        AppleSignInPanel.IsVisible = _appleSignIn?.IsSupported == true && !_resetMode && regionAvailable && (!Register || IsRegistrationAvailable);
        LoginIdentifierPanel.IsVisible = true;
        LoginPasswordPanel.IsVisible = !_resetMode;
        ConfirmPasswordPanel.IsVisible = !_resetMode && Register;
        RegistrationEmailPanel.IsVisible = !_resetMode && Register;
        ModeBox.IsEnabled = !_resetMode;
        UpdateAuthInputState();
        UpdateRegistrationCountdown();
    }

    private void PresentEmailVerification()
    {
        var user = _status?.User;
        var available = _status?.IsLoggedIn == true && user?.Email is not null;
        var verified = user?.EmailVerified == true;
        var verificationHint = available
            ? UiText.Get(verified ? "注册邮箱已验证。" : "注册邮箱尚未验证。验证后可找回密码。")
            : UiText.Get("此账号未设置注册邮箱，无法验证或找回密码。");
        ToolTip.SetTip(ProfileEmailText, available
            ? UiText.Get("注册邮箱不可修改。") + "\n" + verificationHint
            : verificationHint);
        ToolTip.SetTip(SendEmailCodeButton, verificationHint);
        SendEmailCodeButton.IsVisible = available && !verified;
        var buttonLabel = _emailCodeSent ? "重新发送验证码" : "发送验证码";
        SendEmailCodeButton.Tag = buttonLabel;
        if (!_mailCooldown.IsCoolingDown(SendEmailCodeButton))
            SendEmailCodeButton.SetCurrentValue(ContentControl.ContentProperty, UiText.Get(buttonLabel));
        EmailCodePanel.IsVisible = available && !verified && _emailCodeSent;
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        RegionPanel.IsEnabled = !value;
        SignInPanel.IsEnabled = !value;
        SubmitButton.IsEnabled = CanSubmitCurrentAuthAction;
        SignOutButton.IsEnabled = !value;
        AvatarPickerButton.IsEnabled = !value;
        if (value) CloseAvatarPicker();
        AccountSettingsCard.IsEnabled = !value;
        UpdateAuthInputState();
        UpdateMembershipInteractiveState();
        UpdateRegistrationCountdown();
        PresentSecuritySections();
        PresentOfficialCloudStorage();
    }

    private void OnRestartAppClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _restartApplication?.Invoke();
    }

    private void SetAccountStatus(string message, bool isError = false)
    {
        StatusText.Text = message;
        StatusText.Classes.Set("accountStatusError", isError && !string.IsNullOrWhiteSpace(message));
        if (!string.IsNullOrWhiteSpace(message))
            _showCapsule?.Invoke(message, !isError);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;

        var narrowHeader = width < 640;
        Grid.SetRow(HeaderActionsPanel, narrowHeader ? 1 : 0);
        Grid.SetColumn(HeaderActionsPanel, narrowHeader ? 0 : 1);
        Grid.SetColumnSpan(HeaderActionsPanel, narrowHeader ? 2 : 1);
        HeaderActionsPanel.HorizontalAlignment = narrowHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeaderActionsPanel.Margin = narrowHeader ? new Thickness(0, 10, 0, 0) : default;

        var narrowCard = width < 600;
        Grid.SetRow(AccountCardActions, narrowCard ? 1 : 0);
        Grid.SetColumn(AccountCardActions, narrowCard ? 1 : 2);
        Grid.SetColumnSpan(AccountCardActions, narrowCard ? 2 : 1);
        AccountCardActions.HorizontalAlignment = narrowCard ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        CloseAccountButton.HorizontalAlignment = narrowCard ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        var narrowFields = width < 580;
        ProfileFieldsGrid.ColumnDefinitions = new ColumnDefinitions(narrowFields ? "*" : "*,*");
        Grid.SetRow(ProfileEmailFieldPanel, narrowFields ? 1 : 0);
        Grid.SetColumn(ProfileEmailFieldPanel, narrowFields ? 0 : 1);
        ProfileSubmitGrid.ColumnDefinitions = new ColumnDefinitions(narrowFields ? "*" : "*,*");
        Grid.SetRow(ProfileSaveButton, narrowFields ? 1 : 0);
        Grid.SetColumn(ProfileSaveButton, narrowFields ? 0 : 1);
        PasswordFieldsGrid.ColumnDefinitions = new ColumnDefinitions(narrowFields ? "*" : "*,*");
        Grid.SetRow(ConfirmNewPasswordFieldPanel, narrowFields ? 1 : 0);
        Grid.SetColumn(ConfirmNewPasswordFieldPanel, narrowFields ? 0 : 1);

        var narrowCloud = width < 700;
        OfficialCloudQuotaContentGrid.ColumnDefinitions = new ColumnDefinitions(narrowCloud ? "*" : "*,Auto,300");
        OfficialCloudQuotaContentGrid.ColumnSpacing = narrowCloud ? 0 : 24;
        OfficialCloudQuotaContentGrid.RowSpacing = narrowCloud ? 10 : 0;
        Grid.SetRow(OfficialCloudQuotaDivider, narrowCloud ? 1 : 0);
        Grid.SetColumn(OfficialCloudQuotaDivider, narrowCloud ? 0 : 1);
        OfficialCloudQuotaDivider.Width = narrowCloud ? double.NaN : 1;
        OfficialCloudQuotaDivider.Height = narrowCloud ? 1 : double.NaN;
        OfficialCloudQuotaDivider.HorizontalAlignment = narrowCloud ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        OfficialCloudQuotaDivider.VerticalAlignment = narrowCloud ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        Grid.SetRow(OfficialCloudUsageColumn, narrowCloud ? 2 : 0);
        Grid.SetColumn(OfficialCloudUsageColumn, narrowCloud ? 0 : 2);

        SignInPanel.Width = Math.Min(460, Math.Max(240, width - 76));
    }

    private void OnModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ConfirmPasswordPanel is null || _busy) return;
        InvalidateRegistrationPending(clearStatus: false);
        ConfirmPasswordPanel.IsVisible = Register;
        PresentLoginMode();
        ApplyResetMode();
        ClearPasswords();
        SetAccountStatus("");
        if (_loaded && !_presenting && !IsRegionAccountAvailable && _status?.IsLoggedIn != true && Register)
            ShowChinaAccountUnavailableNotice(openDialog: true);
    }

    private void PresentLoginMode()
    {
        var regionAvailable = IsRegionAccountAvailable;
        var registrationAvailable = IsRegistrationAvailable;
        SignInHeading.IsVisible = !Register;
        RegisterHeading.IsVisible = Register;
        RegistrationNoticeBorder.IsVisible = regionAvailable && Register;
        RegistrationNoticeText.Text = registrationAvailable
            ? UiText.Get("国际区注册内测中。")
            : UiText.Get("注册暂未上线。当前版本无需注册即可免费使用全部功能。");
        RegistrationEmailPanel.IsVisible = !_resetMode && Register;
        RegistrationCodePanel.IsVisible = !_resetMode && Register;
        LoginIdentifierLabel.Text = UiText.Get(Register ? "用户名" : "用户名或邮箱");
        UsernameBox.MaxLength = Register ? 32 : 254;
        SubmitButton.Content = UiText.Get(!regionAvailable
            ? "暂未上线"
            : Register
                ? (registrationAvailable ? "注册" : "注册暂未上线")
                : "登录");
        SubmitButton.IsEnabled = CanSubmitCurrentAuthAction;
        AutomationProperties.SetName(SubmitButton, SubmitButton.Content?.ToString());
        AppleSignInButtonText.Text = UiText.Get(Register ? "通过 Apple 注册" : "通过 Apple 登录");
        UpdateAuthInputState();
        UpdateRegistrationCountdown();
    }

    private async void OnSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (Register)
        {
            if (!IsRegistrationAvailable)
            {
                SetAccountStatus(UiText.Get("注册暂未上线。当前版本无需注册即可免费使用全部功能。"), isError: true);
                return;
            }
            if (!EnsureNetworkEnabledForAction()) return;
            if (_registration.Pending is { } pending)
                await ConfirmRegistrationAsync(pending);
            else if (!string.IsNullOrWhiteSpace(RegistrationCodeBox.Text))
                await ResumeAndConfirmRegistrationAsync();
            else
                await BeginRegistrationAsync();
            return;
        }
        if (!EnsureNetworkEnabledForAction()) return;
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在登录…"));
        try
        {
            Present(await _accounts.SignInAsync(_status?.ServerUrl ?? "", UsernameBox.Text ?? "", PasswordBox.Text ?? "",
                cancellationToken: _lifetime.Token, expectedRegion: CurrentRegion, expectedSessionGeneration: _status?.SessionGeneration));
            await AwaitAvatarOperationSafeAsync();
            SetAccountStatus(UiText.Get("登录成功。"));
            await LoadMembershipAsync();
            if (_status?.IsLoggedIn == true && _memberStatus is { } member)
                AccountSignedIn?.Invoke(this, new(_status, member.Membership));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { ResetPasswordVisibility(); SetBusy(false); }
    }

    private async void OnForgotPasswordClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null || Register) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (!EnsureNetworkEnabledForAction()) return;
        var identifier = (UsernameBox.Text ?? "").Trim();
        if (!AccountValidation.IsLogin(identifier))
        { SetAccountStatus(UiText.Get("请输入有效的用户名或邮箱。"), isError: true); return; }
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在发送验证码…"));
        try
        {
            var serverUrl = _status?.ServerUrl ?? "";
            var region = CurrentRegion;
            _mailCooldown.Track(ForgotPasswordButton, await _accounts.RequestPasswordResetAsync(serverUrl, identifier, _lifetime.Token,
                expectedRegion: region, expectedSessionGeneration: _status?.SessionGeneration));
            _resetContext = (region, serverUrl, identifier);
            _resetMode = true;
            ApplyResetMode();
            ResetCodeBox.Text = ""; ResetPasswordBox.Text = ""; ResetConfirmPasswordBox.Text = "";
            SetAccountStatus("");
            ResetCodeBox.Focus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AccountApiException failure)
        {
            _mailCooldown.Track(ForgotPasswordButton, failure.RetryAfterSeconds);
            SetAccountStatus(UiText.Localize(failure.Message), isError: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { SetBusy(false); }
    }

    private async void OnResetSubmitClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!IsRegionAccountAvailable)
        {
            ShowChinaAccountUnavailableNotice(openDialog: true);
            return;
        }
        if (!EnsureNetworkEnabledForAction()) return;
        var currentIdentifier = (UsernameBox.Text ?? "").Trim();
        var currentServer = _status?.ServerUrl ?? "";
        if (_resetContext is { } resetContext
            && (resetContext.Region != CurrentRegion
                || !string.Equals(resetContext.ServerUrl, currentServer, StringComparison.Ordinal)
                || !string.Equals(resetContext.Identifier, currentIdentifier, StringComparison.OrdinalIgnoreCase)))
        {
            ExitPasswordResetDueToContextChange();
            return;
        }
        if ((ResetPasswordBox.Text ?? "") != (ResetConfirmPasswordBox.Text ?? ""))
        { SetAccountStatus(UiText.Get("两次输入的密码不一致。"), isError: true); return; }
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在重置密码…"));
        try
        {
            var user = await _accounts.ResetPasswordAsync(currentServer, currentIdentifier,
                ResetCodeBox.Text ?? "", ResetPasswordBox.Text ?? "", ResetConfirmPasswordBox.Text ?? "", _lifetime.Token);
            UsernameBox.Text = user.Username;
            _resetMode = false;
            _resetContext = null;
            ApplyResetMode();
            ClearPasswords();
            SetAccountStatus(UiText.Get("密码已重置，请使用新密码登录。"));
            PasswordBox.Focus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { SetBusy(false); }
    }

    private void ExitPasswordResetDueToContextChange()
    {
        _resetMode = false;
        _resetContext = null;
        ApplyResetMode();
        ClearPasswords();
        SetAccountStatus(UiText.Get("找回密码信息已变更，请重新获取验证码。"), isError: true);
    }

    private void OnResetCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _resetMode = false;
        _resetContext = null;
        ApplyResetMode();
        ResetCodeBox.Text = ""; ResetPasswordBox.Text = ""; ResetConfirmPasswordBox.Text = "";
        SetAccountStatus(UiText.Get("已返回登录。"));
    }

    private async void OnSendEmailCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        var expectedScope = CurrentAccountScope();
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在发送邮箱验证码…"));
        try
        {
            _mailCooldown.Track(SendEmailCodeButton, await _accounts.RequestEmailVerificationAsync(_lifetime.Token, expectedScope: expectedScope));
            _emailCodeSent = true;
            EmailCodeBox.Text = "";
            PresentEmailVerification();
            EmailCodeBox.Focus();
            SetAccountStatus(UiText.Get("验证码已发送至注册邮箱，有效期以邮件为准。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AccountApiException failure)
        {
            _mailCooldown.Track(SendEmailCodeButton, failure.RetryAfterSeconds);
            SetAccountStatus(UiText.Localize(failure.Message), isError: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
        }
        finally { SetBusy(false); }
    }

    private async void OnConfirmEmailCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || _accounts is null) return;
        if (!EnsureNetworkEnabledForAction()) return;
        var expectedScope = CurrentAccountScope();
        SetBusy(true);
        SetAccountStatus(UiText.Get("正在验证邮箱…"));
        try
        {
            Present(await _accounts.ConfirmEmailVerificationAsync(EmailCodeBox.Text ?? "", _lifetime.Token, expectedScope));
            EmailCodeBox.Text = "";
            SetAccountStatus(UiText.Get("邮箱验证成功。"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EmailCodeBox.Text = "";
            SetAccountStatus(UiText.Localize(exception.Message), isError: true);
            PresentEmailVerification();
        }
        finally { SetBusy(false); }
    }

    private AccountChangeScope? CurrentAccountScope() =>
        _status is { IsLoggedIn: true, User: { } user }
            ? new AccountChangeScope(user.Id, _status.Region, _status.ServerUrl, _status.SessionGeneration)
            : null;


}

internal sealed record AccountStateChangedEventArgs(
    AccountStatus Account,
    AccountMembership? Membership,
    DeviceFeatureStatus? DeviceStatus = null,
    OfficialCloudStorageStatus? OfficialCloud = null);
