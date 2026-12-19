using System.Net;

namespace Libzora.Infrastructure;

public sealed partial class AccountService
{
    public void ConfigureProxy(string? proxyAddress)
    {
        var normalized = TranslationProxy.NormalizeAddress(proxyAddress);
        _proxy.SetUri(normalized.Length == 0 ? null : new Uri(normalized, UriKind.Absolute));
    }

    public bool TryConfigureProxy(string? proxyAddress)
    {
        try
        {
            ConfigureProxy(proxyAddress);
            return true;
        }
        catch (ArgumentException)
        {
            _proxy.SetUri(null);
            return false;
        }
    }

    internal IWebProxy AccountProxy => _proxy;

    internal Uri? ResolveProxyForTest(Uri destination) => _proxy.GetProxy(destination);

    private sealed class DynamicAccountProxy : IWebProxy
    {
        private Uri? _proxyUri;

        public void SetUri(Uri? uri) => Volatile.Write(ref _proxyUri, uri);

        public ICredentials? Credentials
        {
            get => Volatile.Read(ref _proxyUri) is null ? HttpClient.DefaultProxy.Credentials : null;
            set { }
        }

        public Uri? GetProxy(Uri destination)
        {
            var configured = Volatile.Read(ref _proxyUri);
            if (configured is null) return HttpClient.DefaultProxy.GetProxy(destination);
            return destination.IsLoopback ? destination : configured;
        }

        public bool IsBypassed(Uri host)
        {
            var configured = Volatile.Read(ref _proxyUri);
            if (configured is null) return HttpClient.DefaultProxy.IsBypassed(host);
            return host.IsLoopback;
        }
    }
}
