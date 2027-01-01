using Avalonia.Controls;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// S3 sync settings, local change tracking and sync lifecycle.
/// </summary>
public partial class MainWindow
{
    private void PopulateSettingsControls() => PopulateSettingsControlsCore(false, false);

    private void PopulateSettingsControlsCore(bool preserveS3Draft, bool preserveEmailDraft)
    {
        _suppressAppSettingsAutoSave = true;
        try
        {
            MainThemeBox.SelectedIndex = (int)_appSettings.MainTheme;
            MainUiFontBox.SelectedIndex = (int)_appSettings.MainUiFont;
            ApplyMainAppearance();
            PreferredOpenFormatBox.SelectedIndex = _appSettings.PreferredOpenFormat switch
            {
                "pdf" => 1,
                "azw3" => 2,
                "mobi" => 3,
                _ => 0
            };
            SelectLanguageItem(UiLanguageBox, _appSettings.UiLanguage);
            CalibrePathBox.Text = _appSettings.CalibrePath;
            NetworkProxyBox.Text = _appSettings.Translation.GoogleProxyAddress;
            AiEnabledCheck.IsChecked = _appSettings.AiEnabled;
            DeleteBookAnnotationsCheck.IsChecked = _appSettings.DeleteAnnotationsWhenDeletingBook;
            AutoBackupCheck.IsChecked = _appSettings.AutoBackupEnabled;
            AutoBackupRetentionBox.Value = _appSettings.AutoBackupRetention;
            ReaderCacheModeBox.SelectedIndex = (int)_appSettings.ReaderCacheMode;
            AutoGenerateReaderFormatsCheck.IsChecked = _appSettings.AutoGenerateEpubAndAzw3OnImport;
            CollectionsMutuallyExclusiveCheck.IsChecked = _appSettings.CollectionsMutuallyExclusive;
            NetworkEnabledCheck.IsChecked = _appSettings.NetworkEnabled;
            UpdateCalibreDetectionStatus();
            PluginDeveloperModeCheck.IsChecked = _appSettings.PluginDeveloperMode;
            PluginBackgroundTasksCheck.IsChecked = _appSettings.PluginBackgroundTasksEnabled;
            InstallPluginFromFolderButton.IsVisible = _appSettings.PluginDeveloperMode;
            AutoUpdateCheck.IsChecked = _appSettings.AutoUpdateCheckEnabled;
            DevelopmentUpdateCheck.IsChecked = _appSettings.DevelopmentUpdateCheckEnabled;
            AutoConnectDeviceCheck.IsChecked = _appSettings.AutoConnectDevice;
            CompareKindleLibraryCheck.IsChecked = _appSettings.CompareKindleLibraryEnabled;
            SendToKindleWebEnabledCheck.IsChecked = _appSettings.SendToKindleWebEnabled;
            GridGalleryDisplayCheck.IsChecked = _appSettings.GridGalleryDisplay;
            StackBookSeriesCheck.IsChecked = _appSettings.StackBookSeries;
            ShowSyncStatusIconCheck.IsChecked = _appSettings.ShowSyncStatusIcon;
            ShowLibraryPresenceIconCheck.IsChecked = _appSettings.ShowLibraryPresenceIcon;
            _showUnearnedReadingMedals = _appSettings.ShowUnearnedReadingMedals;
            ReadingMaterialsCollapsedByDefaultCheck.IsChecked = _appSettings.ReadingMaterialsCollapsedByDefault;
            AboutVersionText.Text = T("版本 {0}", ApplicationVersion.GetDisplayVersion(typeof(MainWindow).Assembly));
            CheckForUpdatesButton.IsEnabled = _updateService is not null;
            var updateSupported = _updateService is not null;
            SetLocalizedStatusText(AboutUpdateStatusText, () => updateSupported
                ? T("尚未检查更新")
                : T("当前平台暂不支持应用内更新"));
            AboutLogsStatusText.Text = string.Empty;
            SettingsDataPathText.Text = _paths.Data;
            UpdateDiagnosticsTexts();
            if (!preserveEmailDraft)
            {
                PopulateKindleEmailControls();
            }
            if (!preserveS3Draft) PopulateS3SyncControls();
        }
        finally
        {
            _suppressAppSettingsAutoSave = false;
        }
    }

