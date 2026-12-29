using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Libzora.Layout;

/// <summary>
/// PNG has no native subsampled decode in SKCodec. Inflate non-interlaced images once,
/// keeping only two filter rows and the requested BGRA preview (never a source bitmap).
/// Unsupported or malformed input returns null. The caller owns the resulting bitmap.
/// </summary>
public static class SampledPngDecoder
{
    private const int MaxTargetSide = 8192;
    private const int MaxTargetPixels = 16 * 1024 * 1024;
    private const int MaxSourceSide = 131072;
    private const int MaxSourcePixels = 128 * 1024 * 1024;
    private const int MaxEncodedBytes = 256 * 1024 * 1024;
    private const int MaxInflatedBytes = 512 * 1024 * 1024;

    public static SKBitmap? TryDecode(string path, int maxDimension, CancellationToken cancellationToken = default)
        => TryDecodeFile(path, maxDimension, 0, 0, 0, 0, cancellationToken);

    /// <summary>Samples the full width of source rows [startRow, endRowExclusive) into an exact target.</summary>
    public static SKBitmap? TryDecode(string path, int width, int height, int startRow, int endRowExclusive,
        CancellationToken cancellationToken = default)
        => TryDecodeFile(path, 0, width, height, startRow, endRowExclusive, cancellationToken);

