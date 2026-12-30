using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// Expanders, AI settings and sync provider controls.
/// </summary>
public partial class MainWindow
{
    private void OpenSettingsExpander(string category, Expander expander)
    {
        if (BlockNavigationWhileTransferring()) return;
        ShowStage3Page(SettingsPage, SettingsNavigationButton);
        ShowSettingsSection(category);
        expander.IsExpanded = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (expander.IsEffectivelyVisible) expander.BringIntoView();
        }, DispatcherPriority.Loaded);
        UpdateS3SettingsActions();
    }

    private async void SettingsExpander_Expanded(object? sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source)) return;
        UpdateS3SettingsActions();
        try
        {
            if (ReferenceEquals(sender, SettingsAiExpander))
                await EnsureMainReaderAiSettingsLoadedAsync();
            else if (ReferenceEquals(sender, SettingsTtsExpander))
                await EnsureFishAudioSettingsLoadedAsync();
            else if (ReferenceEquals(sender, SettingsTrashExpander))
                await RefreshTrashItemsAsync();
            else if (ReferenceEquals(sender, SettingsDiagnosticsExpander))
                await RefreshPlatformDiagnosticsAsync();
            else if (ReferenceEquals(sender, SettingsLocalResourcesExpander))
                await RefreshManagedResourcesAsync(_lifetimeCancellation.Token);
            else if (ReferenceEquals(sender, SettingsS3Expander))
                await Task.WhenAll(RefreshICloudReadinessAsync(), RefreshOfficialSyncOfferAsync());
            else if (ReferenceEquals(sender, SettingsStorageUsageExpander))
                await RefreshStorageUsageAsync();
            else if (ReferenceEquals(sender, ReadingCompanionExpander))
            {
                RequestAccountProfileRefresh(force: _companionAccountStatus?.User?.CompanionNames is null);
                await RefreshReadingCompanionStatsAsync();
            }
            else if (ReferenceEquals(sender, SettingsMcpExpander))
            {
                RefreshMcpExecutableStatus();
                StartMcpStatusMonitoring();
            }
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            SettingsStatusText.Text = T("读取设置失败：{0}", UiText.Localize(exception.Message));
        }
    }

    private void SettingsExpander_Collapsed(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander expander || !ReferenceEquals(sender, e.Source)) return;
        if (ReferenceEquals(expander, SettingsMcpExpander)) _mcpStatusTimer?.Stop();
        if (FocusManager?.GetFocusedElement() is Control focused
            && (!focused.IsEffectivelyVisible
                || (ReferenceEquals(expander, SettingsS3Expander) && focused.GetVisualAncestors().Contains(SettingsS3ActionBar))))
            expander.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault()?.Focus();
        UpdateS3SettingsActions();
    }

    private async Task EnsureMainReaderAiSettingsLoadedAsync()
    {
        if (_mainReaderAiSettingsLoaded) return;
        if (_mainReaderAiSettingsLoadTask is { IsCompleted: false } pending)
        {
            await pending;
            return;
        }
        _mainReaderAiSettingsLoadTask = LoadMainReaderAiSettingsAsync();
        await _mainReaderAiSettingsLoadTask;
    }

    private void EnsureSyncProviderItems()
    {
        // Provider enum 2 is retired, so an item's index is not its wire value.
        // Populate before controls load their saved provider, not during the
        // later auto-save setup (which would reset a restored iCloud choice).
        var providers = _s3SyncService.AvailableProviders
            .Where(provider => IsDesktopCloudSyncAllowed(provider.Provider)
                && (provider.Provider != SyncProvider.OfficialCloud || ShouldShowOfficialSync))
            .OrderBy(provider => provider.Provider != SyncProvider.OfficialCloud)
            .ToArray();
        if (SyncProviderBox.Items.OfType<ComboBoxItem>().Select(item => item.Tag).SequenceEqual(providers)) return;
        var selectedId = (SyncProviderBox.SelectedItem as ComboBoxItem)?.Tag is SyncProviderDescriptor selected
            ? selected.Id : _s3SyncStoredSettings.Settings.EffectiveProviderId;
        var wasSuppressing = _suppressS3SettingsDraftTracking;
        _suppressS3SettingsDraftTracking = true;
        try
        {
            SyncProviderBox.Items.Clear();
            foreach (var provider in providers)
            {
                var item = new ComboBoxItem { Content = provider.DisplayName, Tag = provider };
                if (provider.Provider == SyncProvider.OfficialCloud)
                    item.Bind(ContentControl.ContentProperty, this.GetResourceObservable("Sync.OfficialCloudLabel"));
                SyncProviderBox.Items.Add(item);
            }
            SyncProviderBox.SelectedItem = SyncProviderBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is SyncProviderDescriptor provider && provider.Id == selectedId)
                ?? SyncProviderBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                    item.Tag is SyncProviderDescriptor provider && provider.Id == _s3SyncStoredSettings.Settings.EffectiveProviderId);
        }
        finally { _suppressS3SettingsDraftTracking = wasSuppressing; }
    }

    private void ConfigureS3SettingsDraftTracking()
    {
        EnsureSyncProviderItems();
        S3SyncEnabledCheck.IsCheckedChanged += (_, _) => HandleS3SyncToggleChanged(S3SyncEnabledCheck);
        S3AutomaticSyncCheck.IsCheckedChanged += (_, _) => HandleS3SyncToggleChanged(S3AutomaticSyncCheck);
        S3DownloadBookFilesCheck.IsCheckedChanged += (_, _) =>
        {
            if (_suppressS3SettingsDraftTracking) return;
            S3SettingsFieldChanged();
            if (SelectedSyncProvider == SyncProvider.ICloud)
                _ = PersistICloudToggleAsync(S3DownloadBookFilesCheck);
        };
        ToggleSwitch[] switches = [S3PathStyleCheck, S3SkipTlsVerifyCheck];
        foreach (var control in switches) control.IsCheckedChanged += (_, _) => S3SettingsFieldChanged();
        TextBox[] fields = [S3EndpointBox, S3AccessKeyBox, S3SecretKeyBox, S3BucketBox, S3RegionBox, S3PrefixBox,
            S3EncryptionKeyBox, S3EncryptionKeyConfirmBox,
            WebDavEndpointBox, WebDavUsernameBox, WebDavPasswordBox];
        foreach (var control in fields)
            control.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty) S3SettingsFieldChanged();
            };
        NumericUpDown[] numbers = [S3SyncIntervalBox, S3TimeoutBox, S3ConcurrencyBox];
        foreach (var control in numbers) control.ValueChanged += (_, _) => S3SettingsFieldChanged();
        SyncProviderBox.SelectionChanged += (_, _) =>
        {
            if (!_suppressS3SettingsDraftTracking)
                _s3SyncProviderSelectedByUser = true;
            if (!_suppressS3SettingsDraftTracking
                && (SelectedSyncProvider == SyncProvider.ICloud || ICloudConnectionPanel.IsVisible || SelectedOfficialSync
                    || _wasOfficialSyncSelected || OfficialSyncNoticeText.IsVisible || DesktopCloudSyncRestrictionText.IsVisible))
            {
                // Previewing another provider must never enable it.
                _suppressS3SettingsDraftTracking = true;
                try
                {
                    var saved = _s3SyncStoredSettings.Settings;
                    var sameProvider = saved.Provider == SelectedSyncProvider
                        && (saved.Provider != SyncProvider.Custom || saved.EffectiveProviderId == SelectedProviderDescriptor?.Id);
                    S3SyncEnabledCheck.IsChecked = sameProvider && saved.Enabled && !string.IsNullOrWhiteSpace(saved.EncryptionKey);
                }
                finally { _suppressS3SettingsDraftTracking = false; }
            }
            UpdateSyncProviderControls();
            S3SettingsFieldChanged();
        };
        UpdateSyncProviderControls();
        UpdateS3SettingsDraftState();
    }

    private SyncProviderDescriptor? SelectedProviderDescriptor => (SyncProviderBox.SelectedItem as ComboBoxItem)?.Tag as SyncProviderDescriptor;
    private SyncProvider SelectedSyncProvider => SelectedProviderDescriptor?.Provider ?? _s3SyncStoredSettings.Settings.Provider;
    private bool SelectedOfficialCloudQa => SelectedProviderDescriptor?.Id == OfficialCloudQaProviderFactory.ProviderId;
    private bool SelectedOfficialSync => SelectedSyncProvider == SyncProvider.OfficialCloud || SelectedOfficialCloudQa;

    private void UpdateSyncProviderControls()
    {
        var provider = SelectedSyncProvider;
        var s3 = provider == SyncProvider.S3;
        var webDav = provider == SyncProvider.WebDav;
        var iCloud = provider == SyncProvider.ICloud;
        var officialQa = SelectedOfficialSync;
        _wasOfficialSyncSelected = officialQa;
        var restricted = IsSelectedDesktopCloudSyncRestricted;
        DesktopCloudSyncRestrictionText.Text = UiText.Get(AccountService.InternalBetaSyncRequirement);
        SetProviderVisibility(DesktopCloudSyncRestrictionText, restricted);
        SetProviderVisibility(S3ConnectionPanel, s3);
        SetProviderVisibility(WebDavConnectionPanel, webDav);
        SetProviderVisibility(ICloudConnectionPanel, iCloud && !restricted
            && _s3SyncService.AvailableProviders.Any(item => item.Provider == SyncProvider.ICloud));
        SetProviderVisibility(S3SyncTogglesPanel, !restricted);
        SetProviderVisibility(S3RegionRow, s3);
        SetProviderVisibility(S3PrefixRow, !iCloud && !officialQa);
        SetProviderVisibility(S3TimeoutRow, !iCloud && !officialQa);
        SetProviderVisibility(S3SyncIntervalRow, !iCloud && !officialQa);
        SetProviderVisibility(S3PathStyleCheck, s3);
        SetProviderVisibility(S3SkipTlsVerifyCheck, !iCloud && !officialQa);
        SetProviderVisibility(S3ConcurrencyRow, !iCloud && !officialQa);
        SetProviderVisibility(SettingsS3ProfileExpander, !iCloud && !officialQa);
        _settingsSearchCache.Clear();
        if (!string.IsNullOrWhiteSpace(SettingsSearchBox.Text))
            SettingsSearchBox_TextChanged(null, new TextChangedEventArgs(TextBox.TextChangedEvent));
        UpdateAccountSyncPresentation();
        UpdateOfficialSyncNotice();
        if (iCloud && !restricted && IsLoaded) _ = RefreshICloudReadinessAsync();
        else { _iCloudReadinessCancellation?.Cancel(); _iCloudReadinessVersion++; }

        static void SetProviderVisibility(Control control, bool visible)
        {
            control.IsVisible = visible;
            // Category visibility and collapsed expanders remain searchable;
            // only options belonging to another provider are excluded.
            control.Classes.Set("syncProviderHidden", !visible);
        }
    }

    private void HandleS3SyncToggleChanged(ToggleSwitch toggle)
    {
        if (_suppressS3SettingsDraftTracking)
            return;

        if (toggle.IsChecked == true && !HasReadySyncEncryptionKey(out var missingKey, out var unconfirmedKey))
        {
            var wasSuppressing = _suppressS3SettingsDraftTracking;
            _suppressS3SettingsDraftTracking = true;
            try { toggle.IsChecked = false; }
            finally { _suppressS3SettingsDraftTracking = wasSuppressing; }

            Func<string> messageFactory = missingKey
                ? () => T("开启同步前，请先在下方设置加密密钥。")
                : () => T("请先再次输入并确认一致的加密密钥，再开启同步。");
            var message = messageFactory();
            SetLocalizedStatusText(S3SyncStatusText, messageFactory);
            _ = ShowMessageAsync(
                T("需要设置加密密钥"),
                message,
                secondaryActionText: T("去设置"),
                secondaryAction: () => OpenSyncEncryptionKeySettings(unconfirmedKey));
            return;
        }

        S3SettingsFieldChanged();
        if (SelectedSyncProvider == SyncProvider.ICloud) _ = PersistICloudToggleAsync(toggle);
    }

    private bool HasReadySyncEncryptionKey(out bool missingKey, out bool unconfirmedKey)
    {
        var savedKey = S3SyncSettings.Normalize(_s3SyncStoredSettings.Settings).EncryptionKey;
        var key = ReadSyncEncryptionKey();
        var confirmation = S3EncryptionKeyConfirmBox.Text ?? string.Empty;
        missingKey = string.IsNullOrWhiteSpace(key);
        unconfirmedKey = !missingKey
            && !string.Equals(key, savedKey, StringComparison.Ordinal)
            && !string.Equals(key, confirmation, StringComparison.Ordinal);
        return !missingKey && !unconfirmedKey;
    }

    private void S3SettingsFieldChanged()
    {
        if (_suppressS3SettingsDraftTracking) return;
        // If the encryption key is cleared while sync switches are on, turn
        // them off immediately so sync cannot remain enabled without a key.
        if (string.IsNullOrWhiteSpace(ReadSyncEncryptionKey())
            && (S3SyncEnabledCheck.IsChecked == true || S3AutomaticSyncCheck.IsChecked == true))
        {
            var wasSuppressing = _suppressS3SettingsDraftTracking;
            _suppressS3SettingsDraftTracking = true;
            try
            {
                S3SyncEnabledCheck.IsChecked = false;
                S3AutomaticSyncCheck.IsChecked = false;
            }
            finally { _suppressS3SettingsDraftTracking = wasSuppressing; }
        }
        _s3TestConnectionCancellation?.Cancel();
        _s3SettingsEditVersion++;
        SetLocalizedStatusText(S3SyncStatusText, null);
        UpdateS3SettingsDraftState();
    }

    private void UpdateS3SettingsDraftState()
    {
        if (IsSelectedDesktopCloudSyncRestricted)
        {
            _s3SettingsDirty = _syncKeyEditing
                || ReadSyncEncryptionKey() != _s3SyncStoredSettings.Settings.EncryptionKey;
            UpdateS3SettingsActions();
            return;
        }
        var saved = S3SyncSettings.Normalize(_s3SyncStoredSettings.Settings);
        // The form safely disables both switches without a key. Compare with
        // that same displayed baseline, not an inert automatic-sync default.
        // Removing a previously saved key still differs from the saved record.
        if (string.IsNullOrWhiteSpace(saved.EncryptionKey))
            saved = saved with { Enabled = false, AutomaticSyncEnabled = false };
        var draft = ReadS3SyncSettingsFromControls();
        if (saved.Provider == SyncProvider.OfficialCloud && draft.Provider == SyncProvider.OfficialCloud)
        {
            // Only this form's fields, not dormant self-storage credentials.
            saved = new S3SyncSettings
            {
                Provider = saved.Provider, Enabled = saved.Enabled, AccountRegion = saved.AccountRegion,
                AccountUserId = saved.AccountUserId, AccountServerUrl = saved.AccountServerUrl,
                OfficialCloudGeneration = saved.OfficialCloudGeneration,
                ProviderChosenByUser = saved.ProviderChosenByUser, AutomaticSyncEnabled = saved.AutomaticSyncEnabled,
                DownloadBookFilesOnSync = saved.DownloadBookFilesOnSync, IntervalMinutes = saved.IntervalMinutes,
                ConcurrentRequests = 2, EncryptionKey = saved.EncryptionKey
            };
        }
        var normalizedSaved = S3SyncSettings.Normalize(_s3SyncStoredSettings.Settings);
        var freshOfficialPreview = draft.Provider == SyncProvider.OfficialCloud
            && saved.Provider != SyncProvider.OfficialCloud
            && !draft.Enabled
            && IsFreshSyncProfile(normalizedSaved);
        _s3SettingsDirty = _syncKeyEditing
            || (draft.Provider == SyncProvider.ICloud && saved.Provider != SyncProvider.ICloud && !draft.Enabled
                ? draft.EncryptionKey != saved.EncryptionKey
                : freshOfficialPreview
                    ? draft.EncryptionKey != saved.EncryptionKey
                        || draft.AutomaticSyncEnabled != saved.AutomaticSyncEnabled
                        || draft.DownloadBookFilesOnSync != saved.DownloadBookFilesOnSync
                        || draft.IntervalMinutes != saved.IntervalMinutes
                    : draft != saved);
        UpdateS3SettingsActions();
    }

    private void UpdateS3SettingsActions()
    {
        if (SettingsS3ActionBar is null) return;
        var restricted = IsSelectedDesktopCloudSyncRestricted;
        SettingsS3ActionBar.IsVisible = _activeSettingsCategory.Equals("Data", StringComparison.OrdinalIgnoreCase)
            && SettingsS3Expander.IsExpanded && (!restricted || _s3SettingsDirty || _s3SettingsSaving);
        S3DetailsButton.IsVisible = !restricted;
        var saved = _s3SyncStoredSettings.Settings;
        var requiresProviderConfirmation = saved.IsConfigured && !saved.HasChosenCustomProvider;
        var editingKey = _syncKeyEditing || string.IsNullOrWhiteSpace(saved.EncryptionKey);
        var keyMismatch = editingKey
            && !string.IsNullOrWhiteSpace(ReadSyncEncryptionKey())
            && !string.IsNullOrEmpty(S3EncryptionKeyConfirmBox.Text)
            && !IsSyncKeyDraftConfirmed;
        var draftStatus = _s3SettingsSaving ? T("正在保存同步设置…")
            : keyMismatch ? T("两次输入的加密密钥不一致，请重新输入。")
            : _s3SettingsDirty ? T("有未保存的修改 · 保存后生效")
            : requiresProviderConfirmation ? saved.Provider == SyncProvider.ICloud
                ? T("请确认同步方式并保存后再同步。")
                : T("请确认自备 S3 / WebDAV 连接信息并保存后再同步。")
            : saved.IsConfigured ? null
            : T("尚未配置 · 填写连接信息后保存");
        S3DraftStatusText.Text = string.IsNullOrEmpty(draftStatus)
            ? string.Empty
            : ReadS3SyncSettingsFromControls().ProviderName + " · " + draftStatus;
        var iCloud = SelectedSyncProvider == SyncProvider.ICloud;
        var official = SelectedSyncProvider == SyncProvider.OfficialCloud;
        var officialReadOnly = official && !CanUseSelectedOfficialCloud;
        var canDisableOfficial = officialReadOnly && saved.Provider == SyncProvider.OfficialCloud && saved.Enabled;
        S3TestConnectionButton.IsVisible = !iCloud && !restricted;
        S3SaveSettingsButton.IsVisible = !iCloud || _syncKeyEditing || ReadSyncEncryptionKey() != saved.EncryptionKey;
        S3DiscardSettingsButton.IsVisible = !iCloud || _s3SettingsDirty;
        S3SyncNowButton.IsVisible = !restricted && (!iCloud || (saved.Provider == SyncProvider.ICloud && saved.Enabled));
        S3DraftStatusText.IsVisible = !string.IsNullOrEmpty(draftStatus)
            && (!iCloud || _s3SettingsSaving || S3SaveSettingsButton.IsVisible);
        S3SyncNowButton.Classes.Set("quiet", true);
        S3SaveSettingsButton.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving
            && (_s3SettingsDirty || requiresProviderConfirmation)
            && (restricted && _s3SettingsDirty || !officialReadOnly || canDisableOfficial && S3SyncEnabledCheck.IsChecked != true);
        S3DiscardSettingsButton.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving && _s3SettingsDirty;
        S3SyncEnabledCheck.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving
            && (!officialReadOnly || canDisableOfficial && S3SyncEnabledCheck.IsChecked == true);
        S3AutomaticSyncCheck.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving && !officialReadOnly;
        S3DownloadBookFilesCheck.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving && !officialReadOnly;
        S3TestConnectionButton.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving && !officialReadOnly && _s3TestConnectionCancellation is null;
        S3SyncNowButton.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving && !_s3SettingsDirty && !officialReadOnly
            && saved.IsConfigured && saved.HasChosenCustomProvider
            && _s3SyncService.AvailableProviders.Any(provider => provider.Provider == saved.Provider);
        if (!restricted) UpdateICloudReadinessControls();
        if (_syncKeyEditing || ReadSyncEncryptionKey() != saved.EncryptionKey)
            S3SaveSettingsButton.IsEnabled &= IsSyncKeyDraftConfirmed;
        UpdateSyncKeyControls();
    }

    private void S3DiscardSettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_s3SyncBusy || _s3SettingsSaving) return;
        PopulateS3SyncControls();
        SetLocalizedStatusText(S3ConnectionProfileStatusText, null);
        SetLocalizedStatusText(S3SyncStatusText, () => T("已放弃修改，恢复为上次保存的配置。"));
    }
}
