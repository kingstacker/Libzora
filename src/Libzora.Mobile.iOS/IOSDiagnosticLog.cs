using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Libzora.Core;
using Libzora.Mobile;

namespace Libzora.iOSHead;

/// <summary>
/// Private cache only. Neither arbitrary strings nor exception details cross the
/// recording boundary. This is not a dump of the application's other logs.
/// </summary>
internal sealed class IOSDiagnosticLog(string cacheDirectory, int build, int systemMajor, TimeProvider? clock = null)
{
    private enum Stage : byte { Library, Open, Page, Chapter, SyncCheck, Sync, SignIn, Registration, Speech, Assistant }
    private enum Outcome : byte { Timeout = 2, Offline, Access, Throttled, Server, Network, Storage, Format, InvalidState, Failed }
    private enum Duration : byte { Under100ms, Under500ms, Under2s, Under10s, AtLeast10s }
    private readonly record struct Entry(int Hour, Stage Stage, Outcome Result, Duration Duration);

    private const int RetainHours = 72;
    private const int EntryBytes = 7;
    private const int MaxEntries = 128;
    private readonly string _path = Path.Combine(cacheDirectory, "diagnostics-v1.bin");
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private int _pending;
    private string? _reviewed;
    private int _reviewedUntil;
    private int Hour => (int)((clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds() / 3600);

    // Whitelist *before* enqueueing. No request/response bodies, IDs, URLs,
    // error text or arbitrary server error codes, even in the in-memory queue.
    internal void Record(string command, TimeSpan elapsed, Exception? error)
    {
        Stage? stage = command switch
        {
            "library.get" => Stage.Library,
            "reader.open" => Stage.Open,
            "reader.turn" => Stage.Page,
            "reader.chapter" => Stage.Chapter,
            "settings.sync.test" => Stage.SyncCheck,
            "settings.sync.run" or "library.sync" => Stage.Sync,
            "settings.account.login" or "settings.account.apple.login" => Stage.SignIn,
            "settings.account.register" or "settings.account.register.confirm" => Stage.Registration,
            "reader.speech" or "reader.selectionSpeech" => Stage.Speech,
            "reader.ai" => Stage.Assistant,
            _ => null
        };
        if (stage is null) return;
        var result = error switch
        {
            null => (Outcome?)null,
            TimeoutException or OperationCanceledException { InnerException: TimeoutException } => Outcome.Timeout,
            OperationCanceledException => null,
            HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => Outcome.Throttled,
            HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
                or DeviceFeatureRequiredException or UnauthorizedAccessException => Outcome.Access,
            HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError } => Outcome.Server,
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }
                => Outcome.Offline,
            HttpRequestException or AccountApiException => Outcome.Network,
            InvalidDataException or FormatException or System.Text.Json.JsonException => Outcome.Format,
            IOException => Outcome.Storage,
            InvalidOperationException => Outcome.InvalidState,
            _ => Outcome.Failed
        };
        // Successful actions and ordinary cancellations are not diagnostic failures.
        if (result is null) return;
        var duration = elapsed.TotalMilliseconds switch
        {
            < 100 => Duration.Under100ms,
            < 500 => Duration.Under500ms,
            < 2_000 => Duration.Under2s,
            < 10_000 => Duration.Under10s,
            _ => Duration.AtLeast10s
        };
        Enqueue(new Entry(Hour, stage.Value, result.Value, duration));
    }

    internal void Prune() => Enqueue(null);

    private void Enqueue(Entry? entry)
    {
        lock (_gate)
        {
            if (_pending >= 32) return; // backpressure; diagnostics must never stall the UI
            _pending++;
            _tail = _tail.ContinueWith(_ =>
            {
                try
                {
                    var now = Hour;
                    var entries = Read(now);
                    if (entry is { } value && Active(value.Hour, now)) entries.Add(value);
                    if (now >= _reviewedUntil) _reviewed = null;
                    Save(entries);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                finally { lock (_gate) _pending--; }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    // Preview and clear are ordered barriers, not racing background writes.
    private Task<T> Ordered<T>(Func<T> action)
    {
        lock (_gate)
        {
            var next = _tail.ContinueWith(_ => action(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            _tail = next;
            return next;
        }
    }

    private static bool Active(int hour, int now) => hour > now - RetainHours && hour <= now;

    private List<Entry> Read(int now)
    {
        List<Entry> entries = [];
        if (!File.Exists(_path)) return entries;
        using var input = File.OpenRead(_path);
        if (input.Length > MaxEntries * EntryBytes || input.Length % EntryBytes != 0) return entries;
        Span<byte> bytes = stackalloc byte[EntryBytes];
        while (input.Position < input.Length)
        {
            input.ReadExactly(bytes);
            var entry = new Entry(BinaryPrimitives.ReadInt32LittleEndian(bytes),
                (Stage)bytes[4], (Outcome)bytes[5], (Duration)bytes[6]);
            if (Active(entry.Hour, now) && Enum.IsDefined(entry.Stage) && Enum.IsDefined(entry.Result)
                && Enum.IsDefined(entry.Duration)) entries.Add(entry);
        }
        return entries;
    }

    private void Save(List<Entry> entries)
    {
        if (entries.Count == 0) { if (File.Exists(_path)) File.Delete(_path); return; }
        Directory.CreateDirectory(cacheDirectory);
        using var output = File.Create(_path);
        Span<byte> bytes = stackalloc byte[EntryBytes];
        foreach (var entry in entries.TakeLast(MaxEntries))
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes, entry.Hour);
            bytes[4] = (byte)entry.Stage;
            bytes[5] = (byte)entry.Result;
            bytes[6] = (byte)entry.Duration;
            output.Write(bytes);
        }
    }

    internal Task<string> PreviewAsync() => Ordered(() =>
    {
        _reviewed = null;
        var now = Hour;
        var entries = Read(now);
        Save(entries); // purge expired or malformed cache contents
        if (entries.Count == 0) return string.Empty;
        var report = new StringBuilder(FormattableString.Invariant($"Libzora iOS | build {build} | iOS {systemMajor}\n"));
        report.Append("age(h)  stage  result  duration\n");
        foreach (var item in entries)
            report.Append(CultureInfo.InvariantCulture, $"{now - item.Hour}  {item.Stage}  {item.Result}  {item.Duration}\n");
        _reviewedUntil = entries.Min(e => e.Hour) + RetainHours;
        return _reviewed = report.ToString();
    });

    internal Task ClearAsync() => Ordered(() =>
    {
        _reviewed = null;
        if (File.Exists(_path)) File.Delete(_path);
        return true;
    });

    internal async Task<bool> ShareAsync(string preview, IMobileFileShare share)
    {
        // Export only the canonical snapshot the user saw, never new events or
        // text supplied by the caller. Do not claim success for a cancelled sheet.
        var content = await Ordered(() => _reviewed is { } report && Hour < _reviewedUntil
            && string.Equals(report, preview, StringComparison.Ordinal)
                ? Encoding.UTF8.GetBytes(report) : throw new InvalidOperationException());
        return await share.ShareAsync("Libzora-Diagnostics.txt", content);
    }
}