    private void PopulateS3SyncControls(S3SyncSettings? settingsOverride = null)
    {
        var settings = S3SyncSettings.Normalize(settingsOverride ?? _s3SyncStoredSettings.Settings);
        var wasSuppressing = _suppressS3SettingsDraftTracking;
        _suppressS3SettingsDraftTracking = true;
        try
        {
            if (settingsOverride is null) _s3SyncProviderSelectedByUser = false;
            EnsureSyncProviderItems();
            // A fresh profile with no prior sync choice defaults to Official
            // Cloud when offered, otherwise iCloud on Apple. Never substitute
            // a saved or partly configured connection.
            var isFresh = settingsOverride is null && IsFreshSyncProfile(settings);
            var previewOfficial = isFresh
                && ShouldShowOfficialSync
                && _s3SyncService.AvailableProviders.Any(item => item.Provider == SyncProvider.OfficialCloud);
            var previewICloud = isFresh
                && !previewOfficial
                && IsDesktopCloudSyncAllowed(SyncProvider.ICloud)
                && _s3SyncService.AvailableProviders.Any(item => item.Provider == SyncProvider.ICloud);
            var selected = previewOfficial ? SyncProvider.OfficialCloud
                : previewICloud ? SyncProvider.ICloud
                : settings.Provider;
            SyncProviderBox.SelectedItem = SyncProviderBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is SyncProviderDescriptor provider && provider.Provider == selected
                    && (selected != SyncProvider.Custom || provider.Id == settings.EffectiveProviderId));
            var hasSavedKey = !string.IsNullOrWhiteSpace(settings.EncryptionKey);
            S3SyncEnabledCheck.IsChecked = settings.Enabled && hasSavedKey;
            S3AutomaticSyncCheck.IsChecked = settings.AutomaticSyncEnabled && hasSavedKey;
            S3DownloadBookFilesCheck.IsChecked = settings.DownloadBookFilesOnSync;
            S3SyncIntervalBox.Value = settings.IntervalMinutes;
            S3EndpointBox.Text = settings.Endpoint;
            S3AccessKeyBox.Text = settings.AccessKey;
            S3SecretKeyBox.Text = settings.SecretKey;
            WebDavEndpointBox.Text = settings.WebDavEndpoint;
            WebDavUsernameBox.Text = settings.WebDavUsername;
            WebDavPasswordBox.Text = settings.WebDavPassword;
            S3BucketBox.Text = settings.Bucket;
            S3RegionBox.Text = settings.Region;
            S3PrefixBox.Text = settings.Provider == SyncProvider.OfficialCloud && settings.PersonalStoragePrefix.Length != 0
                ? settings.PersonalStoragePrefix : settings.Prefix;
            S3PathStyleCheck.IsChecked = settings.PathStyle;
            S3SkipTlsVerifyCheck.IsChecked = settings.SkipTlsVerify;
            PopulateSyncKeyControls(settings);
            S3TimeoutBox.Value = settings.TimeoutSeconds;
            S3ConcurrencyBox.Value = settings.ConcurrentRequests;
            UpdateSyncProviderControls();
        }
        finally
        {
            _suppressS3SettingsDraftTracking = wasSuppressing;
        }
        UpdateS3SettingsDraftState();
    }

    private S3SyncSettings ReadS3SyncSettingsFromControls() => IsSelectedDesktopCloudSyncRestricted
        ? _s3SyncStoredSettings.Settings with { Enabled = false, EncryptionKey = ReadSyncEncryptionKey() }
        : SelectedSyncProvider == SyncProvider.ICloud ? ReadICloudSettingsFromControls()
        : SelectedOfficialSync ? ReadOfficialSyncSettings()
        : S3SyncSettings.Normalize(new S3SyncSettings
    {
        Provider = SelectedSyncProvider,
        ICloudAccountIdentity = _s3SyncStoredSettings.Settings.ICloudAccountIdentity,
        ProviderChosenByUser = _s3SyncStoredSettings.Settings.ProviderChosenByUser,
        Enabled = S3SyncEnabledCheck.IsChecked == true,
        AutomaticSyncEnabled = S3AutomaticSyncCheck.IsChecked == true,
        DownloadBookFilesOnSync = S3DownloadBookFilesCheck.IsChecked == true,
        IntervalMinutes = S3SyncIntervalBox.Value is { } interval ? (int)interval : 30,
        Endpoint = S3EndpointBox.Text?.Trim() ?? string.Empty,
        AccessKey = S3AccessKeyBox.Text?.Trim() ?? string.Empty,
        SecretKey = S3SecretKeyBox.Text ?? string.Empty,
        WebDavEndpoint = WebDavEndpointBox.Text ?? string.Empty,
        WebDavUsername = WebDavUsernameBox.Text ?? string.Empty,
        WebDavPassword = WebDavPasswordBox.Text ?? string.Empty,
        Bucket = S3BucketBox.Text?.Trim() ?? string.Empty,
        Region = S3RegionBox.Text?.Trim() ?? string.Empty,
        Prefix = S3PrefixBox.Text?.Trim() ?? string.Empty,
        PathStyle = S3PathStyleCheck.IsChecked == true,
        SkipTlsVerify = S3SkipTlsVerifyCheck.IsChecked == true,
        EncryptionKey = ReadSyncEncryptionKey(),
        AccountRegion = _modules.DataRegion,
        // Historical connection metadata is inert and is not rebound on login.
        AccountServerUrl = _s3SyncStoredSettings.Settings.AccountServerUrl,
        AccountUserId = _s3SyncStoredSettings.Settings.AccountUserId,
        TimeoutSeconds = S3TimeoutBox.Value is { } timeout ? (int)timeout : 60,
        ConcurrentRequests = S3ConcurrencyBox.Value is { } concurrency ? (int)concurrency : 4
    });

    private S3SyncSettings ReadOfficialSyncSettings()
    {
        var saved = _s3SyncStoredSettings.Settings;
        var provider = SelectedSyncProvider;
        var custom = provider == SyncProvider.Custom ? OfficialCloudQaProviderFactory.ProviderId : "";
        var sameProvider = saved.Provider == provider && (provider != SyncProvider.Custom || saved.EffectiveProviderId == custom);
        return S3SyncSettings.Normalize(new()
        {
            Provider = provider,
            CustomProviderId = custom,
            AccountRegion = _modules.DataRegion,
            AccountServerUrl = sameProvider ? saved.AccountServerUrl : "",
            AccountUserId = sameProvider ? saved.AccountUserId : Guid.Empty,
            OfficialCloudGeneration = sameProvider ? saved.OfficialCloudGeneration : (_officialSyncOffer?.SyncGeneration ?? 0),
            ProviderChosenByUser = sameProvider && saved.ProviderChosenByUser,
            Enabled = S3SyncEnabledCheck.IsChecked == true,
            AutomaticSyncEnabled = S3AutomaticSyncCheck.IsChecked == true,
            DownloadBookFilesOnSync = S3DownloadBookFilesCheck.IsChecked == true,
            IntervalMinutes = S3SyncIntervalBox.Value is { } interval ? (int)interval : 30,
            ConcurrentRequests = 2,
            EncryptionKey = ReadSyncEncryptionKey()
        });
    }

    private Task<bool> SaveS3SyncSettingsFromControlsAsync(bool showStatus = true, CancellationToken cancellationToken = default)
    {
        if (_s3SettingsSaveTask is { IsCompleted: false } pending) return pending;
        if (_s3SyncBusy) return Task.FromResult(false);
        _s3SettingsSaveTask = PersistS3SyncSettingsAsync(showStatus, cancellationToken);
        return _s3SettingsSaveTask;
    }

    private async Task<bool> PersistS3SyncSettingsAsync(bool showStatus, CancellationToken cancellationToken)
    {
        var settings = ReadS3SyncSettingsFromControls();
        if (IsSelectedDesktopCloudSyncRestricted)
        {
            // The backup key remains editable without activating the paused provider.
            if (!_syncKeyEditing && settings.EncryptionKey == _s3SyncStoredSettings.Settings.EncryptionKey) return false;
        }
        else settings = settings with { ProviderChosenByUser = true };
        var editVersion = _s3SettingsEditVersion;
        if (settings.Provider == SyncProvider.OfficialCloud && settings.Enabled && !_appSettings.NetworkEnabled)
        {
            SetLocalizedStatusText(S3SyncStatusText, () => T("请先开启“允许网络功能”。"));
            return false;
        }
        if (settings.Provider == SyncProvider.OfficialCloud && settings.Enabled && !CanUseSelectedOfficialCloud)
        {
            SetLocalizedStatusText(S3SyncStatusText, () => T(SyncBuyoutSession.OfficialCloudRequirement));
            return false;
        }
        var validation = settings.Enabled ? settings.Validate() : null;
        if (validation is not null)
        {
            SetLocalizedStatusText(S3SyncStatusText, () => UiText.Localize(validation));
            return false;
        }

        var storedEncryptionKey = S3SyncSettings.Normalize(_s3SyncStoredSettings.Settings).EncryptionKey;
        if (_syncKeyEditing || settings.EncryptionKey != storedEncryptionKey)
        {
            if (!IsSelectedDesktopCloudSyncRestricted && _s3SyncStoredSettings.Settings.Enabled
                && !string.IsNullOrWhiteSpace(storedEncryptionKey))
            {
                SetLocalizedStatusText(S3SyncStatusText, () => T("更改密钥前请先关闭同步。"));
                return false;
            }
            if (!IsSyncKeyDraftConfirmed)
            {
                SetLocalizedStatusText(S3SyncStatusText, () => T("两次输入的加密密钥不一致，请重新输入。"));
                return false;
            }
        }
        var confirmedSyncKeyInThisSave = _syncKeyEditing
            || !string.Equals(settings.EncryptionKey, storedEncryptionKey, StringComparison.Ordinal);
        if (confirmedSyncKeyInThisSave)
        {
            var repeatedKey = S3EncryptionKeyConfirmBox.Text ?? string.Empty;
            if (settings.EncryptionKey.Length > 0
                && !string.Equals(settings.EncryptionKey, repeatedKey, StringComparison.Ordinal))
            {
                SetLocalizedStatusText(S3SyncStatusText, () => T("两次输入的加密密钥不一致，请重新输入。"));
                return false;
            }

            var confirmed = settings.EncryptionKey.Length > 0
                ? await ConfirmAsync(
                    T("确认加密密钥"),
                    T("加密密钥用于加密备份和自备存储中的同步数据。请确认两次输入一致，并已妥善保存。密钥遗忘后无法找回，已有加密数据也无法恢复。"),
                    T("使用此密钥"))
                : await ConfirmAsync(
                    T("清除加密密钥"),
                    T("清除本机保存的加密密钥后，将无法再解密已有加密备份或云端同步数据。确定清除吗？"),
                    T("清除密钥"));
            if (!confirmed)
            {
                SetLocalizedStatusText(S3SyncStatusText, null);
                return false;
            }
        }

        _s3SettingsSaving = true;
        SetS3SyncControlsBusy(_s3SyncBusy);
        try
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token, cancellationToken);
            settings = await BindSyncRegionAsync(settings, linkedCancellation.Token);
            if (settings.Provider == SyncProvider.OfficialCloud && _officialSyncOffer is { } offer)
            {
                if (_s3SyncStoredSettings.Settings.Provider == SyncProvider.OfficialCloud
                    && _s3SyncStoredSettings.Settings.OfficialCloudGeneration != offer.SyncGeneration)
                {
                    if (confirmedSyncKeyInThisSave && !string.IsNullOrWhiteSpace(settings.EncryptionKey)
                        && OfficialSyncScope(_syncAccountStatus) is { } confirmedScope
                        && _s3SyncService is S3SyncService confirmedOfficialSync)
                    {
                        await confirmedOfficialSync.PrepareOfficialCloudAfterResetAsync(
                            confirmedScope, offer.SyncGeneration, linkedCancellation.Token);
                        ClearS3SyncHistory();
                        settings = settings with { OfficialCloudGeneration = offer.SyncGeneration };
                    }
                    else if (settings.Enabled
                        && OfficialSyncScope(_syncAccountStatus) is { } scope
                        && _s3SyncService is S3SyncService officialSync)
                    {
                        var confirmedReset = await ConfirmAsync(
                            T("云端同步"),
                            T("云端同步已重置，请设置新密钥并重新确认同步。"),
                            T("继续"));
                        if (!confirmedReset)
                        {
                            SetLocalizedStatusText(S3SyncStatusText, null);
                            return false;
                        }
                        await officialSync.PrepareOfficialCloudAfterResetAsync(scope, offer.SyncGeneration, linkedCancellation.Token);
                        ClearS3SyncHistory();
                        _s3SyncStoredSettings = await _s3SyncService.LoadSettingsAsync(linkedCancellation.Token);
                        RefreshS3SyncIndicatorFromSettings();
                        PopulateS3SyncControls();
                        OpenSyncEncryptionKeySettings();
                        SetLocalizedStatusText(S3SyncStatusText, () => T("云端同步已重置，请设置新密钥并重新确认同步。"));
                        return false;
                    }
                }
                else if (settings.Enabled && _s3SyncStoredSettings.Settings.Provider != SyncProvider.OfficialCloud)
                {
                    settings = settings with { OfficialCloudGeneration = offer.SyncGeneration };
                }
            }
            if (settings.Provider == SyncProvider.ICloud && settings.Enabled)
            {
                var readiness = await _s3SyncService.CheckProviderReadinessAsync(settings, linkedCancellation.Token);
                if (!readiness.CanSync)
                {
                    _iCloudReadiness = readiness;
                    SetLocalizedStatusText(S3SyncStatusText, () => UiText.Localize(readiness.Message ?? readiness.Title));
                    return false;
                }
            }
            await _s3SyncService.SaveSettingsAsync(_s3SyncStoredSettings.DeviceId, settings, linkedCancellation.Token);
            var draftUnchanged = _s3SettingsEditVersion == editVersion
                && (ReadS3SyncSettingsFromControls() with { ProviderChosenByUser = settings.ProviderChosenByUser }) == settings;
            settings = (await _s3SyncService.LoadSettingsAsync(linkedCancellation.Token)).Settings;
            if (settings != _s3SyncStoredSettings.Settings)
            {
                _s3DeletionConfirmationPending = false;
                _s3SyncCancelledByUser = false;
                var previous = _s3SyncStoredSettings.Settings;
                var targetChanged = !SyncScheduleTarget.Same(_s3SyncStoredSettings,
                    new S3SyncStoredSettings(_s3SyncStoredSettings.DeviceId, settings));
                if (targetChanged)
                {
                    _localSyncChanges.SwitchTarget();
                    _lastS3SyncAt = null;
                    ClearS3SyncHistory();
                }
                // Changing timeout, concurrency or polling interval alone is local.
                if (targetChanged || (!previous.Enabled && settings.Enabled)
                    || (!previous.AutomaticSyncEnabled && settings.AutomaticSyncEnabled)
                    || (!previous.DownloadBookFilesOnSync && settings.DownloadBookFilesOnSync))
                    _localSyncChanges.MarkChanged();
            }
            _s3SyncStoredSettings = new S3SyncStoredSettings(_s3SyncStoredSettings.DeviceId, settings);
            RefreshS3SyncIndicatorFromSettings();
            // An edit made while persistence was awaiting I/O belongs to the
            // next draft and must not be replaced by the older saved snapshot.
            if (draftUnchanged) PopulateS3SyncControls();
            else UpdateS3SettingsDraftState();
            if (IsAutomaticS3SyncReady()) ScheduleS3LocalChangeSync(S3LocalChangeSyncDebounce);
            else _s3LocalChangeSyncTimer.Stop();
            UpdateOfficialCloudChangeListener();
            if (showStatus) SetLocalizedStatusText(S3SyncStatusText, null);
            return true;
        }
        catch (Exception exception)
        {
            var errorMessage = exception.Message;
            SetLocalizedStatusText(S3SyncStatusText,
                () => T("保存 同步设置失败：{0}", UiText.Localize(errorMessage)));
            return false;
        }
        finally
        {
            _s3SettingsSaving = false;
            SetS3SyncControlsBusy(_s3SyncBusy);
        }
    }
}
