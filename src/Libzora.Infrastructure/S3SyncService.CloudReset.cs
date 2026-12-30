using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class S3SyncService
{
    /// <summary>Explicit owner reset, independent of the old encryption key or sync entitlement.</summary>
    public async Task<OfficialCloudResetResult> ResetOfficialCloudAsync(AccountChangeScope expected,
        OfficialCloudResetRequest request, CancellationToken token = default, IProgress<OfficialCloudResetStage>? progress = null)
    {
        if (_accounts is null || _dataRegion != AccountRegion.International
            || !AvailableProviders.Any(provider => provider.Provider == SyncProvider.OfficialCloud)
            || request.Confirmation != OfficialCloudResetRequest.ConfirmationToken || request.RequestId == Guid.Empty)
            throw new InvalidOperationException(UiText.Get("请完成账号验证并确认重置云端数据。"));
        // Do not queue a destructive action behind a long/automatic transfer.
        // A retry requires the user's confirmation again, never auto-approval.
        if (!await _syncGate.WaitAsync(0, token))
            throw new InvalidOperationException(UiText.Get("同步正在进行，请稍后重试重置。"));
        try
        {
            await RequireCloudResetOwnerAsync(expected, token);
            var current = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
            await RequireCurrentOwnerAsync(current.Settings, token);
            if (current.Settings.ProviderChosenByUser && current.Settings.Provider != SyncProvider.OfficialCloud)
                throw new InvalidOperationException(UiText.Get("请先关闭其他同步方式并选择官方云同步。"));
            var disabled = current.Settings with { Enabled = false };
            // The server might commit even if its reply is lost. Remain disabled
            // on every failure; a normal sync must never restart the old upload.
            if (current.Settings.Provider == SyncProvider.OfficialCloud)
                await _settingsStore.SaveAsync(current.DeviceId, disabled, token);
            progress?.Report(OfficialCloudResetStage.ResettingCloud);
            var result = await _accounts.ResetOfficialCloudDataAsync(expected, request, token);
            progress?.Report(OfficialCloudResetStage.UpdatingDevice);
            await RequireCloudResetOwnerAsync(expected, token);
            await FinishLocalCloudResetAsync(current, expected, result.SyncGeneration, token);
            return result;
        }
        finally { _syncGate.Release(); }
    }

    /// <summary>Explicitly acknowledge another device's reset; never called by automatic sync.</summary>
    public async Task PrepareOfficialCloudAfterResetAsync(AccountChangeScope expected, long generation, CancellationToken token)
    {
        if (_accounts is null || _dataRegion != AccountRegion.International || generation <= 0)
            throw new InvalidOperationException(UiText.Get("请登录原国际区账号后重试。"));
        if (!await _syncGate.WaitAsync(0, token))
            throw new InvalidOperationException(UiText.Get("同步正在进行，请稍后重试重置。"));
        try
        {
            await RequireCloudResetOwnerAsync(expected, token);
            var current = await _settingsStore.LoadAsync(token, initializeIfMissing: false);
            await RequireCurrentOwnerAsync(current.Settings, token);
            if (current.Settings.ProviderChosenByUser && current.Settings.Provider != SyncProvider.OfficialCloud)
                throw new InvalidOperationException(UiText.Get("请先关闭其他同步方式并选择官方云同步。"));
            var info = await _accounts.GetOfficialCloudResetInfoAsync(expected, token);
            if (!info.Supported || info.SyncGeneration != generation || current.Settings.OfficialCloudGeneration >= generation)
                throw new InvalidOperationException(UiText.Get("云端同步状态已变化，请重新检查。"));
            await FinishLocalCloudResetAsync(current, expected, generation, token);
        }
        finally { _syncGate.Release(); }
    }

    private async Task FinishLocalCloudResetAsync(S3SyncStoredSettings current, AccountChangeScope expected, long generation,
        CancellationToken token)
    {
            var disabled = current.Settings with { Enabled = false };
            // Publish the disable before modifying local derived records.
            if (current.Settings.Provider == SyncProvider.OfficialCloud)
                await _settingsStore.SaveAsync(current.DeviceId, disabled, token);
            using var processLease = await AppDataProcessLock.AcquireAsync(_paths, token);
            var oldIdentity = BuildStorageIdentity(OfficialCloudProviderFactory.TransferSettings(disabled with
            {
                Provider = SyncProvider.OfficialCloud, AccountUserId = expected.AccountId, AccountServerUrl = expected.ServerUrl,
                AccountRegion = expected.Region
            }));
            // Clear only this cloud target's derived baseline. Never wipe the
            // local library, reading data, or another account/provider's state.
            await SaveStateAsync(new S3SyncState { DeviceId = NormalizeDeviceId(current.DeviceId), StorageIdentity = oldIdentity }, token);
            var updated = disabled with
            {
                Provider = SyncProvider.OfficialCloud, ProviderChosenByUser = true, AccountRegion = expected.Region,
                AccountServerUrl = expected.ServerUrl, AccountUserId = expected.AccountId,
                OfficialCloudGeneration = generation, EncryptionKey = ""
            };
            await _localBackupStore.SaveAsync(current.DeviceId, new S3SyncSettings { AccountRegion = expected.Region }, token);
            await _settingsStore.SaveCloudResetProfileAsync(current.DeviceId, updated, token);
            ResetEncryptionSession();
            _blobNamingSession = null;
    }

    private async Task RequireCloudResetOwnerAsync(AccountChangeScope expected, CancellationToken token)
    {
        var account = await _accounts!.GetStatusAsync(validateSession: false, cancellationToken: token);
        if (account.RequiresDataRestart || !account.IsLoggedIn || expected.Region != _dataRegion
            || account.Region != expected.Region || account.User?.Id != expected.AccountId
            || account.ServerUrl != expected.ServerUrl || account.SessionGeneration != expected.SessionGeneration)
            throw new SyncAuthExpiredException(UiText.Get("请登录原国际区账号后重试。"));
    }
}
