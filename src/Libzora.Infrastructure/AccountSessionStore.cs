using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed class PersistedAccountSettings
{
    // Missing selection is distinct from an explicitly saved China (0).
    public AccountRegion? ActiveRegion { get; init; }
    public List<PersistedRegionalAccount?> Connections { get; init; } = [];
}

internal sealed class PersistedRegionalAccount
{
    public AccountRegion Region { get; init; }
    public string ServerUrl { get; init; } = "";
    public string ProtectedSession { get; init; } = "";
    public string? Revision { get; init; }
    public string? AuthenticationRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UsesDefaultServerUrl { get; init; }
}

/// <summary>Authenticated device-local binding of a session to its region, endpoint and revision.</summary>
internal sealed class ProtectedAccountSessionEnvelope
{
    public const int CurrentVersion = 2;
    public int Version { get; init; }
    public AccountRegion Region { get; init; }
    public string ServerUrl { get; init; } = "";
    public string? Revision { get; init; }
    public string? AuthenticationRevision { get; init; }
    public AccountSessionResponse? Session { get; init; }
}

internal sealed class RegionalAccountConnection(
    string serverUrl,
    AccountSessionResponse? session,
    bool? usesDefaultServerUrl = null,
    string? protectedSession = null,
    string? revision = null,
    string? authenticationRevision = null,
    bool secretUnavailable = false)
{
    public string ServerUrl { get; } = serverUrl;
    public AccountSessionResponse? Session { get; } = session;
    public bool? UsesDefaultServerUrl { get; } = usesDefaultServerUrl;
    /// <summary>Existing ciphertext preserved across saves so clearing one region never re-protects another.</summary>
    public string? ProtectedSession { get; } = protectedSession;
    public string? Revision { get; } = revision;
    public string? AuthenticationRevision { get; } = authenticationRevision;
    public bool SecretUnavailable { get; } = secretUnavailable;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PersistedAccountSettings))]
[JsonSerializable(typeof(ProtectedAccountSessionEnvelope))]
internal partial class AccountStorageJsonContext : JsonSerializerContext;

