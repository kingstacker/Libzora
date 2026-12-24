using System.Collections.Concurrent;
using System.Globalization;
using Foundation;
using Libzora.Core;

namespace Libzora.iOSHead;

/// <summary>
/// Uploads individual already-encrypted official cloud slices through an iOS
/// background NSUrlSession so large book syncs continue across screen lock and
/// app suspension. Never follows redirects, stores cookies, or sends account
/// credentials.
/// </summary>
internal sealed class IOSOfficialCloudBackgroundUploader : IOfficialCloudBackgroundUploader
{
    private static readonly Lazy<IOSOfficialCloudBackgroundUploader> Instance = new(() => new());
    private static readonly object BackgroundHandlerLock = new();
    private static Action? _backgroundCompletionHandler;

    private readonly ConcurrentDictionary<nuint, PendingTransfer> _pending = new();
    private readonly NSUrlSession _session;

    internal static IOSOfficialCloudBackgroundUploader Shared => Instance.Value;

    private static string SessionIdentifier =>
        (NSBundle.MainBundle.BundleIdentifier ?? "com.kingstacker.libzora") + ".official-cloud-upload.v1";

    private IOSOfficialCloudBackgroundUploader()
    {
        var configuration = NSUrlSessionConfiguration.CreateBackgroundSessionConfiguration(SessionIdentifier);
        configuration.SessionSendsLaunchEvents = true;
        configuration.Discretionary = false;
        configuration.AllowsCellularAccess = true;
        configuration.WaitsForConnectivity = false;
        configuration.HttpShouldSetCookies = false;
        configuration.HttpCookieAcceptPolicy = NSHttpCookieAcceptPolicy.Never;
        configuration.HttpCookieStorage = null;
        configuration.URLCredentialStorage = null;
        configuration.URLCache = null;
        configuration.TimeoutIntervalForRequest = 90;
        configuration.TimeoutIntervalForResource = 15 * 60;
        _session = NSUrlSession.FromConfiguration(configuration, new SessionDelegate(this), null);
        CancelOrphanedTasks();
    }

    private void CancelOrphanedTasks()
    {
        _session.GetAllTasks(tasks =>
        {
            if (tasks is null) return;
            foreach (var existing in tasks)
            {
                if (!_pending.ContainsKey(existing.TaskIdentifier))
                    existing.Cancel();
            }
        });
    }

    internal static void HandleEventsForBackgroundSession(string sessionIdentifier, Action completionHandler)
    {
        if (!string.Equals(sessionIdentifier, SessionIdentifier, StringComparison.Ordinal))
        {
            completionHandler();
            return;
        }
        // Ensure the background NSUrlSession is materialized so iOS can deliver pending events.
        _ = Shared;
        Action? previous;
        lock (BackgroundHandlerLock)
        {
            previous = _backgroundCompletionHandler;
            _backgroundCompletionHandler = completionHandler;
        }
        previous?.Invoke();
    }

    public async Task<OfficialCloudBackgroundUploadResult> UploadSliceAsync(
        OfficialCloudBackgroundUploadRequest request,
        Action<long> onBytesSent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.TargetUrl.Scheme != Uri.UriSchemeHttps || request.ContentLength < 1 || !File.Exists(request.CiphertextSlicePath))
            throw new ArgumentException("Invalid official cloud background upload slice.");

        using var url = new NSUrl(request.TargetUrl.AbsoluteUri);
        using var nativeRequest = new NSMutableUrlRequest(url)
        {
            HttpMethod = "PUT",
            CachePolicy = NSUrlRequestCachePolicy.ReloadIgnoringLocalAndRemoteCacheData,
            ShouldHandleCookies = false,
            TimeoutInterval = Math.Max(90, request.IdleTimeout.TotalSeconds)
        };
        // Reconstruct only the exact permitted outbound Worker headers.
        // NSUrlSessionUploadTask derives Content-Length from fileUrl automatically.
        nativeRequest["Content-Type"] = "application/octet-stream";
        nativeRequest["X-Libzora-Upload-Ticket"] = request.UploadTicket;
        nativeRequest["X-Libzora-Part-SHA256"] = request.PartSha256Hex;

        var idleWindow = request.IdleTimeout > TimeSpan.Zero ? request.IdleTimeout : TimeSpan.FromSeconds(90);
        var responseWindow = request.ResponseTimeout > TimeSpan.Zero ? request.ResponseTimeout : TimeSpan.FromMinutes(3);
        using var fileUrl = NSUrl.CreateFileUrl(request.CiphertextSlicePath, null);
        using var task = _session.CreateUploadTask(nativeRequest, fileUrl);
        using var watchdog = new CancellationTokenSource();
        var pending = new PendingTransfer(request.ContentLength, onBytesSent, watchdog, idleWindow, responseWindow);
        if (!_pending.TryAdd(task.TaskIdentifier, pending))
        {
            task.Cancel();
            throw new HttpRequestException("Duplicate background upload task identifier.");
        }

