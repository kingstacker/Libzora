using System.Net;
using System.Runtime.CompilerServices;

namespace Libzora.Infrastructure;

/// <summary>Connection pools belong to one account service/proxy, never a process-global credential client.</summary>
internal sealed class OfficialCloudHttpPool(AccountService accounts) : IDisposable
{
    private static readonly ConditionalWeakTable<AccountService, OfficialCloudHttpPool> Pools = new();
    private readonly SocketsHttpHandler _download = CreateHandler(accounts);
    private readonly SocketsHttpHandler _worker = CreateHandler(accounts);
    private readonly SocketsHttpHandler _events = CreateHandler(accounts);

    internal static OfficialCloudHttpPool For(AccountService accounts) => Pools.GetValue(accounts, static a => new(a));
    internal HttpClient Download() => Client(_download);
    internal HttpClient Worker() => Client(_worker);
    internal HttpClient Events() => new(_events, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    internal static HttpClient Isolated(HttpMessageHandler handler) => new(handler) { Timeout = TimeSpan.FromMinutes(15) };
    private static HttpClient Client(HttpMessageHandler handler) => new(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(15) };

    internal static SocketsHttpHandler CreateHandler(AccountService accounts) => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10), ConnectTimeout = TimeSpan.FromSeconds(15),
        AllowAutoRedirect = false, UseCookies = false, Credentials = null,
        AutomaticDecompression = DecompressionMethods.None, UseProxy = true, Proxy = accounts.AccountProxy
    };

    internal static void DisposeFor(AccountService accounts)
    {
        if (Pools.TryGetValue(accounts, out var pool)) { Pools.Remove(accounts); pool.Dispose(); }
    }
    public void Dispose() { _download.Dispose(); _worker.Dispose(); _events.Dispose(); }
}