/// <summary>Account sessions stay on this device and are never part of sync or backups.</summary>
internal sealed class AccountSessionStore(AppPaths paths, ISecretProtector protector, bool production = false,
    Func<AccountRegion, Uri, bool>? permitsEndpoint = null, bool appleSandbox = false, bool fullBeta = false)
{
    public string SettingsPath => Path.Combine(paths.Data,
        production ? AccountRegionPaths.ProductionSessionFile
            : fullBeta ? AccountRegionPaths.FullBetaSessionFile
            : appleSandbox ? AccountRegionPaths.AppleSandboxSessionFile : AccountRegionPaths.LegacySessionFile);

    // Even when storage is unavailable, other instances in this process must not revive a cleared token.
    private static readonly ConcurrentDictionary<string, string> ClearedInProcess =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private string Marker(AccountRegion region) => Path.GetFullPath(SettingsPath) + "." + AccountRegions.Slug(region) + ".cleared";

    internal void MarkCleared(AccountRegion region, string? revision = null)
    {
        var path = Marker(region);
        var value = revision ?? "";
        ClearedInProcess[path] = value;
        var acknowledged = path + ".reauthenticated";
        if (File.Exists(acknowledged) && new FileInfo(acknowledged).Length <= 128
            && File.ReadAllText(acknowledged) == value) File.Delete(acknowledged);
        WriteMarker(path, value); // Failure must be reported unless the session tombstone succeeds.
    }

    private static void WriteMarker(string path, string value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var marker = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                marker.Write(System.Text.Encoding.UTF8.GetBytes(value));
                marker.Flush(true);
            }
            SettingsFile.Publish(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string FallbackMarker(AccountRegion region, string? revision) => Marker(region) + ".revoked-"
        + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(revision ?? "")));

    private bool IsCleared(AccountRegion region, string? revision)
    {
        var path = Marker(region);
        // An unversioned revocation matches only an unversioned authentication,
        // never a new authenticated epoch created by an explicit login.
        if (ClearedInProcess.TryGetValue(path, out var cleared) && cleared == (revision ?? ""))
            return true;
        var fallback = FallbackMarker(region, revision);
        if (File.Exists(fallback) || Directory.Exists(fallback)) return true;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
            {
                // Preserve an obstructing directory. Only a subsequently persisted
                // authentication with this exact protected epoch can supersede it.
                var acknowledged = path + ".reauthenticated";
                if (revision is not null && File.Exists(acknowledged) && new FileInfo(acknowledged).Length <= 128)
                    return File.ReadAllText(acknowledged) != revision;
                return true;
            }
            using var marker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (marker.Length > 128) return true;
            using var reader = new StreamReader(marker);
            var stored = reader.ReadToEnd();
            return stored == (revision ?? "");
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public async Task<(AccountRegion ActiveRegion, Dictionary<AccountRegion, RegionalAccountConnection> Connections)> LoadAsync(CancellationToken token)
    {
        // If selection itself is unreadable, never try another region's credentials or repair the source file.
        var selectedRegion = AccountRegion.International;
        try
        {
            selectedRegion = AccountRegionPaths.ReadActiveRegion(paths, production, appleSandbox, fullBeta);
            var settings = await ReadSettingsAsync(token);
            if (settings is null) return (selectedRegion, []);
            return (settings.ActiveRegion is { } active && Enum.IsDefined(active) ? active : selectedRegion,
                ReadConnections(settings));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return (selectedRegion, []);
        }
    }

    private async Task<PersistedAccountSettings?> ReadSettingsAsync(CancellationToken token)
    {
        try
        {
            await using var input = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, true);
            return await JsonSerializer.DeserializeAsync(input, AccountStorageJsonContext.Default.PersistedAccountSettings, token);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal async Task<RegionalAccountConnection?> RetryLockedSessionAsync(AccountRegion region,
        RegionalAccountConnection pending, CancellationToken token)
    {
        // Re-read the current record and its revocation markers, never cached ciphertext.
        // A different selection or authentication cannot finish this cold-start read.
        try
        {
            var settings = await ReadSettingsAsync(token);
            if (settings is null || settings.ActiveRegion is { } selected && selected != region) return null;
            var latest = ReadConnections(settings, region).GetValueOrDefault(region);
            if (latest is null || latest.ServerUrl != pending.ServerUrl
                || latest.AuthenticationRevision != pending.AuthenticationRevision
                || pending.AuthenticationRevision is null && latest.Revision != pending.Revision) return null;
            return latest;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return pending; // An inaccessible file is still inconclusive.
        }
        catch (JsonException) { return null; }
    }

    private Dictionary<AccountRegion, RegionalAccountConnection> ReadConnections(PersistedAccountSettings settings,
        AccountRegion? onlyRegion = null)
    {
        var connections = new Dictionary<AccountRegion, RegionalAccountConnection>();
        foreach (var item in settings.Connections ?? [])
        {
            if (item is null || !Enum.IsDefined(item.Region) || onlyRegion is { } region && item.Region != region) continue;
            string server;
            try
            {
                var uri = AccountValidation.ServerUri(item.ServerUrl);
                if (permitsEndpoint is not null && !permitsEndpoint(item.Region, uri))
                    continue; // Never even unwrap a session from the wrong environment.
                server = uri.AbsoluteUri.TrimEnd('/');
            }
            catch (ArgumentException) { continue; }
            AccountSessionResponse? session = null;
            var secretUnavailable = false;
            string? preservedCiphertext = null;
            byte[]? clear = null;
            try
            {
                if (!IsCleared(item.Region, item.AuthenticationRevision ?? item.Revision) && !string.IsNullOrEmpty(item.ProtectedSession))
                {
                    clear = protector.Unprotect(Convert.FromBase64String(item.ProtectedSession));
                    var envelope = JsonSerializer.Deserialize(clear, AccountStorageJsonContext.Default.ProtectedAccountSessionEnvelope);
                    if (envelope is { Version: ProtectedAccountSessionEnvelope.CurrentVersion, Session: { } inner }
                        && envelope.Region == item.Region && inner.Region == item.Region
                        && envelope.Revision == item.Revision && envelope.AuthenticationRevision == item.AuthenticationRevision
                        && !string.IsNullOrWhiteSpace(envelope.ServerUrl))
                    {
                        var protectedServer = AccountValidation.ServerUri(envelope.ServerUrl).AbsoluteUri.TrimEnd('/');
                        if (string.Equals(protectedServer, server, StringComparison.Ordinal))
                        {
                            session = inner;
                            preservedCiphertext = item.ProtectedSession;
                        }
                    }
                    // Legacy unprotected-endpoint records cannot prove endpoint ownership.
                }
            }
            catch (SecretStoreUnavailableException)
            {
                secretUnavailable = true;
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException or ArgumentException)
            {
                session = null;
                preservedCiphertext = null;
            }
            finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
            connections[item.Region] = new(server, session, item.UsesDefaultServerUrl, preservedCiphertext, item.Revision,
                item.AuthenticationRevision, secretUnavailable);
        }
        return connections;
    }

    public async Task<Dictionary<AccountRegion, RegionalAccountConnection>> SaveAsync(
        AccountRegion activeRegion,
        IReadOnlyDictionary<AccountRegion, RegionalAccountConnection> connections,
        CancellationToken token,
        bool newAuthentication = true,
        bool updateConnection = true,
        RegionalAccountConnection? expectedConnection = null,
        bool selectRegion = false)
    {
        var clearing = updateConnection && connections.TryGetValue(activeRegion, out var requested) && requested.Session is null;
        var priorRevision = expectedConnection?.AuthenticationRevision ?? connections.GetValueOrDefault(activeRegion)?.AuthenticationRevision
            ?? expectedConnection?.Revision ?? connections.GetValueOrDefault(activeRegion)?.Revision;
        if (clearing) ClearedInProcess[Marker(activeRegion)] = priorRevision ?? "";
        try
        {
            return await SaveLockedAsync(activeRegion, connections, token, newAuthentication, updateConnection, expectedConnection, selectRegion);
        }
        catch (Exception error) when (clearing && error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Directory preparation and OS-lease failure must still revoke the exact
            // prior authentication across restarts. A separate scoped marker cannot
            // overwrite a newer login's marker/acknowledgement without the writer lock.
            try { WriteMarker(FallbackMarker(activeRegion, priorRevision), priorRevision ?? ""); }
            catch (Exception markerError) when (markerError is IOException or UnauthorizedAccessException)
            { throw new IOException("Could not persist the session revocation.", new AggregateException(markerError, error)); }
            throw;
        }
    }

    private async Task<Dictionary<AccountRegion, RegionalAccountConnection>> SaveLockedAsync(AccountRegion activeRegion,
        IReadOnlyDictionary<AccountRegion, RegionalAccountConnection> connections, CancellationToken token,
        bool newAuthentication, bool updateConnection, RegionalAccountConnection? expectedConnection, bool selectRegion)
    {
        paths.EnsureDirectories();
        using var lease = await SettingsWriteLock.AcquireAsync(paths, token);
        using var processLease = await AcquireProcessLockAsync(token);
        // Read the current disk snapshot under the writer lock. Never write cached, unrelated regions.
        // Unlike LoadAsync, unreadable input must abort a write rather than replacing it with empty settings.
        PersistedAccountSettings settings;
        try { settings = await ReadSettingsAsync(token) ?? new PersistedAccountSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (updateConnection && connections.TryGetValue(activeRegion, out var clearRequest) && clearRequest.Session is null)
            {
                try { MarkCleared(activeRegion, expectedConnection?.AuthenticationRevision ?? clearRequest.AuthenticationRevision
                        ?? expectedConnection?.Revision ?? clearRequest.Revision); }
                catch (Exception markerError) when (markerError is IOException or UnauthorizedAccessException)
                { throw new IOException("Could not persist the session revocation.", new AggregateException(markerError, error)); }
            }
            throw;
        }
        var selected = selectRegion || settings.ActiveRegion is not { } active || !Enum.IsDefined(active)
            ? activeRegion : active;
        var saved = ReadConnections(settings);
        var values = new Dictionary<AccountRegion, PersistedRegionalAccount>();
        foreach (var item in settings.Connections ?? [])
            if (item is not null && Enum.IsDefined(item.Region)) values[item.Region] = item;

        if (connections.TryGetValue(activeRegion, out var requested))
        {
            var latest = saved.GetValueOrDefault(activeRegion);
            // A cached ciphertext is never a fresh authentication, even for direct store callers.
            var authenticating = newAuthentication && requested.Session is not null && requested.ProtectedSession is null;
            if (latest is { SecretUnavailable: true } && !authenticating && (!updateConnection || requested.Session is not null))
                throw new SecretStoreUnavailableException("The device keystore is temporarily unavailable.");
            var sameRevision = latest?.Revision == requested.Revision && latest?.ServerUrl == requested.ServerUrl;
            var samePriorToken = latest?.Session is { } current && expectedConnection?.Session is { } expected
                && current.Token == expected.Token && current.User.Id == expected.User.Id
                && latest.ServerUrl == expectedConnection.ServerUrl
                && latest.AuthenticationRevision == expectedConnection.AuthenticationRevision;
            // Ordinary profile replies require the content revision. A real token
            // rotation may follow a same-token refresh, but never a newer login.
            var rotating = requested.Session is { } next && expectedConnection?.Session is { } prior
                && next.Token != prior.Token && samePriorToken;
            var sameAuthentication = latest?.AuthenticationRevision is { } authentication
                && authentication == requested.AuthenticationRevision && latest.ServerUrl == requested.ServerUrl;
            var clearing = requested.Session is null && (latest is null || sameRevision || samePriorToken || sameAuthentication);
            var canUpdate = updateConnection && (clearing || authenticating || rotating
                || latest?.Session is not null && sameRevision);
            Exception? markerFailure = null;
            if (canUpdate && clearing)
            {
                try { MarkCleared(activeRegion, latest?.AuthenticationRevision ?? requested.AuthenticationRevision ?? latest?.Revision ?? requested.Revision); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { markerFailure = error; }
            }
            if (canUpdate || latest is null && requested.Session is null)
            {
                var revision = Guid.NewGuid().ToString("N");
                var authenticationRevision = authenticating || rotating || clearing ? revision : latest?.AuthenticationRevision;
                var encrypted = "";
                if (requested.Session is { } session)
                {
                    var envelope = new ProtectedAccountSessionEnvelope
                    {
                        Version = ProtectedAccountSessionEnvelope.CurrentVersion,
                        Region = activeRegion, ServerUrl = requested.ServerUrl, Session = session, Revision = revision,
                        AuthenticationRevision = authenticationRevision
                    };
                    var clear = JsonSerializer.SerializeToUtf8Bytes(envelope, AccountStorageJsonContext.Default.ProtectedAccountSessionEnvelope);
                    try { encrypted = Convert.ToBase64String(protector.Protect(clear)); }
                    finally { CryptographicOperations.ZeroMemory(clear); }
                }
                saved[activeRegion] = new(requested.ServerUrl, requested.Session, requested.UsesDefaultServerUrl,
                    string.IsNullOrEmpty(encrypted) ? null : encrypted, revision, authenticationRevision);
                values[activeRegion] = new()
                {
                    Region = activeRegion, ServerUrl = requested.ServerUrl, ProtectedSession = encrypted,
                    UsesDefaultServerUrl = requested.UsesDefaultServerUrl, Revision = revision,
                    AuthenticationRevision = authenticationRevision
                };
            }
            else if (latest is null)
            {
                // A stale selection can keep its regional endpoint, never its old credential.
                saved[activeRegion] = new(requested.ServerUrl, null, requested.UsesDefaultServerUrl);
                values[activeRegion] = new()
                {
                    Region = activeRegion, ServerUrl = requested.ServerUrl, UsesDefaultServerUrl = requested.UsesDefaultServerUrl
                };
            }

            try { await PublishAsync(new() { ActiveRegion = selected, Connections = values.Values.Cast<PersistedRegionalAccount?>().ToList() }, token); }
            catch (Exception error) when (markerFailure is not null && error is IOException or UnauthorizedAccessException)
            { throw new IOException("Could not persist the session revocation.", new AggregateException(markerFailure, error)); }
            if (authenticating && canUpdate)
            {
                // Only an explicit, successfully persisted authentication can remove a revocation marker.
                var marker = Marker(activeRegion);
                if (Directory.Exists(marker))
                {
                    var acknowledged = marker + ".reauthenticated";
                    var temporary = acknowledged + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllTextAsync(temporary, saved[activeRegion].AuthenticationRevision!, token);
                        SettingsFile.Publish(temporary, acknowledged);
                    }
                    finally { File.Delete(temporary); }
                }
                else { File.Delete(marker); File.Delete(marker + ".reauthenticated"); }
                ClearedInProcess.TryRemove(marker, out _);
            }
        }
        else
            await PublishAsync(new() { ActiveRegion = selected, Connections = values.Values.Cast<PersistedRegionalAccount?>().ToList() }, token);
        return saved;
    }

    private async Task<FileStream> AcquireProcessLockAsync(CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var lockPath = SettingsPath + ".lock";
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
            catch (IOException) when (started.Elapsed < TimeSpan.FromSeconds(15))
            { await Task.Delay(40, token); }
        }
    }

    private async Task PublishAsync(PersistedAccountSettings settings, CancellationToken token)
    {
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await JsonSerializer.SerializeAsync(output, settings, AccountStorageJsonContext.Default.PersistedAccountSettings, token);
            SettingsFile.Publish(temporary, SettingsPath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
