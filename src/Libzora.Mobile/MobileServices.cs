using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Mobile;

/// <summary>
/// Picks files for import. Desktop shows an open dialog; Android copies the
/// picked document-provider URIs into app-private storage before returning.
/// </summary>
public interface IFileImportSource
{
    Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Releases temporary files created by the picker after import.</summary>
    void ReleaseFiles(IReadOnlyList<string> files) { }
}

/// <summary>Shares a complete file using the platform's system interface.</summary>
public interface IMobileFileShare
{
    Task<bool> ShareAsync(string fileName, byte[] content);

    /// <summary>Shares an existing file; the caller retains it until the task completes.</summary>
    Task<bool> ShareFileAsync(string path);
}

/// <summary>Allows a platform to finish a short save when its app is backgrounded.</summary>
public interface IMobileBackgroundWork
{
    void Run(Func<Task> work);
}

/// <summary>
/// Picks system bar icon colors. Avalonia follows the app theme only, but the
/// reader's paper can be black while the app is light.
/// </summary>
public interface ISystemBarAppearance
{
    void SetIconsForBackground(bool darkBackground);

    /// <summary>
    /// Keeps edge drags inside the app instead of Android's back gesture, so a
    /// selection that starts at the margin is not mistaken for "go back".
    /// The reader turns it on; tab pages keep the system gesture.
    /// </summary>
    void SetEdgeGesturesCaptured(bool captured);
}

/// <summary>Platform adapters a mobile head must supply before Avalonia starts.</summary>
/// <param name="Paths">App-private data root. Android passes its files directory.</param>
/// <param name="SecretProtector">OS-bound encryption for API keys and SMTP passwords.</param>
/// <param name="MetadataService">Reads EPUB/PDF metadata during import.</param>
/// <param name="FormatConverter">
/// Formats the platform cannot convert (for example AZW3 without Calibre) use
/// <see cref="Libzora.ApplicationServices.UnavailableBookFormatConverter"/>.
/// </param>
/// <param name="ImportSource">Document picker adapter.</param>
/// <param name="SystemBars">Absent on hosts without system bars.</param>
/// <param name="CreateTtsEngine">Speech for reading aloud; absent where none exists.</param>
/// <param name="CreateTtsPlayer">Audio output paired with <paramref name="CreateTtsEngine"/>.</param>
/// <param name="TabBar">
/// Native tab bar for hosts that can draw a better one than Avalonia (iOS 26
/// Liquid Glass). The shell keeps its own bar as an invisible layout spacer.
/// </param>
public sealed record MobileServices(
    AppPaths Paths,
    ISecretProtector SecretProtector,
    IMetadataService MetadataService,
    IBookFormatConverter FormatConverter,
    IFileImportSource ImportSource,
    ISystemBarAppearance? SystemBars = null,
    Func<ITtsEngine>? CreateTtsEngine = null,
    Func<ITtsAudioPlayer>? CreateTtsPlayer = null,
    IMobileTabBar? TabBar = null,
    IMobileBackgroundWork? BackgroundWork = null,
    IMobileFileShare? FileShare = null,
    Func<IReadOnlyList<string>>? PreferredLanguages = null,
    SyncProviderRegistry? SyncProviders = null,
    Func<bool>? IsSystemLowPowerMode = null,
    string? TtsCacheDirectory = null,
    FishAudioSettingsStore? FishAudioSettings = null,
    bool RequireSyncBuyout = false)
{
    /// The platform presents its own shelf and consent screen, not Avalonia's tab hierarchy.
    public Func<TtsSettings, TtsSettings>? ResolveNativeTtsSettings { get; init; }
    public bool UsesNativeRoot { get; init; }
    public ILocalFileChangeStampSource? LocalFileChangeStamps { get; init; }
    // Supplied by the signed host build, never loaded from portable settings.
    public string? OfficialCloudCacheRoot { get; init; }
    public IOfficialCloudBackgroundUploader? OfficialCloudBackgroundUploader { get; init; }
    public bool UseOfficialCloudSandbox { get; init; }
    public MobileNetworkAccess? NetworkAccess { get; init; }
    public CancellationToken NetworkPermit => UsesNativeRoot
        ? NetworkAccess?.Permit ?? new CancellationToken(true)
        : CancellationToken.None;
}

/// <summary>A device preference, never a synced account or library property.
/// Revocation cancels the old generation, including work waiting for a slot.</summary>
public sealed class MobileNetworkAccess(bool allowed)
{
    private CancellationTokenSource? _active = allowed ? new() : null;
    public CancellationToken Permit => Volatile.Read(ref _active)?.Token ?? new CancellationToken(true);

    // Called by the serialized native UI bridge, never by backup restoration.
    public void SetAllowed(bool value)
    {
        if (value == (_active is not null)) return;
        var old = Interlocked.Exchange(ref _active, value ? new CancellationTokenSource() : null);
        old?.Cancel();
    }
}

/// <summary>Fallback for hosts without a document picker (designer, preview).</summary>
public sealed class NoFileImportSource : IFileImportSource
{
    public Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}
