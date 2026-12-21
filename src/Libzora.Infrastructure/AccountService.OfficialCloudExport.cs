using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using System.Text.Json.Serialization;
using Libzora.Core;

namespace Libzora.Infrastructure;

internal sealed record RetainedCloudExportLease(Guid ExportId, DateTimeOffset AccessUntil);
internal sealed record CloudExportWindow(DateTimeOffset EndsAt, bool RetentionOnly);
internal sealed record RetainedCloudExportRequest(Guid RequestId, bool ResumeExisting);
internal sealed record RetainedCloudExportReply(Guid ExportId, DateTimeOffset AccessUntil, Guid RequestId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RetainedCloudExportRequest))]
[JsonSerializable(typeof(RetainedCloudExportReply))]
internal sealed partial class RetainedCloudExportJsonContext : JsonSerializerContext;

public sealed partial class AccountService
{
    private readonly SemaphoreSlim _retainedExportGate = new(1, 1);
    private sealed record ExportIntent(Guid Request, bool Acknowledged);

    internal async Task<RetainedCloudExportLease> BeginRetainedCloudExportAsync(AccountChangeScope scope,
        CloudExportWindow window, CancellationToken token, long syncGeneration = 0)
    {
        var origin = new Uri(OfficialCloudProductOrigin + "/");
        if (!OfficialCloudProductConfigured || !window.RetentionOnly || window.EndsAt <= _clock.GetUtcNow())
            throw new SyncAuthExpiredException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
        await RequireOfficialCloudUploadScopeAsync(scope, origin, token);
        await _retainedExportGate.WaitAsync(token);
        try
        {
            // This per-epoch cache stores only resumable request IDs, never a
            // quota, authority, bearer token, archive or subscription evidence.
            // The server merges cross-device resumes and enforces the cap.
            var identity = $"{scope.AccountId:N}\n{scope.Region}\n{scope.ServerUrl}\n{window.EndsAt.ToUnixTimeMilliseconds()}"
                + (syncGeneration > 0 ? $"\n{syncGeneration}" : "");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var folder = Path.Combine(_paths.Root, "official-cloud-export-intents");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, key + ".intent");
            var intent = ReadExportIntent(path);
            if (intent is null)
            {
                intent = new(Guid.NewGuid(), false);
                await WriteExportIntentAsync(path, intent, token);
            }

            using var content = JsonContent.Create(new RetainedCloudExportRequest(intent.Request, ResumeExisting: true),
                RetainedCloudExportJsonContext.Default.RetainedCloudExportRequest);
            using var reply = await SendOfficialCloudUploadControlAsync(scope, origin, HttpMethod.Post,
                "retention/export", content, token, syncGeneration: syncGeneration);
            var error = TryGetHeaderErrorCode(reply);
            if (reply.StatusCode == HttpStatusCode.Conflict &&
                error is "cloud_export_limit" or "cloud_export_stale_request")
            {
                // The server expressly did not admit this new request: offer a
                // new deliberate attempt later, rather than retrying a denial.
                if (!intent.Acknowledged) File.Delete(path);
                throw new InvalidOperationException(UiText.Get(error == "cloud_export_limit"
                    ? "当前保留期的完整导出次数已用完。"
                    : "导出保留期已变化，请刷新后重试。"));
            }
            if (reply.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException(UiText.Get("当前后台未开放保留期完整导出，请稍后重试。"));
            OfficialCloudWorkerUpload.RequireStatus(reply);
            if (reply.StatusCode != HttpStatusCode.OK)
                throw new IOException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
            var lease = await ReadOfficialCloudUploadControlAsync(reply,
                RetainedCloudExportJsonContext.Default.RetainedCloudExportReply, token);
            if (lease.ExportId == Guid.Empty || lease.RequestId == Guid.Empty ||
                lease.AccessUntil <= _clock.GetUtcNow() || lease.AccessUntil > window.EndsAt)
                throw new SyncAuthExpiredException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
            await RequireOfficialCloudUploadScopeAsync(scope, origin, token);
            await WriteExportIntentAsync(path, new(lease.RequestId, true), token);
            return new(lease.ExportId, lease.AccessUntil);
        }
        finally { _retainedExportGate.Release(); }
    }

    private static ExportIntent? ReadExportIntent(string path)
    {
        if (!File.Exists(path)) return null;
        // A corrupt intent cannot silently mint a replacement authorization.
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || info.Length != 39)
            throw new IOException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
        var value = File.ReadAllText(path);
        if (value.Length != 39 || !Guid.TryParseExact(value[..36], "D", out var id) || id == Guid.Empty
            || value[36] != '|' || value[37] is not ('Y' or 'N') || value[38] is not ('Y' or 'N'))
            throw new IOException(UiText.Get("官方云同步暂不可用，请稍后重试。"));
        // Older clients could store a new-task intent. Always resume now.
        return new(id, value[38] == 'Y');
    }

    private static async Task WriteExportIntentAsync(string path, ExportIntent intent, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var data = Encoding.ASCII.GetBytes($"{intent.Request:D}|Y{(intent.Acknowledged ? 'Y' : 'N')}");
                await stream.WriteAsync(data, token);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
