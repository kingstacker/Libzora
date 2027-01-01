using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

// Old readers preserve unknown metadata, even when they subsequently edit the
// value. Tie a stamp to its value so those edits fall back to the v6 file time.
internal sealed record S3AppSettingStamp(string Version, string Digest)
{
    [JsonIgnore]
    public bool IsValid =>
        S3SyncVersion.TryParse(Version, out var physical, out var counter, out var device)
        && physical < DateTimeOffset.MaxValue.UtcTicks && device.Length <= 256
        && Version == S3SyncVersion.Create(physical, counter, device) && Digest is { Length: 64 };

    public bool WinsOver(S3AppSettingStamp current)
    {
        var order = string.CompareOrdinal(Version, current.Version);
        return order != 0 ? order > 0 : string.CompareOrdinal(Digest, current.Digest) > 0;
    }

    public static S3AppSettingStamp Next(string device, DateTimeOffset time, string digest, S3AppSettingStamp? previous)
    {
        var ticks = time.UtcTicks;
        long next = 0;
        if (previous is { IsValid: true }
            && S3SyncVersion.TryParse(previous.Version, out var floor, out var counter, out _)
            && floor >= ticks)
        {
            ticks = floor;
            next = counter + 1;
            if (next > 9_999_999_999) { ticks++; next = 0; }
        }
        return new(S3SyncVersion.Create(ticks, next, device), digest);
    }
}

