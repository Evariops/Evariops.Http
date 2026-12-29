using System.Numerics;

namespace Evariops.Http.Quic;

/// <summary>The numbers of packets, of which only the last bytes are sent (RFC 9000, 17.1).</summary>
internal static class PacketNumber
{
    /// <summary>Before any packet has come, or was heard of.</summary>
    public const long None = -1;

    public const int MostBytes = 4;

    /// <summary>
    /// How many bytes tell a packet from all those that the client may still be waiting for: twice as many numbers as there are since the last that it acknowledged. It is
    /// 5 when more are under way than numbers can tell apart: none may be sent then.
    /// </summary>
    public static int LengthOf(long number, long acknowledged) => (BitOperations.Log2((ulong)(number - acknowledged)) + (BitOperations.IsPow2(number - acknowledged) ? 0 : 1) + 1 + 7) / 8;

    public static void Write(Span<byte> to, long number)
    {
        for (int i = to.Length - 1; i >= 0; i--, number >>= 8)
            to[i] = (byte)number;
    }

    /// <summary>The number whose last bytes are these, and that is the nearest to the one behind the largest that has come.</summary>
    public static long Restore(ReadOnlySpan<byte> bytes, long largest)
    {
        long sent = 0;
        foreach (byte one in bytes)
            sent = (sent << 8) | one;
        long window = 1L << (8 * bytes.Length), expected = largest + 1, number = (expected & -window) | sent;
        if (number <= expected - window / 2 && number < (1L << 62) - window)
            return number + window;
        return number > expected + window / 2 && number >= window ? number - window : number;
    }
}
