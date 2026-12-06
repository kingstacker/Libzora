#if DEBUG
using System.Diagnostics;
using System.Globalization;
using Foundation;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.iOSHead;

/// <summary>Opt-in local simulator timing fixture; no network, credentials or reader text in logs.</summary>
internal static class IOSTtsBufferDiagnostics
{
    public static bool Enabled => NSProcessInfo.ProcessInfo.Arguments.Contains("--libzora-test-tts-buffer");
    private static readonly object Gate = new();
    private static long _requestTicks;
    private static long _endTicks;
    private static int _played;
    private static string MetricsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tts-buffer-metrics.log");

    public static void Request()
    {
        if (!Enabled) return;
        lock (Gate)
        {
            _requestTicks = Stopwatch.GetTimestamp();
            _endTicks = 0;
            _played = 0;
            File.WriteAllText(MetricsPath, "fixture=synthetic-delay tone-duration-ms=800 concurrency=2\n");
        }
    }

    public static void AudioStarted()
    {
        if (!Enabled) return;
        lock (Gate)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_requestTicks, now).TotalMilliseconds;
            var gap = _endTicks == 0 ? 0 : Stopwatch.GetElapsedTime(_endTicks, now).TotalMilliseconds;
            File.AppendAllText(MetricsPath, string.Create(CultureInfo.InvariantCulture,
                $"start segment={++_played} click-ms={elapsed:F1} gap-ms={gap:F1} unix-ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\n"));
        }
    }

    public static void Failure(string stage)
    {
        if (Enabled) lock (Gate) File.AppendAllText(MetricsPath, "failure stage=" + stage + "\n");
    }

    public static void AudioEnded()
    {
        if (!Enabled) return;
        lock (Gate) _endTicks = Stopwatch.GetTimestamp();
    }

    public sealed class Engine : ITtsEngine
    {
        private int _requests;
        public string Id => FishAudioTtsEngine.ProviderId;
        public bool IsAvailable => true;
        public Task<TtsAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TtsAvailability(true, "local timing fixture"));
        public Task<IReadOnlyList<TtsVoiceInfo>> GetVoicesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TtsVoiceInfo>>([]);
        public async Task<TtsResult> SynthesizeAsync(string text, TtsOptions options, CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref _requests) - 1;
            var delay = index switch { 0 => 350, 1 => 1600, 2 => 650, 3 => 1400, _ => 900 };
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            var path = Path.Combine(Path.GetTempPath(), $"tts-buffer-fixture-{Guid.NewGuid():N}.wav");
            // A short tone with no leading/trailing silence, decoded by the
            // actual AVAudioPlayer even when the shared cache uses an MP3 suffix.
            const int sampleRate = 16000;
            const int samples = sampleRate * 8 / 10;
            using var bytes = new MemoryStream();
            using (var writer = new BinaryWriter(bytes, System.Text.Encoding.ASCII, leaveOpen: true))
            {
                writer.Write("RIFF"u8); writer.Write(36 + samples * 2); writer.Write("WAVEfmt "u8);
                writer.Write(16); writer.Write((short)1); writer.Write((short)1);
                writer.Write(sampleRate); writer.Write(sampleRate * 2); writer.Write((short)2); writer.Write((short)16);
                writer.Write("data"u8); writer.Write(samples * 2);
                for (var sample = 0; sample < samples; sample++)
                    writer.Write((short)(Math.Sin(2 * Math.PI * 440 * sample / sampleRate) * 1800));
            }
            await File.WriteAllBytesAsync(path, bytes.ToArray(), cancellationToken).ConfigureAwait(false);
            return TtsResult.Success(path);
        }
        public void Dispose() { }
    }
}
#endif