public sealed partial class S3SyncService
{
    // Only complete, portable values are eligible. Backup policy and reading
    // layout each travel as one unit; local-only fields are never copied.
    private sealed record PreferenceGroup(
        string Name,
        Func<S3SyncAppSettings, object?> Read,
        Func<AppSettings, S3SyncAppSettings, AppSettings> Apply)
    {
        public string? Digest(S3SyncAppSettings? app) =>
            app is not null && Read(app) is { } value
                ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions)))
                : null;
    }

    private static readonly PreferenceGroup[] PreferenceGroups =
    [
        new("UiLanguage", a => string.IsNullOrWhiteSpace(a.UiLanguage) ? null : a.UiLanguage,
            (s, a) => s with { UiLanguage = a.UiLanguage! }),
        new("PreferredOpenFormat", a => string.IsNullOrWhiteSpace(a.PreferredOpenFormat) ? null : a.PreferredOpenFormat,
            (s, a) => s with { PreferredOpenFormat = a.PreferredOpenFormat! }),
        new("AutoBackup", a => a.AutoBackupEnabled.HasValue && a.AutoBackupRetention.HasValue
            ? new { a.AutoBackupEnabled, a.AutoBackupRetention } : null,
            (s, a) => s with
            {
                AutoBackupEnabled = a.AutoBackupEnabled!.Value,
                AutoBackupRetention = a.AutoBackupRetention!.Value
            }),
        new("AutoGenerateEpubAndAzw3OnImport", a => a.AutoGenerateEpubAndAzw3OnImport,
            (s, a) => s with { AutoGenerateEpubAndAzw3OnImport = a.AutoGenerateEpubAndAzw3OnImport!.Value }),
        new("CollectionsMutuallyExclusive", a => a.CollectionsMutuallyExclusive,
            (s, a) => s with { CollectionsMutuallyExclusive = a.CollectionsMutuallyExclusive!.Value }),
        new("AiEnabled", a => a.AiEnabled,
            (s, a) => s with { AiEnabled = a.AiEnabled!.Value }),
        new("AutoUpdateCheckEnabled", a => a.AutoUpdateCheckEnabled,
            (s, a) => s with { AutoUpdateCheckEnabled = a.AutoUpdateCheckEnabled!.Value }),
        new("DevelopmentUpdateCheckEnabled", a => a.DevelopmentUpdateCheckEnabled,
            (s, a) => s with { DevelopmentUpdateCheckEnabled = a.DevelopmentUpdateCheckEnabled!.Value }),
        new("CompareKindleLibraryEnabled", a => a.CompareKindleLibraryEnabled,
            (s, a) => s with { CompareKindleLibraryEnabled = a.CompareKindleLibraryEnabled!.Value }),
        new("GridGalleryDisplay", a => a.GridGalleryDisplay,
            (s, a) => s with { GridGalleryDisplay = a.GridGalleryDisplay!.Value }),
        new("ShowSyncStatusIcon", a => a.ShowSyncStatusIcon,
            (s, a) => s with { ShowSyncStatusIcon = a.ShowSyncStatusIcon!.Value }),
        new("ShowLibraryPresenceIcon", a => a.ShowLibraryPresenceIcon,
            (s, a) => s with { ShowLibraryPresenceIcon = a.ShowLibraryPresenceIcon!.Value }),
        new("ShowUnearnedReadingMedals", a => a.ShowUnearnedReadingMedals,
            (s, a) => s with { ShowUnearnedReadingMedals = a.ShowUnearnedReadingMedals!.Value }),
        new("ReadingMaterialsCollapsedByDefault", a => a.ReadingMaterialsCollapsedByDefault,
            (s, a) => s with { ReadingMaterialsCollapsedByDefault = a.ReadingMaterialsCollapsedByDefault!.Value }),
        new("PinyinContextMenuEnabled", a => a.PinyinContextMenuEnabled,
            (s, a) => s with { PinyinContextMenuEnabled = a.PinyinContextMenuEnabled!.Value }),
        new("PinyinLocalOnly", a => a.PinyinLocalOnly,
            (s, a) => s with { PinyinLocalOnly = a.PinyinLocalOnly!.Value }),
        new("PinyinEngineId", a => string.IsNullOrWhiteSpace(a.PinyinEngineId) ? null : a.PinyinEngineId,
            (s, a) => s with { PinyinEngineId = a.PinyinEngineId! }),
        new("DefaultReaderLayout", a => a.DefaultReaderLayout is { } layout ? layout with { ExtensionData = null } : null,
            (s, a) => s with { DefaultReaderLayout = a.DefaultReaderLayout! }),
    ];

    private static bool AppSyncSettingsEqual(S3SyncAppSettings left, S3SyncAppSettings right) =>
        PreferenceGroups.All(group => group.Name == nameof(S3SyncAppSettings.DefaultReaderLayout)
            ? group.Digest(left) == group.Digest(right) // Ignore host-only layout overrides.
            : Equals(group.Read(left), group.Read(right)));

    private static S3AppSettingStamp ReadStamp(S3SyncSettingsSnapshot settings, string name, string digest, string device)
    {
        if (settings.AppFieldVersions?.GetValueOrDefault(name) is { IsValid: true } stamp
            && stamp.Digest == digest) return stamp;
        return S3AppSettingStamp.Next(device, settings.AppUpdatedAt ?? settings.UpdatedAt, digest, null);
    }

    private static void SetAppTimestamp(S3SyncSettingsSnapshot settings)
    {
        // v6 clients still need the aggregate timestamp for their file-level comparison.
        var ticks = PreferenceGroups.Max(group =>
            S3SyncVersion.PhysicalTicks(settings.AppFieldVersions![group.Name].Version, default));
        settings.UpdatedAt = new DateTimeOffset(ticks, TimeSpan.Zero);
        settings.AppUpdatedAt = settings.UpdatedAt;
    }

    private static void StampLocalSettings(S3SyncSettingsSnapshot current, S3SyncSettingsSnapshot? previous,
        string device, Dictionary<string, S3AppSettingStamp>? pending = null)
    {
        var defaults = previous is null ? ProjectAppSettings(AppSettings.Normalize(null)) : null;
        current.AppFieldVersions = new(StringComparer.Ordinal);
        foreach (var group in PreferenceGroups)
        {
            var digest = group.Digest(current.App)!;
            var prior = pending?.GetValueOrDefault(group.Name);
            if (prior is not { IsValid: true })
                prior = previous is not null && group.Digest(previous.App) is { } lastDigest
                    ? ReadStamp(previous, group.Name, lastDigest, device) : null;
            // An unconfigured device's defaults are not edits. A later explicit
            // change back to a default is versioned like any other local change.
            var time = prior is null && group.Digest(defaults) == digest
                ? DateTimeOffset.MinValue : current.UpdatedAt;
            current.AppFieldVersions[group.Name] = prior?.Digest == digest
                ? prior : S3AppSettingStamp.Next(device, time, digest, prior);
        }
        SetAppTimestamp(current);
    }

    private async Task<(bool Applied, S3SyncSettingsSnapshot Settings)> ApplyRemoteSettingsAsync(
        S3SyncSettingsSnapshot atStart,
        IReadOnlyList<S3SyncSnapshot> remotes,
        S3SyncState state,
        CancellationToken cancellationToken)
    {
        using var lease = await SettingsWriteLock.AcquireAsync(_paths, cancellationToken);
        var currentApp = AppSettings.Normalize(await _appSettingsStore.LoadAsync(cancellationToken));
        var local = new S3SyncSettingsSnapshot
        {
            UpdatedAt = GetSettingsUpdatedAt(_paths.Settings),
            App = ProjectAppSettings(currentApp)
        };
        StampLocalSettings(local, atStart, state.DeviceId);
        var stamps = local.AppFieldVersions!;
        var merged = currentApp;
        foreach (var group in PreferenceGroups)
        {
            var winner = stamps[group.Name];
            var savedDuringTransfer = winner.Digest != atStart.AppFieldVersions![group.Name].Digest;
            S3SyncAppSettings? winningApp = null;
            foreach (var remote in remotes)
            {
                if (remote.Settings is not { } settings || group.Digest(settings.App) is not { } digest)
                    continue;
                var candidate = ReadStamp(settings, group.Name, digest, remote.DeviceId);
                if (!candidate.WinsOver(winner) || S3SyncVersion.PhysicalTicks(candidate.Version, default) == 0)
                    continue;
                winner = candidate;
                winningApp = settings.App;
            }
            if (winningApp is null) continue;
            if (savedDuringTransfer && winner.Digest != stamps[group.Name].Digest)
            {
                // The transfer started before this user edit. Keep it even
                // when the previously unseen peer's wall clock is ahead.
                stamps[group.Name] = S3AppSettingStamp.Next(state.DeviceId, local.UpdatedAt,
                    stamps[group.Name].Digest, winner);
                continue;
            }
            stamps[group.Name] = winner;
            merged = group.Apply(merged, winningApp);
        }

        merged = AppSettings.Normalize(merged);
        var changed = HaveSyncedAppSettingsChanged(currentApp, merged);
        local.App = ProjectAppSettings(merged);
        SetAppTimestamp(local);
        if (changed)
        {
            await _appSettingsStore.SaveUnderLockAsync(merged, cancellationToken, local.UpdatedAt);
            // Do not advance the publication watermark here. If a later upload
            // fails, retain only field provenance so retrying a partial merge
            // cannot restamp the incoming values as newer local edits.
            state.PendingAppVersions = stamps;
            await SaveStateAsync(state, CancellationToken.None);
            RemoteSettingsApplied?.Invoke(this, EventArgs.Empty);
        }
        return (changed, local);
    }
}
