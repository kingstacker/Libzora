using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>One short-lived, anonymous continuation per region, outside the portable library.</summary>
internal sealed class PendingRegistrationStore(AppPaths paths, ISecretProtector protector)
{
    private string FileFor(AccountRegion region) =>
        Path.Combine(paths.Root, "account-registration", AccountRegions.Slug(region) + ".bin");

    // The user supplies the address again. Never save the address, username, credentials or code.
    private static byte[] Scope(AccountRegion region, string endpoint, Guid device, string email) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"registration-v1\0{(int)region}\0{endpoint}\0{device:N}\0{email.ToUpperInvariant()}"));

    public void Save(AccountRegion region, string endpoint, Guid device, string email,
        AccountRegistrationPending pending, DateTimeOffset resendAt)
    {
        var path = FileFor(region);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var data = new byte[64];
        try
        {
            Scope(region, endpoint, device, email).CopyTo(data, 0);
            pending.RegistrationId.TryWriteBytes(data.AsSpan(32, 16));
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(48), pending.ExpiresAt.UtcTicks);
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(56), resendAt.UtcTicks);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(protector.Protect(data));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // The server already accepted this request. In-memory confirmation must still work.
            Forget(region);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public AccountRegistrationPending? Read(AccountRegion region, string endpoint, Guid device, string email, DateTimeOffset now)
    {
        var path = FileFor(region);
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > 16384) return null;
            var cipher = new byte[stream.Length];
            stream.ReadExactly(cipher);
            var data = protector.Unprotect(cipher);
            try
            {
                if (data.Length != 64) return null;
                var expiry = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(48));
                if (expiry <= now.UtcTicks)
                {
                    stream.Dispose();
                    Forget(region);
                    return null;
                }
                if (expiry > now.AddHours(1).UtcTicks ||
                    !CryptographicOperations.FixedTimeEquals(data.AsSpan(0, 32), Scope(region, endpoint, device, email)))
                    return null;
                var id = new Guid(data.AsSpan(32, 16));
                var retry = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(56));
                if (id == Guid.Empty || retry < 0 || retry > now.AddDays(1).UtcTicks) return null;
                return new(id, new DateTimeOffset(expiry, TimeSpan.Zero))
                {
                    RetryAfterSeconds = (int)Math.Ceiling(Math.Max(0, retry - now.UtcTicks) / (double)TimeSpan.TicksPerSecond)
                };
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { return null; }
    }

    public void Forget(AccountRegion region)
    {
        try { File.Delete(FileFor(region)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
