using System.Net;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class OfficialCloudTransportDiagnosticsTests
{
    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public void ServiceFailuresExposeOnlyTheStatusCode(HttpStatusCode status)
    {
        using var reply = new HttpResponseMessage(status) { Content = new StringContent("private-response-body") };
        reply.Headers.Add("X-Libzora-Error", "private-remote-value");
        var error = Assert.ThrowsAny<IOException>(() => OfficialCloudWorkerUpload.RequireStatus(reply));
        Assert.Contains("HTTP " + (int)status, error.Message);
        Assert.DoesNotContain("private-", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "cloud_disabled", "尚未启用")]
    [InlineData(HttpStatusCode.Conflict, "cloud_object_busy", "正在处理")]
    [InlineData(HttpStatusCode.Conflict, "cloud_upload_not_ready", "正在处理")]
    public void KnownServiceStatesUseAllowlistedMessages(HttpStatusCode status, string code, string expected)
    {
        using var reply = new HttpResponseMessage(status);
        reply.Headers.Add("X-Libzora-Error", code);
        var error = Assert.ThrowsAny<IOException>(() => OfficialCloudWorkerUpload.RequireStatus(reply));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "无法解析")]
    [InlineData(HttpRequestError.ConnectionError, "无法连接")]
    [InlineData(HttpRequestError.SecureConnectionError, "安全连接失败")]
    [InlineData(HttpRequestError.Unknown, "连接中断")]
    public void ConnectionFailuresRetainClassificationButNotSensitiveDetails(HttpRequestError reason, string expected)
    {
        var original = new HttpRequestException(reason, "private-url-or-ticket", new IOException("private-account-token"));
        var error = OfficialCloudWorkerUpload.TransportFailure(original, "control");
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("private-", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void TimeoutIsDistinctFromNetworkFailure()
    {
        var error = OfficialCloudWorkerUpload.TransportFailure(new TaskCanceledException("private-url"), "worker");
        Assert.Contains("连接超时", error.Message);
        Assert.DoesNotContain("private-", error.ToString());
    }

    [Fact]
    public void RetryAfterStillTakesPrecedenceOverServiceFailure()
    {
        using var reply = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        reply.Headers.RetryAfter = new(TimeSpan.FromMinutes(2));
        var error = Assert.Throws<SyncRateLimitedException>(() => OfficialCloudWorkerUpload.RequireStatus(reply));
        Assert.Equal(TimeSpan.FromMinutes(2), error.RetryAfter);
    }
}
