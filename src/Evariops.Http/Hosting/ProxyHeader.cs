using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Hosting;

/// <summary>
/// What a proxy that carries TCP says before the first byte of a client: whose connection it is. It knows nothing of HTTP, and could not say it there. The protocol is that of HAProxy, which is named PROXY, in its two
/// versions: a line of text, and bytes.
/// </summary>
internal readonly struct ProxyHeader
{
    internal enum Answer
    {
        /// <summary>It is not whole yet.</summary>
        More,

        /// <summary>It is.</summary>
        Whole,

        /// <summary>It is no such header.</summary>
        Wrong,
    }

    private const int MostText = 107, Fixed = 16;

    /// <summary>The bytes of a header, at the most. It may have more than addresses: the certificate of a client, for one.</summary>
    public const int Most = 16 * 1024;

    private static ReadOnlySpan<byte> Text => "PROXY "u8;

    private static ReadOnlySpan<byte> Signature => "\r\n\r\n\0\r\nQUIT\n"u8;

    /// <summary>The bytes that it has: those of the client follow.</summary>
    public int Length { get; private init; }

    /// <summary>Where the client is. Null: the proxy asks for itself, as to know whether the server is there, or has no address for it.</summary>
    public IPEndPoint? Client { get; private init; }

    /// <summary>Whether the client came to the proxy over TLS, that ended there.</summary>
    public bool IsTls { get; private init; }

    /// <summary>Reads one, from the first bytes of a connection. What cannot become one is wrong at once.</summary>
    public static Answer Read(in ReadOnlySequence<byte> came, out ProxyHeader header)
    {
        if (came.IsSingleSegment)
            return Read(came.FirstSpan, out header);
        int length = (int)Math.Min(came.Length, Most);
        byte[] whole = Arrays.Shared.Rent(length);
        came.Slice(0, length).CopyTo(whole);
        Answer answer = Read(whole.AsSpan(0, length), out header);
        Arrays.Shared.Return(whole);
        return answer;
    }

    private static Answer Read(ReadOnlySpan<byte> came, out ProxyHeader header)
    {
        header = default;
        return Begins(came, Signature) ? ReadBytes(came, out header) : Begins(came, Text) ? ReadText(came, out header) : Answer.Wrong;
    }

    private static bool Begins(ReadOnlySpan<byte> came, ReadOnlySpan<byte> with) => came.Length < with.Length ? with.StartsWith(came) : came.StartsWith(with);

    /// <summary>The first version: <c>PROXY TCP4 192.0.2.1 198.51.100.1 56324 443</c>, and the end of a line.</summary>
    private static Answer ReadText(ReadOnlySpan<byte> came, out ProxyHeader header)
    {
        header = default;
        int end = came[..Math.Min(came.Length, MostText)].IndexOf("\r\n"u8);
        if (end < 0)
            return came.Length < MostText ? Answer.More : Answer.Wrong;
        if (end < Text.Length)
            return Answer.Wrong;
        ReadOnlySpan<byte> line = came[Text.Length..end];
        if (line.SequenceEqual("UNKNOWN"u8) || line.StartsWith("UNKNOWN "u8))
        {
            header = new ProxyHeader { Length = end + 2 };
            return Answer.Whole;
        }

        bool isIpV6 = line.StartsWith("TCP6 "u8);
        if (!isIpV6 && !line.StartsWith("TCP4 "u8))
            return Answer.Wrong;
        line = line[5..];
        if (!TryParse(Next(ref line), isIpV6, out IPAddress? client) || !TryParse(Next(ref line), isIpV6, out _) || !TryParse(Next(ref line), out int port) || !TryParse(line, out _))
            return Answer.Wrong;

        header = new ProxyHeader { Length = end + 2, Client = new IPEndPoint(client, port) };
        return Answer.Whole;
    }

    /// <summary>What comes before the next space.</summary>
    private static ReadOnlySpan<byte> Next(ref ReadOnlySpan<byte> line)
    {
        int space = line.IndexOf((byte)' ');
        ReadOnlySpan<byte> one = space < 0 ? default : line[..space];
        line = space < 0 ? default : line[(space + 1)..];
        return one;
    }

    /// <summary>An address in the one form that it has there. .NET reads many more: <c>010.1</c> is one of them.</summary>
    private static bool TryParse(ReadOnlySpan<byte> text, bool isIpV6, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        if (text.IndexOfAnyExcept(isIpV6 ? "0123456789abcdefABCDEF:."u8 : "0123456789."u8) >= 0 || !IPAddress.TryParse(text, out address))
            return false;
        Span<byte> same = stackalloc byte[64];
        return isIpV6 ? address.AddressFamily == AddressFamily.InterNetworkV6 : address.TryFormat(same, out int length) && text.SequenceEqual(same[..length]);
    }

    private static bool TryParse(ReadOnlySpan<byte> text, out int port)
    {
        bool isNumber = Grammar.TryParseLength(text, out long number) && number <= ushort.MaxValue && (text.Length == 1 || text[0] != '0');
        port = (int)number;
        return isNumber;
    }

    /// <summary>The second version: a signature, what follows and how long it is, addresses, and what else the proxy tells.</summary>
    private static Answer ReadBytes(ReadOnlySpan<byte> came, out ProxyHeader header)
    {
        const int Local = 0, Proxied = 1, IpV4 = 1, IpV6 = 2, Unix = 3, Stream = 1, Datagram = 2;
        header = default;
        if (came.Length < Fixed)
            return Answer.More;
        (int version, int command, int family, int transport) = (came[12] >> 4, came[12] & 0xF, came[13] >> 4, came[13] & 0xF);
        int length = Fixed + BinaryPrimitives.ReadUInt16BigEndian(came[14..]);
        if (version != 2 || command > Proxied || length > Most)
            return Answer.Wrong;
        if (came.Length < length)
            return Answer.More;
        header = new ProxyHeader { Length = length };
        if (command == Local)
            return Answer.Whole; // whatever else it says
        int addresses = family switch { IpV4 => 12, IpV6 => 36, Unix => 216, _ => 0 };
        ReadOnlySpan<byte> rest = came[Fixed..length];
        if (family > Unix || transport > Datagram || rest.Length < addresses)
            return Answer.Wrong;
        header = new ProxyHeader
        {
            Length = length,
            IsTls = addresses > 0 && SaysTls(rest[addresses..]),
            Client = (family, transport) switch
            {
                (IpV4, Stream) => new IPEndPoint(new IPAddress(rest[..4]), BinaryPrimitives.ReadUInt16BigEndian(rest[8..])),
                (IpV6, Stream) => new IPEndPoint(new IPAddress(rest[..16]), BinaryPrimitives.ReadUInt16BigEndian(rest[32..])),
                _ => null,
            },
        };
        return Answer.Whole;
    }

    /// <summary>Whether what follows the addresses says that the client spoke TLS. The rest of it is not for us, nor is its checksum: TCP has one.</summary>
    private static bool SaysTls(ReadOnlySpan<byte> rest)
    {
        const int Ssl = 0x20, ByClient = 1, Head = 3;
        while (rest.Length > Head)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(rest[1..]);
            if (length > rest.Length - Head)
                return false;
            if (rest[0] == Ssl)
                return length > 0 && (rest[Head] & ByClient) != 0;
            rest = rest[(Head + length)..];
        }

        return false;
    }
}