        watchdog.CancelAfter(idleWindow);
        using var watchdogRegistration = watchdog.Token.Register(() =>
        {
            pending.MarkTimedOut();
            task.Cancel();
        });
        using var registration = cancellationToken.Register(() => task.Cancel());
        try
        {
            task.Resume();
            return await pending.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(task.TaskIdentifier, out _);
        }
    }

    private void OnProgress(nuint taskId, long totalBytesSent)
    {
        if (_pending.TryGetValue(taskId, out var pending))
            pending.ReportProgress(totalBytesSent);
    }

    private void OnCompleted(nuint taskId, NSUrlResponse? response, NSError? error)
    {
        if (!_pending.TryRemove(taskId, out var pending)) return;
        if (error is not null)
        {
            if (pending.TimedOut)
                pending.Completion.TrySetException(new HttpRequestException("Official cloud background upload stalled."));
            else if (error.Domain == NSError.NSUrlErrorDomain && error.Code == (nint)(long)NSUrlError.Cancelled)
                pending.Completion.TrySetCanceled();
            else
                pending.Completion.TrySetException(new HttpRequestException("Official cloud background upload failed."));
            return;
        }
        if (response is not NSHttpUrlResponse http)
        {
            pending.Completion.TrySetException(new HttpRequestException("Official cloud background upload returned no HTTP response."));
            return;
        }
        var errorCode = ReadHeader(http, "X-Libzora-Error");
        var retryAfter = ParseRetryAfter(ReadHeader(http, "Retry-After"));
        pending.Completion.TrySetResult(new OfficialCloudBackgroundUploadResult((int)http.StatusCode, errorCode, retryAfter));
    }

    private static void FinishBackgroundEvents()
    {
        Action? handler;
        lock (BackgroundHandlerLock)
        {
            handler = _backgroundCompletionHandler;
            _backgroundCompletionHandler = null;
        }
        if (handler is not null)
            NSOperationQueue.MainQueue.AddOperation(handler);
    }

    private static string? ReadHeader(NSHttpUrlResponse response, string name)
    {
        var headers = response.AllHeaderFields;
        if (headers is null) return null;
        foreach (var key in headers.Keys)
        {
            var keyText = key?.ToString();
            if (string.Equals(keyText, name, StringComparison.OrdinalIgnoreCase))
                return headers[key!]?.ToString();
        }
        return null;
    }

    private static TimeSpan? ParseRetryAfter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 86_400));
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            var delta = date - DateTimeOffset.UtcNow;
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }
        return null;
    }

    private sealed class PendingTransfer(
        long expectedLength,
        Action<long> onBytesSent,
        CancellationTokenSource watchdog,
        TimeSpan idleWindow,
        TimeSpan responseWindow)
    {
        private long _lastBytesSent;
        private int _timedOut;

        public bool TimedOut => Volatile.Read(ref _timedOut) != 0;
        public TaskCompletionSource<OfficialCloudBackgroundUploadResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void MarkTimedOut() => Interlocked.Exchange(ref _timedOut, 1);

        public void ReportProgress(long totalBytesSent)
        {
            if (totalBytesSent > Volatile.Read(ref _lastBytesSent))
            {
                Volatile.Write(ref _lastBytesSent, totalBytesSent);
                try
                {
                    watchdog.CancelAfter(totalBytesSent >= expectedLength ? responseWindow : idleWindow);
                }
                catch (ObjectDisposedException)
                {
                }
            }
            onBytesSent(totalBytesSent);
        }
    }

    private sealed class SessionDelegate(IOSOfficialCloudBackgroundUploader owner) : NSUrlSessionDataDelegate
    {
        public override void WillPerformHttpRedirection(NSUrlSession session, NSUrlSessionTask task,
            NSHttpUrlResponse response, NSUrlRequest newRequest, Action<NSUrlRequest> completionHandler) =>
            // Never follow redirects from the pinned Worker endpoint.
            completionHandler(null!);

        public override void DidSendBodyData(NSUrlSession session, NSUrlSessionTask task, long bytesSent,
            long totalBytesSent, long totalBytesExpectedToSend) =>
            owner.OnProgress(task.TaskIdentifier, totalBytesSent);

        public override void DidCompleteWithError(NSUrlSession session, NSUrlSessionTask task, NSError? error) =>
            owner.OnCompleted(task.TaskIdentifier, task.Response, error);

        public override void DidFinishEventsForBackgroundSession(NSUrlSession session) =>
            FinishBackgroundEvents();
    }
}
