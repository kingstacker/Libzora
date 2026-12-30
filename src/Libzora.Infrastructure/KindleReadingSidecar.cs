using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Libzora.Infrastructure;

/// <summary>
/// Supported Scribe reader states. Only the final LPR field and its timestamp may change.
/// Never reinterpret a PDF section ID or MOBI layout descriptor as an AZW3 offset.
/// </summary>
internal sealed record KindleReadingSidecar(long Position, DateTimeOffset UpdatedAt,
    long Milliseconds, long Words, int LengthOffset)
{
    private bool IsMobi { get; init; }
    internal string? PdfLocator { get; private init; }
    internal bool ImportOnly => IsMobi && MobiId.GetValueOrDefault() == 0;
    internal uint? MobiId { get; private init; }
    private static ReadOnlySpan<byte> Header =>
        [0, 0, 0, 0, 0, 0x1a, 0xb1, 0x26, 2, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 0];
    private static ReadOnlySpan<byte> Timer => "\0\0\vtimer.model"u8;
    private static ReadOnlySpan<byte> Last => "\0\0\u0003lpr\u0007\u0002\u0003"u8;
    private static ReadOnlySpan<byte> Furthest => "\0\0\u0003fpr\u0003"u8;
    private static ReadOnlySpan<byte> History => "\0\0\u0012page.history.store"u8;

    private static bool TryLast(ReadOnlySpan<byte> data, byte fields, out int offset, out DateTimeOffset timestamp)
    {
        timestamp = default;
        offset = 0;
        if (data.Length is < 100 or > 1_048_576 || !data.StartsWith(Header) || data[Header.Length] != fields) return false;
        var index = data.IndexOf(Last);
        if (index < 2 || data[index - 2] != 0xff || data[index - 1] != 0xfe || data.LastIndexOf(Last) != index) return false;
        offset = index + Last.Length;
        var tail = data[offset..];
        if (tail.Length is < 14 or > 4109 || tail[0] != 0 || BinaryPrimitives.ReadUInt16BigEndian(tail[1..]) != tail.Length - 13
            || tail[^10] != 2 || tail[^1] != 0xff) return false;
        var value = BinaryPrimitives.ReadInt64BigEndian(tail[^9..]);
        if (value is < 0 or > 253402300799999L) return false;
        timestamp = DateTimeOffset.FromUnixTimeMilliseconds(value);
        return true;
    }

    private static bool DecimalValue(ReadOnlySpan<byte> digits, out int value)
    {
        value = 0;
        return digits.Length is > 0 and <= 10 && !digits.ContainsAnyExceptInRange((byte)'0', (byte)'9')
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    public static KindleReadingSidecar? Parse(ReadOnlySpan<byte> data, bool mobi = false)
    {
        if (!TryLast(data, 5, out var offset, out var timestamp)) return null;
        var first = data[(Header.Length + 1)..];
        if (first[0] != 0xfe || !first[1..].StartsWith(Timer)) return null;
        var timer = first[(1 + Timer.Length)..];
        if (timer[0] != 2 || timer[9] != 2 || timer[18] != 2 || timer[27] != 4 || timer[36] != 0xfe) return null;
        var ms = BinaryPrimitives.ReadInt64BigEndian(timer[10..]);
        var words = BinaryPrimitives.ReadInt64BigEndian(timer[19..]);
        if (ms is < 0 or > 3_155_760_000_000L || words is < 0 or > 1_000_000_000_000L) return null;
        var fields = data[..(offset - Last.Length)];
        var average = fields.IndexOf("\0\0\u0018timer.average.calculator"u8);
        var furthest = fields.IndexOf(Furthest);
        var info = fields.IndexOf("\0\0\u000fbook.info.store"u8);
        var history = fields.IndexOf(History);
        if (average < Header.Length + Timer.Length + 39 || furthest <= average || info <= furthest || history <= info) return null;
        var text = data[(offset + 3)..^10];
        uint? mobiId = null;
        if (mobi && text.IndexOf((byte)':') is > 0 and var split)
        {
            // MOBI6: byte position : layout fields : Base64 DATA/EBAR. Validate its
            // embedded Palm identifier before importing; do not synthesize layout data.
            var suffix = text[(split + 1)..];
            var firstColon = suffix.IndexOf((byte)':');
            if (firstColon <= 0 || !DecimalValue(suffix[..firstColon], out _)) return null;
            suffix = suffix[(firstColon + 1)..];
            var secondColon = suffix.IndexOf((byte)':');
            if (secondColon <= 0 || !DecimalValue(suffix[..secondColon], out _)) return null;
            Span<byte> decoded = stackalloc byte[96];
            if (!Convert.TryFromBase64String(Encoding.ASCII.GetString(suffix[(secondColon + 1)..]), decoded, out var count)
                || count != decoded.Length || !decoded.StartsWith("DATA\0\0\0XEBAR"u8)
                || !decoded[20..].StartsWith("EBVS\0\0\0\u0004"u8)) return null;
            mobiId = BinaryPrimitives.ReadUInt32BigEndian(decoded[28..]);
            text = text[..split];
        }
        if (!DecimalValue(text, out var position)) return null;
        return new(position, timestamp, ms, words, offset) { IsMobi = mobi, MobiId = mobiId };
    }

    public static KindleReadingSidecar? ParsePdf(ReadOnlySpan<byte> data)
    {
        if (!TryLast(data, 3, out var offset, out var timestamp)) return null;
        var fields = data[(Header.Length + 1)..(offset - Last.Length)];
        if (fields[0] != 0xfe || !fields[1..].StartsWith(Furthest) || fields.IndexOf(History) <= Furthest.Length) return null;
        var point = data[(offset + 3)..^10];
        // YJ fixed-layout position: 9-byte section locator, then a packed short position.
        // Only accept the page-start encoding observed on USB PDFs. Never edit book.kdf.
        if (point.Length < 14 || point[12] != ':' || !DecimalValue(point[13..], out var packed)
            || (packed & 0xffff) != 2) return null;
        var locator = Encoding.ASCII.GetString(point[..12]);
        if (!ValidPdfLocator(locator)) return null;
        return new((packed >> 16) + 1, timestamp, 0, 0, offset) { PdfLocator = locator };
    }

    internal static bool ValidPdfLocator(string? text)
    {
        Span<byte> bytes = stackalloc byte[9];
        return text is { Length: 12 } && Convert.TryFromBase64String(text, bytes, out var count)
            && count == bytes.Length && bytes[0] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(bytes[1..]) != 0
            && BinaryPrimitives.ReadUInt32LittleEndian(bytes[5..]) == 0;
    }

    internal static bool IsPdfPositionUpdate(byte[] original, byte[] replacement)
    {
        var before = ParsePdf(original);
        var after = ParsePdf(replacement);
        return before is not null && after is not null && before.Position != after.Position
            && before.PdfLocator != after.PdfLocator && before.LengthOffset == after.LengthOffset
            && original.AsSpan(0, before.LengthOffset).SequenceEqual(replacement.AsSpan(0, after.LengthOffset));
    }

    public byte[] ReplacePosition(ReadOnlySpan<byte> original, long position, DateTimeOffset updatedAt,
        bool confirmed = false, string? pdfLocator = null)
    {
        // Three-way reconciliation has independently proved that the desktop point won.
        // A Kindle clock ahead of the computer must not force a wait or defeat that decision.
        if (confirmed && (updatedAt.ToUnixTimeMilliseconds() <= UpdatedAt.ToUnixTimeMilliseconds()
            || updatedAt > DateTimeOffset.UtcNow))
            updatedAt = DateTimeOffset.UtcNow;
        if (ImportOnly || position is < 0 or > int.MaxValue || updatedAt < DateTimeOffset.UnixEpoch
            || !confirmed && updatedAt.ToUnixTimeMilliseconds() <= UpdatedAt.ToUnixTimeMilliseconds())
            throw new InvalidDataException();

        byte[] point;
        if (PdfLocator is not null)
        {
            if (ParsePdf(original) != this || !ValidPdfLocator(pdfLocator) || pdfLocator == PdfLocator
                || position is < 1 or > 32768 || position == Position) throw new InvalidDataException();
            var packed = ((position - 1) << 16) | 2;
            point = Encoding.ASCII.GetBytes(pdfLocator + ":" + packed.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            if (pdfLocator is not null || Parse(original, IsMobi) != this) throw new InvalidDataException();
            var digits = Encoding.ASCII.GetBytes(position.ToString(CultureInfo.InvariantCulture));
            var previous = original[(LengthOffset + 3)..^10];
            // MOBI6 owns the entire suffix, including line breaks in its Base64 descriptor.
            // Do not decode/re-encode it or modify any device layout or timer data.
            point = IsMobi ? [.. digits, .. previous[previous.IndexOf((byte)':')..]] : digits;
        }
        if (point.Length > 4096) throw new InvalidDataException();
        var result = new byte[LengthOffset + 13 + point.Length];
        original[..LengthOffset].CopyTo(result);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(LengthOffset + 1), (ushort)point.Length);
        point.CopyTo(result, LengthOffset + 3);
        result[^10] = 2;
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(^9), updatedAt.ToUnixTimeMilliseconds());
        result[^1] = 0xff;
        return result;
    }
}
