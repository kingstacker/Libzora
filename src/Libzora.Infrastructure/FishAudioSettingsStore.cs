using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Desktop Fish Audio preferences; the API key uses the platform secret protector.</summary>
public sealed class FishAudioSettingsStore(AppPaths paths, ISecretProtector protector)
{
    private string SettingsPath => Path.Combine(paths.Data, "fish-audio-settings.json");

    public async Task<(bool Selected, string Voice, string ApiKey, IReadOnlyList<TtsVoiceInfo> CustomVoices, string Model)> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(SettingsPath)) return (false, string.Empty, string.Empty, [], FishAudioModelCatalog.DefaultModel);
        Persisted? value;
        try
        {
            await using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, true);
            value = await JsonSerializer.DeserializeAsync<Persisted>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or System.ComponentModel.Win32Exception)
        {
            return (false, string.Empty, string.Empty, [], FishAudioModelCatalog.DefaultModel);
        }
        if (value is null) return (false, string.Empty, string.Empty, [], FishAudioModelCatalog.DefaultModel);

        var key = await UnprotectApiKeyAsync(value.ProtectedApiKey, cancellationToken).ConfigureAwait(false);
        return (value.Selected, value.Voice ?? string.Empty, key, value.CustomVoices ?? [], FishAudioModelCatalog.Normalize(value.Model));
    }

    private async Task<string> UnprotectApiKeyAsync(string? protectedApiKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(protectedApiKey)) return string.Empty;
        try
        {
            return await Task.Run(() => Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(protectedApiKey))), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FormatException
            or CryptographicException
            or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    public async Task SaveAsync(bool selected, string voice, string apiKey, IReadOnlyList<TtsVoiceInfo>? customVoices = null, CancellationToken cancellationToken = default)
        => await SaveAsync(selected, voice, apiKey, FishAudioModelCatalog.DefaultModel, customVoices, cancellationToken).ConfigureAwait(false);

    public async Task SaveAsync(bool selected, string voice, string apiKey, string model,
        IReadOnlyList<TtsVoiceInfo>? customVoices = null, CancellationToken cancellationToken = default)
    {
        var protectedKey = string.IsNullOrWhiteSpace(apiKey) ? string.Empty :
            await Task.Run(() => Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(apiKey.Trim()))), cancellationToken).ConfigureAwait(false);
        using var lease = await SettingsWriteLock.AcquireAsync(paths, cancellationToken).ConfigureAwait(false);
        paths.EnsureDirectories();
        var value = new Persisted
        {
            Selected = selected,
            Model = FishAudioModelCatalog.Normalize(model),
            Voice = voice,
            CustomVoices = customVoices?.ToList() ?? [],
            ProtectedApiKey = protectedKey
        };
        var temporary = SettingsPath + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                await JsonSerializer.SerializeAsync(stream, value, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            SettingsFile.Publish(temporary, SettingsPath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class Persisted
    {
        public bool Selected { get; set; }
        public string? Model { get; set; }
        public string? Voice { get; set; }
        public List<TtsVoiceInfo>? CustomVoices { get; set; }
        public string? ProtectedApiKey { get; set; }
    }
}
