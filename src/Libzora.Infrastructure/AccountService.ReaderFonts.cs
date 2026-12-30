using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed class ReaderFontRequestRejectedException(string message) : InvalidOperationException(message);
internal sealed record ReaderFontRequest(string FontId, Guid RequestId);
internal sealed record ReaderFontGrant(string Ticket);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ReaderFontRequest))]
[JsonSerializable(typeof(ReaderFontGrant))]
internal sealed partial class ReaderFontJsonContext : JsonSerializerContext;

public sealed partial class AccountService
{
    internal const string FontUnavailable = "字体下载服务暂不可用，请稍后重试。";
    internal const string FontLimited = "字体下载已达限额，请稍后重试。";
    private string? _fontInstallation;
    private string FontControlOrigin => _productionAccounts
        ? AccountServerEndpoints.InternationalDefaultServerUrl : AccountServerEndpoints.AppleStoreKitSandboxServerUrl;
    private string FontWorkerOrigin => _productionAccounts ? "https://fonts.libzora.org" : "https://fonts-beta.libzora.org";

    // Only the distributed international channels participate. Never redirect a custom
    // server session (or a still-open library from a different region) to an official API.
    private bool FontScopeAvailable => _region == AccountRegion.International && _dataRegion == _region
        && (FullBeta || _productionAccounts) && _serverUrl == FontControlOrigin
        && _lockedSession is null && !_localClearPending
        && (_session is null || _session.ExpiresAt > _clock.GetUtcNow());

    internal async Task<long> GetFontScopeAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await LoadAsync(token);
            return FontScopeAvailable ? _sessionGeneration : throw new InvalidOperationException(FontUnavailable);
        }
        finally { _gate.Release(); }
    }

    internal async Task RequireFontScopeAsync(long generation, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!FontScopeAvailable || generation != _sessionGeneration)
                throw new InvalidOperationException("请求已取消。");
        }
        finally { _gate.Release(); }
    }

    // Called under the account gate. Not a device fingerprint, login identifier or
    // credential. Kept outside the regional library, sync and export directories.
    private string FontInstallation()
    {
        if (_fontInstallation is not null) return _fontInstallation;
        var root = Path.Combine(_paths.InstallationRoot, "account-local", FullBeta ? "full-beta" : "production");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "international-font-install");
        if (!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path)) { /* Another app instance won. */ }
            finally { File.Delete(temporary); }
        }
        if (new FileInfo(path).Length != 32 || !Guid.TryParseExact(File.ReadAllText(path), "N", out var id) || id == Guid.Empty)
            throw new InvalidOperationException(FontUnavailable);
        return _fontInstallation = id.ToString("N");
    }

    private async Task<HttpResponseMessage> SendFontControlAsync(long generation, ReaderFontRequest download, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, FontControlOrigin + "/api/reader-fonts/downloads")
        {
            Content = JsonContent.Create(download, ReaderFontJsonContext.Default.ReaderFontRequest)
        };
        await _gate.WaitAsync(token);
        try
        {
            if (!FontScopeAvailable || generation != _sessionGeneration)
                throw new InvalidOperationException("请求已取消。");
            request.Headers.Add("X-Libzora-Region", AccountRegions.Slug(_region));
            request.Headers.Add("X-Libzora-Font-Install", FontInstallation());
            if (_session is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.Token);
        }
        finally { _gate.Release(); }

        // Same origin verification, Beta probe and response marker as account reads.
        // Never hold the account gate over network I/O or retry an invalid session as a guest.
        var response = await SendControlAsync(request, token);
        if (response.StatusCode == HttpStatusCode.OK) return response;
        var status = response.StatusCode;
        response.Dispose();
        if (status == HttpStatusCode.Conflict) throw new ReaderFontRequestRejectedException("字体下载请求已过期，请重新下载。");
        throw new InvalidOperationException(status switch
        {
            HttpStatusCode.TooManyRequests => FontLimited,
            HttpStatusCode.Unauthorized => "此设备已退出登录或账号已失效，请重新登录。",
            _ => FontUnavailable
        });
    }

    internal async Task<HttpRequestMessage> AuthorizeReaderFontAsync(long generation, ReaderFontRequest download, long offset,
        CancellationToken token)
    {
        using var response = await SendFontControlAsync(generation, download, token);
        var grant = await ReadAsync(response, ReaderFontJsonContext.Default.ReaderFontGrant, token, 4096);
        if (grant.Ticket is not { Length: 43 } || !grant.Ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidOperationException(FontUnavailable);
        await RequireFontScopeAsync(generation, token);
        var request = new HttpRequestMessage(HttpMethod.Get, FontWorkerOrigin + "/v1/fonts/" + download.FontId);
        request.Headers.Add("X-Libzora-Font-Ticket", grant.Ticket);
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        return request;
    }
}
