using Avalonia.Interactivity;
using Libzora.Core;

namespace Libzora;

/// <summary>Saved keys stay in the protected settings model, never in a display field.</summary>
public partial class MainWindow
{
    private bool _syncKeyEditing;

    private string ReadSyncEncryptionKey() => _syncKeyEditing
        || string.IsNullOrWhiteSpace(_s3SyncStoredSettings.Settings.EncryptionKey)
            ? S3EncryptionKeyBox.Text ?? string.Empty
            : _s3SyncStoredSettings.Settings.EncryptionKey;

    private void PopulateSyncKeyControls(S3SyncSettings settings)
    {
        _syncKeyEditing = settings.EncryptionKey != _s3SyncStoredSettings.Settings.EncryptionKey;
        S3EncryptionKeyBox.Text = _syncKeyEditing ? settings.EncryptionKey : string.Empty;
        S3EncryptionKeyConfirmBox.Text = string.Empty;
        UpdateSyncKeyControls();
    }

    private bool CanEditSyncKey => !_s3SyncBusy && !_s3SettingsSaving
        && (IsSelectedDesktopCloudSyncRestricted
            || !(_s3SyncStoredSettings.Settings.Enabled && !string.IsNullOrWhiteSpace(_s3SyncStoredSettings.Settings.EncryptionKey))
                && S3SyncEnabledCheck.IsChecked != true);

    private bool IsSyncKeyDraftConfirmed => !string.IsNullOrWhiteSpace(ReadSyncEncryptionKey())
        && ReadSyncEncryptionKey() == S3EncryptionKeyConfirmBox.Text;

    private void UpdateSyncKeyControls()
    {
        if (S3EncryptionKeyEditorPanel is null) return;
        var hasKey = !string.IsNullOrWhiteSpace(_s3SyncStoredSettings.Settings.EncryptionKey);
        var editing = !hasKey || _syncKeyEditing;
        S3EncryptionKeyEditorPanel.IsVisible = editing;
        S3EncryptionKeyEditorPanel.IsEnabled = CanEditSyncKey;
        S3EncryptionKeyStateText.IsVisible = hasKey;
        S3ChangeEncryptionKeyButton.IsVisible = hasKey && !_syncKeyEditing;
        S3ChangeEncryptionKeyButton.IsEnabled = CanEditSyncKey;
        S3CancelEncryptionKeyButton.IsVisible = hasKey && _syncKeyEditing;
        S3CancelEncryptionKeyButton.IsEnabled = !_s3SyncBusy && !_s3SettingsSaving;
        S3EncryptionKeyEditHintText.IsVisible = hasKey && (!CanEditSyncKey || _syncKeyEditing);
        SetLocalizedStatusText(S3EncryptionKeyEditHintText, !CanEditSyncKey
            ? () => T("更改密钥前请先关闭同步。")
            : () => T("更改密钥不会修改云端已有数据的密钥；若忘记官方云密钥，请先重置云端数据。"));
    }

    private void S3ChangeEncryptionKeyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanEditSyncKey) return;
        _syncKeyEditing = true;
        ClearSyncKeyDraft();
        S3SettingsFieldChanged();
        S3EncryptionKeyBox.Focus();
    }

    private void S3CancelEncryptionKeyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_s3SyncBusy || _s3SettingsSaving) return;
        _syncKeyEditing = false;
        ClearSyncKeyDraft();
        S3SettingsFieldChanged();
        S3ChangeEncryptionKeyButton.Focus();
    }

    private void ClearSyncKeyDraft()
    {
        var suppressing = _suppressS3SettingsDraftTracking;
        _suppressS3SettingsDraftTracking = true;
        try
        {
            S3EncryptionKeyBox.Text = string.Empty;
            S3EncryptionKeyConfirmBox.Text = string.Empty;
        }
        finally { _suppressS3SettingsDraftTracking = suppressing; }
    }
}
