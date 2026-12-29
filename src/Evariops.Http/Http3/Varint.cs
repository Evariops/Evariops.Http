namespace Evariops.Http.Http3;

/// <summary>The integers of QUIC and HTTP/3, of 1, 2, 4 or 8 bytes: the first two bits tell which (RFC 9000, 16).</summary>
internal static class Varint
{
    public const int MostBytes = 8;

    /// <summary>False: more bytes are needed.</summary>
    public static bool TryRead(ReadOnlySpan<byte> from, out long value, out int size)
    {
        value = 0;
        size = 0;
        if (from.IsEmpty)
            return false;
        size = 1 << (from[0] >> 6);
        if (from.Length < size)
            return false;
        value = from[0] & 0x3F;
        for (int i = 1; i < size; i++)
            value = (value << 8) | from[i];
        return true;
    }

    /// <summary>Writes one in as few bytes as it takes, and gives how many.</summary>
    public static int Write(Span<byte> to, long value)
    {
        int log = value < 1 << 6 ? 0 : value < 1 << 14 ? 1 : value < 1 << 30 ? 2 : 3, size = 1 << log;
        for (int i = size - 1; i >= 0; i--, value >>= 8)
            to[i] = (byte)value;
        to[0] |= (byte)(log << 6);
        return size;
    }
}
