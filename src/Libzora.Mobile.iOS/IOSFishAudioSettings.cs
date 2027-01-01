using System.Text;
using System.Text.Json;
using Foundation;
using Libzora.Core;
using Libzora.Infrastructure;
using Security;

namespace Libzora.iOSHead;

/// <summary>Only non-secret voice choices enter defaults; the API key stays in device-only Keychain.</summary>
internal static class IOSFishAudioSettings
{
    private const string Prefix = "libzora.speech.fish.";
    public static bool Selected => NSUserDefaults.StandardUserDefaults.BoolForKey(Prefix + "selected");
    public static bool EffectiveSelected => Selected
#if LIBZORA_SWIFT_UI
        && IOSMemberPerks.IsUnlocked
#endif
        ;

    public static TtsSettings EffectiveSettings(TtsSettings settings)
    {
        if (!Selected) return settings;
        settings.Model = EffectiveSelected ? Model : string.Empty;
        settings.Voice = EffectiveSelected ? FishVoice : SystemVoice;
        settings.AudioFormat = EffectiveSelected ? "mp3" : "wav";
        return settings;
    }

    public static void SaveSystemVoice(string voice) =>
        NSUserDefaults.StandardUserDefaults.SetString(voice, Prefix + "systemVoice");

    public static string FishVoice => NSUserDefaults.StandardUserDefaults.StringForKey(Prefix + "voice")
        ?? FishAudioTtsEngine.PresetVoices[0].Id;
    public static string Model => FishAudioModelCatalog.Normalize(
        NSUserDefaults.StandardUserDefaults.StringForKey(Prefix + "model"));
    public static void SaveModel(string model) => NSUserDefaults.StandardUserDefaults.SetString(
        FishAudioModelCatalog.Normalize(model), Prefix + "model");
    public static string SystemVoice => NSUserDefaults.StandardUserDefaults.StringForKey(Prefix + "systemVoice")
        ?? TtsOptions.DefaultVoice;

    public static TtsVoiceInfo[] CustomVoices
    {
        get
        {
            var json = NSUserDefaults.StandardUserDefaults.StringForKey(Prefix + "customVoices");
            if (string.IsNullOrWhiteSpace(json)) return [];
            try
            {
                return JsonSerializer.Deserialize(json, IOSNativeJsonContext.Default.TtsVoiceInfoArray) ?? [];
            }
            catch (JsonException) { return []; }
        }
    }

    public static void SaveCustomVoices(TtsVoiceInfo[] voices) => NSUserDefaults.StandardUserDefaults.SetString(
        JsonSerializer.Serialize(voices, IOSNativeJsonContext.Default.TtsVoiceInfoArray), Prefix + "customVoices");

    public static void ResetFishVoice() => NSUserDefaults.StandardUserDefaults.SetString(
        FishAudioTtsEngine.PresetVoices[0].Id, Prefix + "voice");

    public static void SaveSelection(bool selected, string voice, string? previousSystemVoice = null)
    {
        var defaults = NSUserDefaults.StandardUserDefaults;
        if (previousSystemVoice is not null) defaults.SetString(previousSystemVoice, Prefix + "systemVoice");
        defaults.SetString(voice, Prefix + (selected ? "voice" : "systemVoice"));
        defaults.SetBool(selected, Prefix + "selected");
    }

    private static SecRecord Record() => new(SecKind.GenericPassword)
    {
        Service = NSBundle.MainBundle.BundleIdentifier ?? "com.kingstacker.libzora",
        Account = "fish-audio-api-key-v1",
        Synchronizable = false
    };

    public static string ReadKey()
    {
        using var record = Record();
        using var data = SecKeyChain.QueryAsData(record, false, out var status);
        if (status == SecStatusCode.ItemNotFound) return string.Empty;
        if (status != SecStatusCode.Success || data is null)
            throw new SecretStoreUnavailableException("暂时无法读取 Fish Audio 安全凭据，请解锁设备后重试。");
        return Encoding.UTF8.GetString(data.ToArray());
    }

    // Invalidate open download confirmations without hashing or exposing the key.
    private static int _keyRevision;
    public static int KeyRevision => Volatile.Read(ref _keyRevision);

    public static void SaveKey(string key)
    {
        // An empty password field means keep the saved key, never expose it to Swift.
        if (string.IsNullOrWhiteSpace(key)) return;
        using var query = Record();
        using var data = NSData.FromArray(Encoding.UTF8.GetBytes(key.Trim()));
        using var value = new SecRecord { ValueData = data };
        var status = SecKeyChain.Update(query, value);
        if (status == SecStatusCode.ItemNotFound)
        {
            query.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
            query.ValueData = data;
            status = SecKeyChain.Add(query);
        }
        if (status != SecStatusCode.Success)
            throw new SecretStoreUnavailableException("无法保存 Fish Audio 安全凭据，请解锁设备后重试。");
        Interlocked.Increment(ref _keyRevision);
    }

#if DEBUG
    // Opt-in simulator validation transfers an already-saved local credential
    // through process memory, avoiding plaintext fixtures, CLI arguments and UI logs.
    public static void ImportPreviewCredential()
    {
        if (!NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-fish-audio")) return;
        const string variable = "LIBZORA_TEST_FISH_KEY";
        var key = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, null);
        if (!string.IsNullOrWhiteSpace(key)) SaveKey(key);
    }
#endif

    public static ITtsEngine CreateEngine()
    {
#if DEBUG
        if (IOSTtsBufferDiagnostics.Enabled) return new IOSTtsBufferDiagnostics.Engine();
#endif
        if (!EffectiveSelected) return new IOSTtsEngine(Path.Combine(Path.GetTempPath(), "Libzora", "tts"));
        var key = ReadKey();
        return new FishAudioTtsEngine(() => key, networkEnabled: () => EffectiveSelected);
    }
}
