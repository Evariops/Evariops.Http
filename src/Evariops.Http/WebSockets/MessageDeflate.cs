using System.Buffers;
using System.Buffers.Text;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;
using ManagedCompressions.Zlib;

namespace Evariops.Http.WebSockets;

/// <summary>
/// The compression of messages (RFC 7692). Each is compressed by itself, in both directions, which the RFC lets a server ask for: what a connection would
/// keep between two of them, some hundreds of KiB, is that of whoever compresses one, and one that waits holds none of it.
/// </summary>
internal static class MessageDeflate
{
    /// <summary>Below, a message is not made smaller, or not by much.</summary>
    public const int Least = 128;

    private const int LargestWindow = 15, SmallestWindow = 9; // 8 is one that zlib itself does not write

    /// <summary>By their window.</summary>
    private static readonly Spare<ZlibStreamEncoder>[] s_encoders =
        [.. Enumerable.Range(0, LargestWindow + 1).Select(static window => new Spare<ZlibStreamEncoder>(() => new ZlibStreamEncoder(level: 1, ZlibFormat.Deflate, window), most: 2))];

    private static readonly Spare<ZlibStreamDecoder> s_decoders = new(static () => new ZlibStreamDecoder(ZlibFormat.Deflate), most: 2);

    /// <summary>What a flush ends with, and is not sent (RFC 7692, 7.2.1).</summary>
    private static ReadOnlySpan<byte> Tail => [0, 0, 0xFF, 0xFF];

    // ---- What is agreed on (7.1) -------------------------------------------------------------------------------

    /// <summary>The first offer of the client that can be taken. The window that it lets the server use, or 0: none can, and nothing is compressed.</summary>
    public static int Negotiate(ExchangeCore exchange)
    {
        for (int i = 0; i < exchange.Request.HeaderCount; i++)
        {
            exchange.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> offers);
            if (!Ascii.EqualsIgnoreCase(name, "sec-websocket-extensions"u8))
                continue;
            while (!offers.IsEmpty)
            {
                int comma = offers.IndexOf((byte)',');
                int window = WindowOf(comma < 0 ? offers : offers[..comma]);
                if (window != 0)
                    return window;
                offers = comma < 0 ? default : offers[(comma + 1)..];
            }
        }

