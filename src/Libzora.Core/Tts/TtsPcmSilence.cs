using System.Buffers.Binary;
using System.Text;

namespace Libzora.Core;

public readonly record struct TtsPcmFormat(
    ushort AudioFormat,
    ushort Channels,
    int SampleRate,
    ushort BitsPerSample)
{
    public const ushort PcmFormatCode = 1;
    public const ushort IeeeFloatFormatCode = 3;

    public static TtsPcmFormat Default { get; } = new(PcmFormatCode, 1, 24000, 16);

    public int BlockAlign => Math.Max(1, Channels * (BitsPerSample / 8));
    public int ByteRate => Math.Max(1, SampleRate * BlockAlign);
}

/// <summary>
/// Parses WAV and MP3 stream headers and generates exact-format silent PCM
/// buffers/RIFF-WAVE payloads so audio pauses never mismatch sample rate,
/// channel count, or bit depth.
/// </summary>
public static class TtsPcmSilence
{
    private static readonly int[] Mpeg1SampleRates = [44100, 48000, 32000];
    private static readonly int[] Mpeg2SampleRates = [22050, 24000, 16000];
    private static readonly int[] Mpeg25SampleRates = [11025, 12000, 8000];

    public static bool TryParseWavHeader(ReadOnlySpan<byte> data, out TtsPcmFormat format)
    {
        format = default;
        if (data.Length < 36) return false;
        if (!data[..4].SequenceEqual("RIFF"u8) || !data[8..12].SequenceEqual("WAVE"u8))
            return false;

        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var chunkId = data.Slice(offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            var payloadOffset = offset + 8;

            if (chunkId.SequenceEqual("fmt "u8))
            {
                if (payloadOffset + 16 > data.Length) return false;
                var audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payloadOffset, 2));
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payloadOffset + 2, 2));
                var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(payloadOffset + 4, 4));
                var bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payloadOffset + 14, 2));

                if (audioFormat == 0xFFFE && chunkSize >= 40 && payloadOffset + 26 <= data.Length)
                {
                    // WAVE_FORMAT_EXTENSIBLE: check SubFormat Data1 (1 = PCM, 3 = IEEE float)
                    var subFormatCode = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(payloadOffset + 24, 2));
                    if (subFormatCode is TtsPcmFormat.PcmFormatCode or TtsPcmFormat.IeeeFloatFormatCode)
                        audioFormat = subFormatCode;
                }

                if (audioFormat is not (TtsPcmFormat.PcmFormatCode or TtsPcmFormat.IeeeFloatFormatCode)
                    || channels is < 1 or > 8
                    || sampleRate is < 8000 or > 192000
                    || bitsPerSample is not (8 or 16 or 24 or 32))
                {
                    return false;
                }

                format = new TtsPcmFormat(audioFormat, channels, sampleRate, bitsPerSample);
                return true;
            }

            if (chunkSize > int.MaxValue - 16) break;
            var padded = (int)chunkSize + ((chunkSize & 1) == 1 ? 1 : 0);
            offset = payloadOffset + padded;
        }

        return false;
    }

    public static bool TryParseMp3Header(ReadOnlySpan<byte> data, out TtsPcmFormat format)
    {
        format = default;
        if (data.Length < 4) return false;

        var offset = 0;
        // Skip optional ID3v2 header
        if (data.Length >= 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            var tagSize = ((data[6] & 0x7F) << 21)
                          | ((data[7] & 0x7F) << 14)
                          | ((data[8] & 0x7F) << 7)
                          | (data[9] & 0x7F);
            offset = Math.Min(data.Length, 10 + tagSize);
        }

        for (var i = offset; i <= data.Length - 4; i++)
        {
            var b0 = data[i];
            var b1 = data[i + 1];
            if (b0 != 0xFF || (b1 & 0xE0) != 0xE0) continue;

            var versionBits = (b1 >> 3) & 0x03;
            var layerBits = (b1 >> 1) & 0x03;
            if (versionBits == 1 || layerBits == 0) continue;

            var b2 = data[i + 2];
            var bitrateIndex = (b2 >> 4) & 0x0F;
            var sampleRateIndex = (b2 >> 2) & 0x03;
            if (bitrateIndex == 0x0F || sampleRateIndex == 3) continue;

            var sampleRate = versionBits switch
            {
                3 => Mpeg1SampleRates[sampleRateIndex],
                2 => Mpeg2SampleRates[sampleRateIndex],
                0 => Mpeg25SampleRates[sampleRateIndex],
                _ => 0,
            };
            if (sampleRate == 0) continue;

            var channelMode = (data[i + 3] >> 6) & 0x03;
            ushort channels = channelMode == 3 ? (ushort)1 : (ushort)2;
            format = new TtsPcmFormat(TtsPcmFormat.PcmFormatCode, channels, sampleRate, 16);
            return true;
        }

        return false;
    }

    public static TtsPcmFormat DetectFormatFromBytes(ReadOnlySpan<byte> data)
    {
        if (TryParseWavHeader(data, out var wav)) return wav;
        if (TryParseMp3Header(data, out var mp3)) return mp3;
        return TtsPcmFormat.Default;
    }

    public static byte[] GenerateSilencePcmBytes(TtsPcmFormat format, TimeSpan duration)
    {
        var normalized = NormalizeFormat(format);
        var clampedMs = Math.Clamp(duration.TotalMilliseconds, 0, 10_000);
        if (clampedMs <= 0) return [];

        var frameCount = (int)Math.Round(normalized.SampleRate * (clampedMs / 1000.0));
        if (frameCount <= 0) return [];

        var byteCount = checked(frameCount * normalized.BlockAlign);
        var bytes = new byte[byteCount];
        if (normalized.AudioFormat == TtsPcmFormat.PcmFormatCode && normalized.BitsPerSample == 8)
            Array.Fill(bytes, (byte)0x80);
        return bytes;
    }

    public static byte[] BuildSilentWav(TtsPcmFormat format, TimeSpan duration)
    {
        var normalized = NormalizeFormat(format);
        var pcm = GenerateSilencePcmBytes(normalized, duration);
        var dataLength = pcm.Length;
        using var stream = new MemoryStream(44 + dataLength);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write(normalized.AudioFormat);
        writer.Write(normalized.Channels);
        writer.Write(normalized.SampleRate);
        writer.Write(normalized.ByteRate);
        writer.Write((ushort)normalized.BlockAlign);
        writer.Write(normalized.BitsPerSample);
        writer.Write("data"u8);
        writer.Write(dataLength);
        if (pcm.Length > 0) writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }

    private static TtsPcmFormat NormalizeFormat(TtsPcmFormat format)
    {
        var audioFormat = format.AudioFormat is TtsPcmFormat.PcmFormatCode or TtsPcmFormat.IeeeFloatFormatCode
            ? format.AudioFormat
            : TtsPcmFormat.PcmFormatCode;
        var channels = format.Channels is >= 1 and <= 8 ? format.Channels : (ushort)1;
        var sampleRate = format.SampleRate is >= 8000 and <= 192000 ? format.SampleRate : 24000;
        var bits = format.BitsPerSample is 8 or 16 or 24 or 32 ? format.BitsPerSample : (ushort)16;
        return new TtsPcmFormat(audioFormat, channels, sampleRate, bits);
    }
}
