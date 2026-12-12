using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

// Receipts authorize a status read without a session. Never send them to a different
// endpoint, include them in library data, or expose them to native UI or URLs.
internal sealed class DeletionReceipts(AppPaths paths, ISecretProtector protector)
{
    private string Folder(AccountRegion region, string server) =>
        Path.Combine(paths.Root, "account-receipts", Digest($"deletion-v1:{(int)region}:{server}"));

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private string FileFor(AccountRegion region, string server, Guid account) =>
        Path.Combine(Folder(region, server), Digest(account.ToString("N")) + ".bin");

    internal IEnumerable<string> Files(AccountRegion region, string server, Guid? account)
    {
        if (account is { } id)
        {
            var path = FileFor(region, server, id);
            if (File.Exists(path)) yield return path;
            yield break;
        }
        var folder = Folder(region, server);
        if (Directory.Exists(folder))
            foreach (var path in Directory.EnumerateFiles(folder, "*.bin")) yield return path;
    }

    internal (Guid Account, Guid Request) Read(string path, AccountRegion region, string server)
    {
        if (new FileInfo(path).Length is <= 0 or > 16384) throw new CryptographicException();
        var bytes = protector.Unprotect(File.ReadAllBytes(path));
        try
        {
            // Authenticate the scope inside the protected bytes as well as in the file name.
            if (bytes.Length != 64 || !CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, 32),
                    SHA256.HashData(Encoding.UTF8.GetBytes($"deletion-v1:{(int)region}:{server}"))))
                throw new CryptographicException();
            var account = new Guid(bytes.AsSpan(32, 16));
            var request = new Guid(bytes.AsSpan(48, 16));
            if (path != FileFor(region, server, account) || request == Guid.Empty) throw new CryptographicException();
            return (account, request);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<Guid> CreateAsync(AccountRegion region, string server, Guid account, CancellationToken token)
    {
        var request = Guid.NewGuid();
        var path = FileFor(region, server, account);
        Directory.CreateDirectory(Folder(region, server));
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var clear = new byte[64];
        try
        {
            SHA256.HashData(Encoding.UTF8.GetBytes($"deletion-v1:{(int)region}:{server}"), clear.AsSpan(0, 32));
            account.TryWriteBytes(clear.AsSpan(32, 16));
            request.TryWriteBytes(clear.AsSpan(48, 16));
            var cipher = protector.Protect(clear);
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                await stream.WriteAsync(cipher, token);
            File.Move(temp, path); // A second process cannot replace an outstanding receipt.
            return request;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal void Forget(AccountRegion region, string server, Guid account, Guid request)
    {
        var path = FileFor(region, server, account);
        try
        {
            if (File.Exists(path) && Read(path, region, server).Request == request) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { /* An old receipt is safer than reporting that a completed operation failed. */ }
    }
}
