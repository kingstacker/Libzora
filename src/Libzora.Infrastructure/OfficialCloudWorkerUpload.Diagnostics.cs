using System.Net;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed partial class OfficialCloudWorkerUpload
{
    // Preserve only an allowlisted classification. URLs, response bodies,
    // account headers and original exception messages never cross this boundary.
    internal static IOException TransportFailure(Exception error, string stage)
    {
        var reason = error is HttpRequestException request ? request.HttpRequestError : HttpRequestError.Unknown;
        var timedOut = error is OperationCanceledException;
        SoftwareLog.ErrorWithoutMessage("sync.official.transport", null,
            ("stage", stage == "worker" ? "worker" : "control"),
            ("reason", timedOut ? "timeout" : reason.ToString()));
        var source = timedOut ? "官方云连接超时，请检查网络或代理设置后重试。" : reason switch
        {
            HttpRequestError.NameResolutionError => "无法解析官方云服务器地址，请检查网络或代理设置。",
            HttpRequestError.ConnectionError => "无法连接官方云服务器，请检查网络或代理设置。",
            HttpRequestError.SecureConnectionError => "官方云安全连接失败，请检查系统时间或代理设置。",
            _ => "官方云连接中断，请稍后重试。"
        };
        return new TransientUploadException(UiText.Get(source));
    }

    private static TransientUploadException ServiceFailure(HttpStatusCode status, string? code)
    {
        if (code == "cloud_disabled")
            return new(UiText.Get("官方云服务尚未启用，请稍后重试。"));
        if (status == HttpStatusCode.Conflict && code is "cloud_object_busy" or "cloud_upload_not_ready")
            return new(UiText.Get("云端对象正在处理，请稍后重试。"));
        return new(UiText.Get("官方云服务暂不可用（HTTP {0}），请稍后重试。", (int)status));
    }
}
