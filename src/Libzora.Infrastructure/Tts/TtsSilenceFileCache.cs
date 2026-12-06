using System.Collections.Concurrent;
using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>
/// Materializes and reuses exact-format silent RIFF/WAVE files matching a
/// source audio file's sample rate, channel count, and bit depth.
/// </summary>
public sealed class TtsSilenceFileCache
{
    public static TtsSilenceFileCache Shared { get; } = new();

    private static readonly ConcurrentDictionary<string, (long Size, TtsPcmFormat Format)> FormatCache = new(StringComparer.Ordinal);
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public TtsSilenceFileCache(string? directory = null)
    {
        _directory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(directory)
                ? Path.Combine(Path.GetTempPath(), "libzora-tts-silence")
                : directory);
    }

    public async Task<string?> GetOrCreateSilenceWavAsync(
        string sourceAudioPath,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        var durationMs = (int)Math.Clamp(Math.Round(duration.TotalMilliseconds), 0, 10_000);
        if (durationMs <= 0) return null;

        var format = await DetectFormatAsync(sourceAudioPath, cancellationToken).ConfigureAwait(false);
        return await GetOrCreateSilenceWavAsync(format, TimeSpan.FromMilliseconds(durationMs), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string?> GetOrCreateSilenceWavAsync(
        TtsPcmFormat format,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        var durationMs = (int)Math.Clamp(Math.Round(duration.TotalMilliseconds), 0, 10_000);
        if (durationMs <= 0) return null;

        var key = $"{format.AudioFormat}_{format.Channels}_{format.SampleRate}_{format.BitsPerSample}_{durationMs}ms";
        var path = Path.Combine(_directory, key + ".wav");
        if (File.Exists(path) && new FileInfo(path).Length > 44)
            return path;

        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 44)
                return path;

            Directory.CreateDirectory(_directory);
            var bytes = TtsPcmSilence.BuildSilentWav(format, TimeSpan.FromMilliseconds(durationMs));
            if (bytes.Length <= 44) return null;

            var tmp = path + $".tmp-{Guid.NewGuid():N}";
            try
            {
                await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(tmp, path, overwrite: true);
                return path;
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<TtsPcmFormat> DetectFormatAsync(
        string audioPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return TtsPcmFormat.Default;

        try
        {
            var fullPath = Path.GetFullPath(audioPath);
            var fileLength = new FileInfo(fullPath).Length;
            if (FormatCache.TryGetValue(fullPath, out var cached) && cached.Size == fileLength)
                return cached.Format;

            const int initialProbeBytes = 4096;
            const int maxProbeBytes = 65536;
            var buffer = new byte[maxProbeBytes];
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                4096,
                useAsync: true);
            var read = await ReadUpToAsync(stream, buffer, 0, initialProbeBytes, cancellationToken).ConfigureAwait(false);
            if (!TryDetectKnownFormat(buffer.AsSpan(0, read), out var format) && read == initialProbeBytes)
            {
                read += await ReadUpToAsync(stream, buffer, read, maxProbeBytes - read, cancellationToken).ConfigureAwait(false);
                format = TtsPcmSilence.DetectFormatFromBytes(buffer.AsSpan(0, read));
            }

            if (FormatCache.Count > 512)
                FormatCache.Clear();
            FormatCache[fullPath] = (fileLength, format);
            return format;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return TtsPcmFormat.Default;
        }
    }

    private static async Task<int> ReadUpToAsync(
        FileStream stream,
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), cancellationToken)
                .ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static bool TryDetectKnownFormat(ReadOnlySpan<byte> data, out TtsPcmFormat format)
    {
        if (TtsPcmSilence.TryParseWavHeader(data, out format)) return true;
        if (TtsPcmSilence.TryParseMp3Header(data, out format)) return true;
        format = TtsPcmFormat.Default;
        return false;
    }
}