        return 0;
    }

    /// <summary>What the server answers.</summary>
    public static int WriteAnswer(Span<byte> span, int window)
    {
        "permessage-deflate; server_no_context_takeover; client_no_context_takeover"u8.CopyTo(span);
        int at = 74;
        if (window == LargestWindow)
            return at;
        "; server_max_window_bits="u8.CopyTo(span[at..]);
        at += 25;
        Utf8Formatter.TryFormat(window, span[at..], out int digits);
        return at + digits;
    }

    public const int MostAnswer = 101;

    /// <summary>An offer that has anything unknown, twice or out of its bounds is not taken (7.1).</summary>
    private static int WindowOf(ReadOnlySpan<byte> offer)
    {
        int window = LargestWindow, seen = 0;
        for (int part = 0; ; part++)
        {
            int end = offer.IndexOf((byte)';');
            ReadOnlySpan<byte> one = Grammar.Trim(end < 0 ? offer : offer[..end]);
            if (part == 0)
            {
                if (!Ascii.EqualsIgnoreCase(one, "permessage-deflate"u8))
                    return 0;
            }
            else
            {
                int equals = one.IndexOf((byte)'=');
                ReadOnlySpan<byte> name = Grammar.Trim(equals < 0 ? one : one[..equals]), value = equals < 0 ? default : Grammar.Trim(Grammar.Trim(one[(equals + 1)..]).Trim((byte)'"'));
                int bits = 0;
                bool isNumber = equals >= 0 && value.Length is 1 or 2 && value[0] != '0' && Utf8Parser.TryParse(value, out bits, out int used) && used == value.Length && bits is >= 8 and <= 15;
                int which = Ascii.EqualsIgnoreCase(name, "server_no_context_takeover"u8) && equals < 0 ? 1
                    : Ascii.EqualsIgnoreCase(name, "client_no_context_takeover"u8) && equals < 0 ? 2
                    : Ascii.EqualsIgnoreCase(name, "client_max_window_bits"u8) && (equals < 0 || isNumber) ? 4
                    : Ascii.EqualsIgnoreCase(name, "server_max_window_bits"u8) && isNumber ? 8 : 0;
                if (which == 0 || (seen & which) != 0)
                    return 0;
                seen |= which;
                if (which == 8)
                    window = bits;
            }

            if (end < 0)
                return window >= SmallestWindow ? window : 0;
            offer = offer[(end + 1)..];
        }
    }

    // ---- The messages (7.2) ------------------------------------------------------------------------------------

    /// <summary>Compresses a message. False, and nothing is written, when it would not be smaller.</summary>
    public static bool TryCompress(ReadOnlySpan<byte> message, int window, PooledBuffer into)
    {
        ZlibStreamEncoder encoder = s_encoders[window].Take();
        encoder.Reset(); // of what whoever had it before has compressed
        bool isSmaller = TryCompress(encoder, message, into);
        s_encoders[window].Give(encoder);
        return isSmaller;
    }

    private static bool TryCompress(ZlibStreamEncoder encoder, ReadOnlySpan<byte> message, PooledBuffer into)
    {
        for (int at = 0; ; )
        {
            OperationStatus status = encoder.Compress(message[at..], into.GetSpan(4096), out int used, out int written, isFinalBlock: false);
            at += used;
            into.Advance(written);
            if (into.Length >= message.Length || status == OperationStatus.InvalidData)
                return GiveUp(into);
            if (status != OperationStatus.DestinationTooSmall && at == message.Length)
                break;
        }

        while (true)
        {
            OperationStatus status = encoder.Flush(into.GetSpan(4096), out int written);
            into.Advance(written);
            if (into.Length >= message.Length + Tail.Length)
                return GiveUp(into);
            if (status != OperationStatus.DestinationTooSmall)
                break;
        }

        if (!into.Written.EndsWith(Tail))
            return GiveUp(into);
        into.Shorten(Tail.Length);
        return true;
    }

    private static bool GiveUp(PooledBuffer into)
    {
        into.Clear();
        return false;
    }

    /// <summary>
    /// The message that was compressed: 0. The code to end the connection with, when it is none (1007), or longer than <paramref name="most"/> (1009), or when there is no room for it now (1013): it is
    /// counted as it grows.
    /// </summary>
    public static int Decompress(ReadOnlySpan<byte> compressed, PooledBuffer into, int most, ref HeldShare share)
    {
        ZlibStreamDecoder decoder = s_decoders.Take();
        decoder.Reset();
        int held = compressed.Length, code = Feed(decoder, compressed, into, most, held, ref share);
        if (code == 0)
            code = Feed(decoder, Tail, into, most, held, ref share);
        s_decoders.Give(decoder);
        return code;
    }

    private static int Feed(ZlibStreamDecoder decoder, ReadOnlySpan<byte> source, PooledBuffer into, int most, int held, ref HeldShare share)
    {
        while (true)
        {
            OperationStatus status = decoder.Decompress(source, into.GetSpan(1024), out int used, out int written);
            source = source[used..];
            into.Advance(written);
            if (into.Length > most)
                return 1009;
            if (!share.TryHold(held + into.Length))
                return 1013;
            if (status == OperationStatus.InvalidData)
                return 1007;
            if (decoder.IsFinished)
            {
                decoder.Reset(); // a client may end the stream with its message (7.2.3.4)
                if (source.IsEmpty)
                    return 0;
            }
            else if (status != OperationStatus.DestinationTooSmall && source.IsEmpty)
            {
                return 0;
            }
            else if (used == 0 && written == 0 && status != OperationStatus.DestinationTooSmall)
            {
                return 1007;
            }
        }
    }
}
