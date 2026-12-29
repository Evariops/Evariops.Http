using System.Buffers.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http3;

/// <summary>The headers of responses over HTTP/3: from the table of the protocol where it has them, and in full otherwise.</summary>
internal static class QpackEncoder
{
    private const int Status = 24, ContentLength = 4, Date = 6, ContentType = 44;

    /// <summary>The bytes that <see cref="Write"/> takes at most, with a type of <paramref name="contentType"/> bytes.</summary>
    public static int MostBytes(int contentType) => 96 + contentType;

    /// <summary>The beginning of a block. Other fields may follow (<see cref="WriteField"/>).</summary>
    public static int Write(Span<byte> span, int status, ReadOnlySpan<byte> contentType, long length)
    {
        span[0] = span[1] = 0; // it needs nothing of a table of the client's
        int at = WriteStatus(span, 2, status);
        byte[] date = Clock.Now.Date;
        span[at] = 0x50 | Date;
        span[at + 1] = (byte)date.Length;
        date.CopyTo(span[(at + 2)..]);
        at += 2 + date.Length;
        if (!contentType.IsEmpty)
            at = WriteType(span, at, contentType);
        if (length == 0)
        {
            span[at++] = 0xC0 | ContentLength;
        }
        else if (length > 0)
        {
            span[at] = 0x50 | ContentLength;
            Utf8Formatter.TryFormat(length, span[(at + 2)..], out int digits);
            span[at + 1] = (byte)digits;
            at += 2 + digits;
        }

        return at;
    }

    private static int WriteStatus(Span<byte> span, int at, int status)
    {
        int index = status switch
        {
            200 => 25,
            304 => 26,
            404 => 27,
            503 => 28,
            204 => 64,
            206 => 65,
            302 => 66,
            400 => 67,
            403 => 68,
            421 => 69,
            425 => 70,
            500 => 71,
            _ => -1,
        };
        if (index >= 0)
            return WriteIndex(span, at, index);
        span[at++] = 0x5F;
        span[at++] = Status - 15;
        span[at++] = 3;
        span[at++] = (byte)('0' + status / 100);
        span[at++] = (byte)('0' + status / 10 % 10);
        span[at++] = (byte)('0' + status % 10);
        return at;
    }

    private static int WriteType(Span<byte> span, int at, ReadOnlySpan<byte> type)
    {
        int index = type.Length switch
        {
            8 when type.SequenceEqual("text/css"u8) => 51,
            9 when type.SequenceEqual("image/png"u8) => 50,
            9 when type.SequenceEqual("image/gif"u8) => 48,
            10 when type.SequenceEqual("text/plain"u8) => 53,
            10 when type.SequenceEqual("image/jpeg"u8) => 49,
            16 when type.SequenceEqual("application/json"u8) => 46,
            22 when type.SequenceEqual("application/javascript"u8) => 45,
            24 when type.SequenceEqual("text/html; charset=utf-8"u8) => 52,
            24 when type.SequenceEqual("text/plain;charset=utf-8"u8) => 54,
            _ => -1,
        };
        if (index >= 0)
            return WriteIndex(span, at, index);
        span[at] = 0x5F;
        span[at + 1] = ContentType - 15;
        at = WriteRest(span, at + 2, 0, 0x7F, type.Length);
        type.CopyTo(span[at..]);
        return at + type.Length;
    }

    /// <summary>One more field, in full.</summary>
    public static int WriteField(Span<byte> span, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        int at = WriteRest(span, 0, 0x20, 0x07, name.Length);
        name.CopyTo(span[at..]);
        at = WriteRest(span, at + name.Length, 0, 0x7F, value.Length);
        value.CopyTo(span[at..]);
        return at + value.Length;
    }

    private static int WriteIndex(Span<byte> span, int at, int index) => WriteRest(span, at, 0xC0, 0x3F, index);

    /// <summary>An integer behind the first bits of its byte.</summary>
    private static int WriteRest(Span<byte> span, int at, int first, int mask, int value)
    {
        if (value < mask)
        {
            span[at] = (byte)(first | value);
            return at + 1;
        }

        span[at++] = (byte)(first | mask);
        for (value -= mask; value >= 0x80; value >>= 7)
            span[at++] = (byte)(value | 0x80);
        span[at] = (byte)value;
        return at + 1;
    }
}