    private static SKBitmap? TryDecodeFile(string path, int maxDimension, int width, int height,
        int startRow, int endRowExclusive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var stream = File.OpenRead(path);
            return Decode(stream, maxDimension, width, height, startRow, endRowExclusive, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static SKBitmap? Decode(Stream stream, int maxDimension, int width, int height,
        int startRow, int endRowExclusive, CancellationToken token)
    {
        if (stream.Length is < 57 or > MaxEncodedBytes) return null;
        Span<byte> header = stackalloc byte[33];
        stream.ReadExactly(header);
        if (header[0] != 0x89 || !header[1..16].SequenceEqual("PNG\r\n\u001a\n\0\0\0\rIHDR"u8)) return null;
        if (~UpdateCrc(uint.MaxValue, header[12..29]) != BinaryPrimitives.ReadUInt32BigEndian(header[29..])) return null;
        var sourceWidth = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
        var sourceHeight = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        if (sourceWidth is <= 0 or > MaxSourceSide || sourceHeight is <= 0 or > MaxSourceSide
            || (long)sourceWidth * sourceHeight > MaxSourcePixels || header[26] != 0 || header[27] != 0 || header[28] != 0)
            return null;
        var depth = header[24];
        var color = header[25];
        var channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || depth is not (1 or 2 or 4 or 8 or 16) || (depth < 8 && channels != 1)
            || (color == 3 && depth == 16)) return null;
        int rowBytes = (sourceWidth * channels * depth + 7) / 8;
        if ((long)(rowBytes + 1) * sourceHeight > MaxInflatedBytes) return null;
        if (maxDimension > 0)
        {
            var scale = Math.Min(1d, (double)maxDimension / Math.Max(sourceWidth, sourceHeight));
            width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            height = Math.Max(1, (int)Math.Round(sourceHeight * scale));
            endRowExclusive = sourceHeight;
        }
        if (width is <= 0 or > MaxTargetSide || height is <= 0 or > MaxTargetSide || width * height > MaxTargetPixels
            || startRow < 0 || endRowExclusive <= startRow || endRowExclusive > sourceHeight) return null;

        using var data = new ImageDataStream(stream, token);
        data.ReadMetadata();
        var format = new PixelFormat(depth, color, Math.Max(1, channels * depth / 8), data.Palette, data.Transparency);
        if (!format.Valid) return null;
        using var inflate = new ZLibStream(data, CompressionMode.Decompress, leaveOpen: true);
        var row = new byte[rowBytes + 1];
        var prior = new byte[row.Length];
        var current = -1;
        void AdvanceTo(int y)
        {
            while (current < y)
            {
                token.ThrowIfCancellationRequested();
                (prior, row) = (row, prior);
                inflate.ReadExactly(row);
                Unfilter(row[0], row.AsSpan(1), prior.AsSpan(1), format.Stride);
                current++;
            }
        }

        var columns = new Sample[width];
        for (int x = 0; x < width; x++) columns[x] = Sample.At(x, width, sourceWidth);
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            var target = MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan());
            for (int y = 0; y < height; y++)
            {
                var vertical = Sample.At(y, height, endRowExclusive - startRow);
                AdvanceTo(startRow + vertical.Second);
                var a = vertical.Weight == 0 ? row.AsSpan(1) : prior.AsSpan(1);
                var b = row.AsSpan(1);
                var output = target.Slice(y * width, width);
                for (int x = 0; x < width; x++)
                {
                    var top = format.SampleRow(a, columns[x]);
                    output[x] = vertical.Weight == 0 ? top : Blend(top, format.SampleRow(b, columns[x]), vertical.Weight);
                }
            }
            // A strip can stop early. A full preview must have exactly the declared rows,
            // a valid zlib checksum and a complete final IDAT/IEND before it may be cached.
            if (endRowExclusive == sourceHeight)
            {
                AdvanceTo(sourceHeight - 1);
                if (inflate.ReadByte() != -1) throw new InvalidDataException();
                data.Finish();
            }
            bitmap.NotifyPixelsChanged();
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private readonly record struct Sample(int First, int Second, uint Weight)
    {
        public static Sample At(int index, int targetSize, int sourceSize)
        {
            var center = Math.Clamp((index + .5) * sourceSize / targetSize - .5, 0, sourceSize - 1);
            var first = (int)center;
            var weight = (uint)((center - first) * 256);
            return new Sample(first, weight == 0 ? first : first + 1, weight);
        }
    }

    // Blend independent pairs of premultiplied channels with eight fractional bits.
    private static uint Blend(uint a, uint b, uint weight)
    {
        const uint mask = 0x00ff00ff;
        var rb = (a & mask) * (256 - weight) + (b & mask) * weight;
        var ga = ((a >> 8) & mask) * (256 - weight) + ((b >> 8) & mask) * weight;
        return ((rb >> 8) & mask) | (ga & ~mask);
    }

    private readonly record struct PixelFormat(int Depth, int Color, int Stride, byte[] Palette, byte[] Transparency)
    {
        public bool Valid => Color switch
        {
            0 => Transparency.Length is 0 or 2,
            2 => Transparency.Length is 0 or 6,
            3 => Palette.Length > 0 && Palette.Length / 3 <= 1 << Depth && Transparency.Length <= Palette.Length / 3,
            _ => Transparency.Length == 0
        };

        public uint SampleRow(ReadOnlySpan<byte> row, Sample column)
        {
            var a = Pixel(row, column.First);
            return column.Weight == 0 ? a : Blend(a, Pixel(row, column.Second), column.Weight);
        }

        private uint Pixel(ReadOnlySpan<byte> row, int x)
        {
            if (Color is 0 or 3)
            {
                var value = Depth == 16 ? BinaryPrimitives.ReadUInt16BigEndian(row[(2 * x)..])
                    : (row[x * Depth / 8] >> (8 - Depth - x * Depth % 8)) & ((1 << Depth) - 1);
                if (Color == 3)
                {
                    var offset = value * 3;
                    if (offset + 2 >= Palette.Length) throw new InvalidDataException();
                    return Pack(Palette[offset], Palette[offset + 1], Palette[offset + 2],
                        value < Transparency.Length ? Transparency[value] : 255);
                }
                if (Transparency.Length == 2 && value == BinaryPrimitives.ReadUInt16BigEndian(Transparency)) return 0;
                var gray = Depth == 16 ? value >> 8 : value * 255 / ((1 << Depth) - 1);
                return 0xff000000 | (uint)gray * 0x010101;
            }
            int i = x * Stride, step = Depth / 8;
            if (Color == 4) return Pack(row[i], row[i], row[i], row[i + step]);
            if (Transparency.Length == 6 && (Depth == 16 ? row.Slice(i, 6).SequenceEqual(Transparency)
                : row[i] == Transparency[1] && row[i + 1] == Transparency[3] && row[i + 2] == Transparency[5])) return 0;
            return Pack(row[i], row[i + step], row[i + 2 * step], Color == 6 ? row[i + 3 * step] : 255);
        }

        private static uint Pack(int r, int g, int b, int a)
        {
            if (a != 255)
            {
                r = (r * a + 127) / 255;
                g = (g * a + 127) / 255;
                b = (b * a + 127) / 255;
            }
            return (uint)((a << 24) | (r << 16) | (g << 8) | b);
        }
    }

    private static void Unfilter(int filter, Span<byte> row, ReadOnlySpan<byte> prior, int stride)
    {
        switch (filter)
        {
            case 0: return;
            case 1:
                for (int i = stride; i < row.Length; i++) row[i] += row[i - stride];
                return;
            case 2:
                int p = 0;
                for (; p <= row.Length - Vector<byte>.Count; p += Vector<byte>.Count)
                    (new Vector<byte>(row[p..]) + new Vector<byte>(prior[p..])).CopyTo(row[p..]);
                for (; p < row.Length; p++) row[p] += prior[p];
                return;
            case 3:
                for (int i = 0; i < row.Length; i++) row[i] += (byte)(((i < stride ? 0 : row[i - stride]) + prior[i]) >> 1);
                return;
            case 4:
                for (int i = 0; i < stride; i++) row[i] += prior[i];
                for (int i = stride; i < row.Length; i++)
                {
                    int a = row[i - stride], b = prior[i], c = prior[i - stride];
                    int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
                    row[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                return;
            default: throw new InvalidDataException();
        }
    }

    // Feed only consecutive IDAT payloads to zlib. No allocation depends on a chunk length.
    private sealed class ImageDataStream(Stream input, CancellationToken token) : Stream
    {
        private int _chunks;
        private int _remaining;
        private uint _type;
        private uint _crc;
        private const uint Idat = 0x49444154, Iend = 0x49454e44, Plte = 0x504c5445, Trns = 0x74524e53;
        public byte[] Palette { get; private set; } = [];
        public byte[] Transparency { get; private set; } = [];

        private void Next()
        {
            token.ThrowIfCancellationRequested();
            if (++_chunks > 65536) throw new InvalidDataException();
            Span<byte> chunk = stackalloc byte[8];
            input.ReadExactly(chunk);
            _remaining = BinaryPrimitives.ReadInt32BigEndian(chunk);
            if (_remaining < 0 || _remaining > input.Length - input.Position - 4) throw new InvalidDataException();
            _type = BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
            _crc = UpdateCrc(uint.MaxValue, chunk[4..]);
        }

        private void CheckCrc()
        {
            Span<byte> crc = stackalloc byte[4];
            input.ReadExactly(crc);
            if (~_crc != BinaryPrimitives.ReadUInt32BigEndian(crc)) throw new InvalidDataException();
        }

        private void SkipAncillary()
        {
            if ((_type & 0x20000000) == 0) throw new InvalidDataException();
            input.Seek(_remaining + 4, SeekOrigin.Current);
        }

        public void ReadMetadata()
        {
            Next();
            while (_type != Idat)
            {
                if (_type is Plte or Trns)
                {
                    if (_type == Plte ? _remaining is < 3 or > 768 || _remaining % 3 != 0 || Palette.Length > 0
                        : _remaining is < 1 or > 256 || Transparency.Length > 0) throw new InvalidDataException();
                    var value = new byte[_remaining];
                    input.ReadExactly(value);
                    _crc = UpdateCrc(_crc, value);
                    CheckCrc();
                    if (_type == Plte) Palette = value;
                    else Transparency = value;
                }
                else SkipAncillary();
                Next();
            }
        }

        public override int Read(Span<byte> buffer)
        {
            while (_type == Idat && _remaining == 0)
            {
                CheckCrc();
                Next();
            }
            if (_type != Idat) return 0;
            var block = buffer[..Math.Min(buffer.Length, _remaining)];
            input.ReadExactly(block);
            _crc = UpdateCrc(_crc, block);
            _remaining -= block.Length;
            return block.Length;
        }

        public void Finish()
        {
            if (Read(stackalloc byte[1]) != 0) throw new InvalidDataException();
            while (_type != Iend)
            {
                SkipAncillary();
                Next();
            }
            if (_remaining != 0) throw new InvalidDataException();
            CheckCrc();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly uint[] CrcTable = BuildCrcTable();
    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i;
            for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ (0xedb88320u * (value & 1));
            table[i] = value;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) crc = (crc >> 8) ^ CrcTable[(crc ^ b) & 255];
        return crc;
    }
}
