using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Buffers;
using Evariops.Http.Tls;

namespace Evariops.Http.Quic;

/// <summary>What a server answers to a datagram without a connection for it: each is a whole datagram, and has no number.</summary>
internal static class OtherPackets
{
    private const int Tag = 16;

    /// <summary>
    /// To a client of another version: those that there are (RFC 9000, 17.2.1), and one that there will never be, for clients to learn to ignore what they do not know (6.3).
    /// Gives its length.
    /// </summary>
    public static int WriteVersions(Span<byte> to, in PacketHeader received)
    {
        int at = PacketHeader.WriteStart(to, 0, destination: received.Source, source: received.Destination, version: 0);
        BinaryPrimitives.WriteUInt32BigEndian(to[at..], 0x0A0A0A0A | (uint)RandomNumberGenerator.GetInt32(16) << 28);
        BinaryPrimitives.WriteUInt32BigEndian(to[(at + sizeof(uint))..], PacketHeader.Version1);
        return at + 2 * sizeof(uint);
    }

    /// <summary>To a client that is to show that it is at its address: it begins again, and brings the token back (RFC 9000, 17.2.5). Gives its length.</summary>
    /// <param name="to">Where it goes.</param>
    /// <param name="received">The packet that began the connection.</param>
    /// <param name="source">The new name of the server, which is not the one that the client gave it.</param>
    /// <param name="token">The token.</param>
    public static int WriteRetry(Span<byte> to, in PacketHeader received, ReadOnlySpan<byte> source, ReadOnlySpan<byte> token)
    {
        int length = PacketHeader.WriteStart(to, ((int)PacketKind.Retry << 4) | 0x0F, received.Source, source); // four bits say nothing: as the RFC has them
        token.CopyTo(to[length..]);
        length += token.Length;
        WriteRetryTag(to[..length], received.Destination, to.Slice(length, Tag));
        return length + Tag;
    }

    /// <summary>To a client that is not served, though nothing is wrong with what it sent (RFC 9000, 10.2.3 and 20.1). Gives its length.</summary>
    public static int WriteRefusal(Span<byte> to, TlsCryptography cryptography, in PacketHeader received)
    {
        const int NumberLength = 4;
        int numberAt = PacketHeader.WriteLong(to, PacketKind.Initial, received.Source, received.Destination, NumberLength);
        var writer = new FrameWriter(to[(numberAt + NumberLength)..^PayloadKey.Tag]);
        writer.Byte(FrameType.Close);
        writer.Number((long)QuicError.Refused);
        writer.Number(FrameType.Padding); // no frame in particular
        writer.Number(0);
        int length = numberAt + NumberLength + writer.Length + PayloadKey.Tag;
        using PacketKeys keys = PacketKeys.OfInitial(cryptography, received.Destination);
        keys.Seal(to[..length], numberAt, NumberLength, number: 0);
        return length;
    }

    /// <summary>By a key that everybody knows. One of these serves one at a time.</summary>
    private static readonly Spare<AesGcm> s_retry = new(static () => new AesGcm([0xBE, 0x0C, 0x69, 0x0B, 0x9F, 0x66, 0x57, 0x5A, 0x1D, 0x76, 0x6B, 0x54, 0xE3, 0x68, 0xC8, 0x4E], Tag), most: 2);

    /// <summary>By a key that everybody knows: it shows that the server has seen what the client sent, and that nothing was damaged (RFC 9001, 5.8).</summary>
    private static void WriteRetryTag(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> firstDestination, Span<byte> tag)
    {
        ReadOnlySpan<byte> nonce = [0x46, 0x15, 0x99, 0xD3, 0x5D, 0x63, 0x2B, 0xF2, 0x23, 0x98, 0x25, 0xBB];
        AesGcm cipher = s_retry.Take();
        Span<byte> shown = stackalloc byte[1 + firstDestination.Length + packet.Length]; // a datagram at the most
        shown[0] = (byte)firstDestination.Length;
        firstDestination.CopyTo(shown[1..]);
        packet.CopyTo(shown[(1 + firstDestination.Length)..]);
        cipher.Encrypt(nonce, default, default, tag, shown);
        s_retry.Give(cipher);
    }

    /// <summary>The bytes of what a server gives a client with each of its names, to know the end of a connection by that the server has forgotten.</summary>
    public const int ResetTokenLength = 16;

    /// <summary>That of a name: the same for as long as the key is, whatever the server remembers (RFC 9000, 10.3.2).</summary>
    public static void WriteResetToken(Span<byte> to, ReadOnlySpan<byte> key, ReadOnlySpan<byte> name)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, name, hash);
        hash[..ResetTokenLength].CopyTo(to);
    }

    /// <summary>
    /// To a packet of a connection that the server does not know: it is over (RFC 9000, 10.3). To anybody but the client, it looks like any other packet, and it is
    /// shorter than what it answers, so that two servers that know nothing of each other do not go on for ever. Gives its length, or 0: what came is too short to be answered.
    /// </summary>
    public static int WriteReset(Span<byte> to, int receivedLength, ReadOnlySpan<byte> token)
    {
        const int Least = 5 + ResetTokenLength, Most = 42;
        int length = Math.Min(receivedLength - 1, Most);
        if (length < Least)
            return 0;
        RandomNumberGenerator.Fill(to[..(length - ResetTokenLength)]);
        to[0] = (byte)(PacketHeader.FixedBit | (to[0] & 0x3F));
        token.CopyTo(to[(length - ResetTokenLength)..]);
        return length;
    }
}
