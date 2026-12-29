using System.Buffers.Binary;
using Evariops.Http.Http3;

namespace Evariops.Http.Quic;

/// <summary>What a packet is, as its first byte and its version say.</summary>
internal enum PacketKind : byte
{
    // The numbers of RFC 9000, 17.2
    Initial = 0,
    ZeroRtt = 1,
    Handshake = 2,
    Retry = 3,

    /// <summary>Once the handshake is over: the only one that has a short header.</summary>
    OneRtt,

    /// <summary>One of a version that is not ours. Nothing is known of it but who sends it, and to whom (RFC 8999).</summary>
    OtherVersion,
}

/// <summary>
/// What a packet says before it is opened (RFC 9000, 17), as it lies at the beginning of a datagram: several may follow each other there. Nothing of it is sure until
/// <see cref="PacketKeys"/> or <see cref="ApplicationKeys"/> has opened the packet.
/// </summary>
internal readonly ref struct PacketHeader
{
    public const uint Version1 = 1;

    /// <summary>The most bytes of an identifier of a connection, in version 1.</summary>
    public const int MostId = 20;

    internal const byte LongForm = 0x80, FixedBit = 0x40;

    public PacketKind Kind { get; private init; }

    /// <summary>The version, of a long header.</summary>
    public uint Version { get; private init; }

    /// <summary>Whom it is for, as the server named itself; or as the client did in its place, until it heard of that name.</summary>
    public ReadOnlySpan<byte> Destination { get; private init; }

    /// <summary>Who sends it. A short header does not say.</summary>
    public ReadOnlySpan<byte> Source { get; private init; }

    /// <summary>What the server gave the client to show that it is at its address: in an <see cref="PacketKind.Initial"/>.</summary>
    public ReadOnlySpan<byte> Token { get; private init; }

    /// <summary>Where the number of the packet is, for those that have one.</summary>
    public int NumberAt { get; private init; }

    /// <summary>The bytes of the packet. Behind it, there may be another.</summary>
    public int Length { get; private init; }

    /// <summary>Reads the first packet of these bytes. False when it is none, and what lies behind is not to be found either.</summary>
    /// <param name="bytes">What is left of a datagram.</param>
    /// <param name="idLength">The bytes of the names that the server gives itself, which a short header does not tell.</param>
    /// <param name="header">The header.</param>
    public static bool TryRead(ReadOnlySpan<byte> bytes, int idLength, out PacketHeader header)
    {
        header = default;
        if (bytes.IsEmpty)
            return false;
        if ((bytes[0] & LongForm) != 0)
            return TryReadLong(bytes, out header);
        if ((bytes[0] & FixedBit) == 0 || bytes.Length < 1 + idLength)
            return false;
        header = new PacketHeader { Kind = PacketKind.OneRtt, Destination = bytes.Slice(1, idLength), NumberAt = 1 + idLength, Length = bytes.Length };
        return true;
    }

    private static bool TryReadLong(ReadOnlySpan<byte> bytes, out PacketHeader header)
    {
        const int Ids = 1 + sizeof(uint);
        header = default;
        if (bytes.Length <= Ids)
            return false;
        uint version = BinaryPrimitives.ReadUInt32BigEndian(bytes[1..]);
        int at = Ids;
        if (version == 0 || !TryTakeId(bytes, ref at, out ReadOnlySpan<byte> destination) || !TryTakeId(bytes, ref at, out ReadOnlySpan<byte> source))
            return false; // one without a version tells a client which ones there are: a server has no use for it
        if (version != Version1)
        {
            header = new PacketHeader { Kind = PacketKind.OtherVersion, Version = version, Destination = destination, Source = source, Length = bytes.Length };
            return true;
        }

        var kind = (PacketKind)((bytes[0] >> 4) & 3);
        if ((bytes[0] & FixedBit) == 0 || destination.Length > MostId || source.Length > MostId || kind == PacketKind.Retry)
            return false; // nor does a client ask a server to try again
        ReadOnlySpan<byte> token = default;
        if (kind == PacketKind.Initial)
        {
            if (!TryTakeLength(bytes, ref at, out int tokenLength))
                return false;
            token = bytes.Slice(at, tokenLength);
            at += tokenLength;
        }

        if (!TryTakeLength(bytes, ref at, out int length))
            return false;
        header = new PacketHeader { Kind = kind, Version = version, Destination = destination, Source = source, Token = token, NumberAt = at, Length = at + length };
        return true;
    }

    private static bool TryTakeId(ReadOnlySpan<byte> bytes, scoped ref int at, out ReadOnlySpan<byte> id)
    {
        id = default;
        if (at >= bytes.Length || bytes[at] > bytes.Length - at - 1)
            return false;
        id = bytes.Slice(at + 1, bytes[at]);
        at += 1 + id.Length;
        return true;
    }

    /// <summary>The length of something that is there.</summary>
    private static bool TryTakeLength(ReadOnlySpan<byte> bytes, ref int at, out int length)
    {
        length = 0;
        if (!Varint.TryRead(bytes[at..], out long value, out int size) || value > bytes.Length - at - size)
            return false;
        at += size;
        length = (int)value;
        return true;
    }

    // ---- What the server writes -------------------------------------------------------------------------------

    /// <summary>The bytes that the length of a packet takes: always as many, for it is only known once the packet is made.</summary>
    private const int LengthSize = 2;

    /// <summary>The most bytes that a packet may have behind its header, by its length.</summary>
    public const int MostLength = (1 << 14) - 1;

    /// <summary>Begins an Initial or a Handshake. Gives where its number goes; <see cref="PacketKeys.Seal"/> writes it, and the length.</summary>
    public static int WriteLong(Span<byte> to, PacketKind kind, ReadOnlySpan<byte> destination, ReadOnlySpan<byte> source, int numberLength)
    {
        int at = WriteStart(to, (byte)(((int)kind << 4) | (numberLength - 1)), destination, source);
        if (kind == PacketKind.Initial)
            to[at++] = 0; // a token is the client's to bring back
        return at + LengthSize;
    }

    /// <summary>What every packet with a long header of version 1 begins with. Gives its length.</summary>
    internal static int WriteStart(Span<byte> to, byte typeBits, ReadOnlySpan<byte> destination, ReadOnlySpan<byte> source, uint version = Version1)
    {
        to[0] = (byte)(LongForm | FixedBit | typeBits);
        BinaryPrimitives.WriteUInt32BigEndian(to[1..], version);
        int at = 1 + sizeof(uint);
        to[at++] = (byte)destination.Length;
        destination.CopyTo(to[at..]);
        at += destination.Length;
        to[at++] = (byte)source.Length;
        source.CopyTo(to[at..]);
        return at + source.Length;
    }

    internal static void WriteLength(Span<byte> packet, int numberAt)
    {
        const int OfTwoBytes = 0x4000;
        BinaryPrimitives.WriteUInt16BigEndian(packet[(numberAt - LengthSize)..], (ushort)(OfTwoBytes | (packet.Length - numberAt)));
    }

    /// <summary>Begins a packet of an open connection. Gives where its number goes; <see cref="ApplicationKeys.Seal"/> writes it, and by which key it is made.</summary>
    /// <param name="to">Where it goes.</param>
    /// <param name="destination">The client, as it named itself.</param>
    /// <param name="spins">A bit that who looks at the connection from outside may time it by (RFC 9000, 17.4). By chance, it tells nothing.</param>
    /// <param name="numberLength">The bytes of its number.</param>
    public static int WriteShort(Span<byte> to, ReadOnlySpan<byte> destination, bool spins, int numberLength)
    {
        const byte Spin = 0x20;
        to[0] = (byte)(FixedBit | (spins ? Spin : 0) | (numberLength - 1));
        destination.CopyTo(to[1..]);
        return 1 + destination.Length;
    }
}
