using System.Security.Cryptography;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>One installation identity, protected by the OS and excluded from portable data.</summary>
internal sealed class DeviceIdentityStore(AppPaths paths, ISecretProtector protector)
{
    private Guid? _identity;
    public async Task<DeviceEnrollmentRequest> GetAsync(CancellationToken token)
    {
        paths.EnsureDirectories();
        if (_identity is null)
        {
            using var lease = await SettingsWriteLock.AcquireAsync(paths, token);
            var path = Path.Combine(paths.Data, "device-identity.bin");
            var persistence = protector as IDeviceIdentityPersistence;
            if (_identity is null && File.Exists(path))
            {
                var existing = await ReadIdentityAsync(path, token);
                TryBackfillPersistence(persistence, existing);
                _identity = existing;
            }
            else if (_identity is null)
            {
                var persisted = persistence?.TryReadDeviceId();
                var identity = persisted is { } known && known != Guid.Empty ? known : Guid.NewGuid();
                if (persistence is not null && (persisted is null || persisted == Guid.Empty))
                    persistence.SaveDeviceId(identity);
                var plain = identity.ToByteArray();
                byte[] encrypted;
                try { encrypted = protector.Protect(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, encrypted, token);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    try
                    {
                        File.Move(temporary, path, overwrite: false);
                        _identity = identity;
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Another process published first. Read its complete protected identity,
                        // never replace it or silently reset an invalid/unreadable winner.
                        var winner = await ReadIdentityAsync(path, token);
                        TryBackfillPersistence(persistence, winner);
                        _identity = winner;
                    }
                }
                finally { File.Delete(temporary); }
            }
        }
        var platform = OperatingSystem.IsIOS() ? "iOS" : OperatingSystem.IsAndroid() ? "Android"
            : OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
        return new()
        {
            DeviceId = _identity.Value,
            DeviceName = FormatDefaultDeviceName(platform, _identity.Value, Environment.OSVersion.Version),
            Platform = platform
        };
    }

    internal static string FormatDefaultDeviceName(string platform, Guid id, Version? osVersion)
    {
        var tag = id.ToString("N")[..4];
        var label = platform switch
        {
            "macOS" when osVersion is { Major: > 0 } => $"macOS {osVersion.Major}",
            "iOS" when osVersion is { Major: > 0 } => $"iOS {osVersion.Major}",
            "iPadOS" when osVersion is { Major: > 0 } => $"iPadOS {osVersion.Major}",
            "Windows" when osVersion is { Major: 10, Build: >= 22000 } => "Windows 11",
            "Windows" when osVersion is { Major: > 0 } => $"Windows {osVersion.Major}",
            _ => platform
        };
        return $"{label} · {tag}";
    }

    private static void TryBackfillPersistence(IDeviceIdentityPersistence? persistence, Guid identity)
    {
        if (persistence is null || identity == Guid.Empty) return;
        try
        {
            if (persistence.TryReadDeviceId() is null)
                persistence.SaveDeviceId(identity);
        }
        catch (SecretStoreUnavailableException)
        {
            // Backfill is best-effort when a valid local device-identity.bin already exists.
        }
    }

    private async Task<Guid> ReadIdentityAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true);
        if (input.Length is < 16 or > 16384) throw new InvalidOperationException("本机设备身份文件无效，请联系管理员。");
        var encrypted = new byte[(int)input.Length];
        await input.ReadExactlyAsync(encrypted, token);
        if (input.ReadByte() != -1) throw new InvalidOperationException("本机设备身份文件无效，请联系管理员。");
        byte[] plain;
        try { plain = protector.Unprotect(encrypted); }
        catch (CryptographicException) { throw new InvalidOperationException("无法读取本机设备身份，请检查系统密钥库。设备身份不会随备份迁移。"); }
        try
        {
            if (plain.Length != 16 || new Guid(plain) == Guid.Empty) throw new InvalidOperationException("本机设备身份文件无效。");
            return new Guid(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
