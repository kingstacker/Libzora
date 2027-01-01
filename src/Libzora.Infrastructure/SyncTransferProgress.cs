using System.Net;

namespace Libzora.Infrastructure;

/// <summary>
/// Ambient per-async-operation byte progress hook used by transport adapters
/// (such as OfficialCloudWorkerUpload) without changing the ISyncObjectStore contract.
/// </summary>
internal static class SyncByteProgressScope
{
    private static readonly AsyncLocal<Action<long, long>?> Current = new();

    public static IDisposable Enter(Action<long, long>? callback)
    {
        var previous = Current.Value;
        Current.Value = callback;
        return new Scope(previous);
    }

    public static void Report(long completedBytes, long totalBytes) =>
        Current.Value?.Invoke(completedBytes, totalBytes);

    private sealed class Scope(Action<long, long>? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// Seekable read-only stream wrapper that reports bytes read during uploads.
/// </summary>
internal sealed class SyncProgressReadStream(Stream inner, long totalBytes, Action<long, long> onProgress) : Stream
{
    private const long MinReportIntervalMs = 80;
    private long _lastReportedTicks;
    private long _lastReportedPos = -1;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        if (read > 0) Notify();
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0) Notify();
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Notify()
    {
        var pos = inner.Position;
        var now = Environment.TickCount64;
        if (pos < totalBytes && _lastReportedPos >= 0 && now - _lastReportedTicks < MinReportIntervalMs)
            return;
        _lastReportedTicks = now;
        _lastReportedPos = pos;
        onProgress(Math.Min(pos, totalBytes), totalBytes);
    }
}

/// <summary>
/// Fixed-length HttpContent over a pooled byte slice that streams in chunks and
/// reports bytes written while keeping exact Content-Length framing.
/// </summary>
internal sealed class ProgressByteSliceContent(
    byte[] buffer,
    int count,
    Action<long> onBytesWritten,
    Action? onActivity = null,
    Action? onWriteCompleted = null) : HttpContent
{
    private const int ChunkBytes = 64 * 1024;
    private const long MinReportIntervalMs = 80;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var offset = 0;
        long lastReportTicks = 0;
        while (offset < count)
        {
            var chunk = Math.Min(ChunkBytes, count - offset);
            await stream.WriteAsync(buffer.AsMemory(offset, chunk), cancellationToken).ConfigureAwait(false);
            offset += chunk;
            onActivity?.Invoke();
            var now = Environment.TickCount64;
            if (offset == count || now - lastReportTicks >= MinReportIntervalMs)
            {
                lastReportTicks = now;
                onBytesWritten(offset);
            }
        }
        onWriteCompleted?.Invoke();
    }

    protected override bool TryComputeLength(out long length)
    {
        length = count;
        return true;
    }
}
