using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class AppleCredentialStoreJsonContext : JsonSerializerContext;

/// <summary>
/// Device-only protected storage for Apple user identifiers (macOS revocation checks).
/// Isolated by region, normalized endpoint and account ID; never synced or backed up.
/// </summary>
public sealed class AppleCredentialIdentifierStore(AppPaths paths, ISecretProtector protector)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string StorePath => Path.Combine(paths.Data, "apple-credentials.json");

    public async Task RememberAsync(AccountChangeScope scope, string userIdentifier, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(userIdentifier)) return;
        var key = ScopeKey(scope);
        await _gate.WaitAsync(token);
        try
        {
            var entries = await ReadEntriesAsync(token);
            var clear = System.Text.Encoding.UTF8.GetBytes(userIdentifier.Trim());
            try { entries[key] = Convert.ToBase64String(protector.Protect(clear)); }
            finally { CryptographicOperations.ZeroMemory(clear); }
            await WriteEntriesAsync(entries, token);
        }
        finally { _gate.Release(); }
    }

    public async Task<string?> TryReadAsync(AccountChangeScope scope, CancellationToken token = default)
    {
        var key = ScopeKey(scope);
        await _gate.WaitAsync(token);
        try
        {
            var entries = await ReadEntriesAsync(token);
            if (!entries.TryGetValue(key, out var encoded) || string.IsNullOrWhiteSpace(encoded))
                return null;
            byte[]? clear = null;
            try
            {
                clear = protector.Unprotect(Convert.FromBase64String(encoded));
                var value = System.Text.Encoding.UTF8.GetString(clear).Trim();
                return value.Length > 0 ? value : null;
            }
            catch (Exception error) when (error is CryptographicException or FormatException)
            {
                return null;
            }
            finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
        }
        finally { _gate.Release(); }
    }

    public async Task ForgetAsync(AccountChangeScope scope, CancellationToken token = default)
    {
        var key = ScopeKey(scope);
        await _gate.WaitAsync(token);
        try
        {
            var entries = await ReadEntriesAsync(token);
            if (!entries.Remove(key)) return;
            await WriteEntriesAsync(entries, token);
        }
        finally { _gate.Release(); }
    }

    private static string ScopeKey(AccountChangeScope scope)
    {
        var normalized = AccountValidation.ServerUri(scope.ServerUrl).AbsoluteUri.TrimEnd('/');
        return $"{(int)scope.Region}:{normalized}:{scope.AccountId:D}";
    }

    private async Task<Dictionary<string, string>> ReadEntriesAsync(CancellationToken token)
    {
        if (!File.Exists(StorePath)) return new(StringComparer.Ordinal);
        try
        {
            await using var input = new FileStream(StorePath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, true);
            return await JsonSerializer.DeserializeAsync(input, AppleCredentialStoreJsonContext.Default.DictionaryStringString, token)
                ?? new(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private async Task WriteEntriesAsync(Dictionary<string, string> entries, CancellationToken token)
    {
        paths.EnsureDirectories();
        using var lease = await SettingsWriteLock.AcquireAsync(paths, token);
        var temporary = StorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await JsonSerializer.SerializeAsync(output, entries, AppleCredentialStoreJsonContext.Default.DictionaryStringString, token);
            SettingsFile.Publish(temporary, StorePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
