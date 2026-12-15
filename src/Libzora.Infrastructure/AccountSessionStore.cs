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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UsesDefaultServerUrl { get; init; }
}

/// <summary>
/// Authenticated session envelope: binds region and normalized server endpoint
/// inside the protected payload so a modified outer config cannot redirect a bearer token.
/// </summary>
internal sealed class ProtectedAccountSessionEnvelope
{
    public const int CurrentVersion = 2;
    public int Version { get; init; }
    public AccountRegion Region { get; init; }
    public string ServerUrl { get; init; } = "";
    public AccountSessionResponse? Session { get; init; }
}

internal sealed class RegionalAccountConnection(
    string serverUrl,
    AccountSessionResponse? session,
    bool? usesDefaultServerUrl = null,
    string? protectedSession = null)
{
    public string ServerUrl { get; } = serverUrl;
    public AccountSessionResponse? Session { get; } = session;
    public bool? UsesDefaultServerUrl { get; } = usesDefaultServerUrl;
    /// <summary>Existing ciphertext preserved across saves so clearing one region never re-protects another.</summary>
    public string? ProtectedSession { get; } = protectedSession;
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

    private string Marker(AccountRegion region) => SettingsPath + "." + AccountRegions.Slug(region) + ".cleared";

    internal void MarkCleared(AccountRegion region)
    {
        try { using var marker = File.Create(Marker(region)); marker.Flush(true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public async Task<(AccountRegion ActiveRegion, Dictionary<AccountRegion, RegionalAccountConnection> Connections)> LoadAsync(CancellationToken token)
    {
        var selectedRegion = AccountRegionPaths.ReadActiveRegion(paths, production, appleSandbox, fullBeta);
        if (!File.Exists(SettingsPath)) return (selectedRegion, []);
        PersistedAccountSettings? settings;
        try
        {
            await using var input = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, true);
            settings = await JsonSerializer.DeserializeAsync(input, AccountStorageJsonContext.Default.PersistedAccountSettings, token);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return (selectedRegion, []);
        }
        if (settings is null) return (selectedRegion, []);
        var connections = new Dictionary<AccountRegion, RegionalAccountConnection>();
        foreach (var item in settings.Connections ?? [])
        {
            if (item is null || !Enum.IsDefined(item.Region)) continue;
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
            string? preservedCiphertext = null;
            byte[]? clear = null;
            try
            {
                if (!File.Exists(Marker(item.Region)) && !string.IsNullOrEmpty(item.ProtectedSession))
                {
                    clear = protector.Unprotect(Convert.FromBase64String(item.ProtectedSession));
                    var envelope = JsonSerializer.Deserialize(clear, AccountStorageJsonContext.Default.ProtectedAccountSessionEnvelope);
                    if (envelope is { Version: ProtectedAccountSessionEnvelope.CurrentVersion, Session: { } inner }
                        && envelope.Region == item.Region
                        && inner.Region == item.Region
                        && !string.IsNullOrWhiteSpace(envelope.ServerUrl))
                    {
                        var protectedServer = AccountValidation.ServerUri(envelope.ServerUrl).AbsoluteUri.TrimEnd('/');
                        if (string.Equals(protectedServer, server, StringComparison.Ordinal))
                        {
                            session = inner;
                            preservedCiphertext = item.ProtectedSession;
                        }
                    }
                    // Legacy unprotected-endpoint records (without Version=2 and matching protected ServerUrl)
                    // cannot prove endpoint ownership and require fresh authentication.
                }
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException or ArgumentException)
            {
                session = null;
                preservedCiphertext = null;
            }
            finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
            connections[item.Region] = new(server, session, item.UsesDefaultServerUrl, preservedCiphertext);
        }
        return (settings.ActiveRegion is { } activeRegion && Enum.IsDefined(activeRegion)
            ? activeRegion : selectedRegion, connections);
    }

    public async Task<Dictionary<AccountRegion, RegionalAccountConnection>> SaveAsync(
        AccountRegion activeRegion,
        IReadOnlyDictionary<AccountRegion, RegionalAccountConnection> connections,
        CancellationToken token)
    {
        paths.EnsureDirectories();
        using var lease = await SettingsWriteLock.AcquireAsync(paths, token);
        var values = new List<PersistedRegionalAccount?>();
        var saved = new Dictionary<AccountRegion, RegionalAccountConnection>(connections.Count);
        foreach (var (region, connection) in connections)
        {
            var encrypted = "";
            if (connection.Session is { } session)
            {
                if (!string.IsNullOrEmpty(connection.ProtectedSession))
                {
                    encrypted = connection.ProtectedSession;
                }
                else
                {
                    var envelope = new ProtectedAccountSessionEnvelope
                    {
                        Version = ProtectedAccountSessionEnvelope.CurrentVersion,
                        Region = region,
                        ServerUrl = connection.ServerUrl,
                        Session = session
                    };
                    var clear = JsonSerializer.SerializeToUtf8Bytes(envelope, AccountStorageJsonContext.Default.ProtectedAccountSessionEnvelope);
                    try { encrypted = Convert.ToBase64String(protector.Protect(clear)); }
                    finally { CryptographicOperations.ZeroMemory(clear); }
                }
            }
            saved[region] = new(connection.ServerUrl, connection.Session, connection.UsesDefaultServerUrl,
                string.IsNullOrEmpty(encrypted) ? null : encrypted);
            values.Add(new()
            {
                Region = region,
                ServerUrl = connection.ServerUrl,
                ProtectedSession = encrypted,
                UsesDefaultServerUrl = connection.UsesDefaultServerUrl
            });
        }
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var settings = new PersistedAccountSettings { ActiveRegion = activeRegion, Connections = values };
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await JsonSerializer.SerializeAsync(output, settings, AccountStorageJsonContext.Default.PersistedAccountSettings, token);
            SettingsFile.Publish(temporary, SettingsPath);
            File.Delete(Marker(activeRegion));
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return saved;
    }
}
