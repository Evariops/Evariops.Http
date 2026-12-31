using System.Runtime.InteropServices;
using Evariops.Http.Http3;

namespace Evariops.Http.Quic;

/// <summary>What the packets hold (RFC 9000, 19), by the number that each begins with.</summary>
internal static class FrameType
{
    public const byte Padding = 0x00, Ping = 0x01, Ack = 0x02, AckWithEcn = 0x03, ResetStream = 0x04, StopSending = 0x05, Crypto = 0x06, NewToken = 0x07;

    /// <summary>The first of eight: the bits below say what else is there.</summary>
    public const byte Stream = 0x08, StreamEnds = 0x01, StreamHasLength = 0x02, StreamHasOffset = 0x04;

    public const byte MaxData = 0x10, MaxStreamData = 0x11, MaxStreams = 0x12, MaxOneWayStreams = 0x13, DataBlocked = 0x14, StreamDataBlocked = 0x15, StreamsBlocked = 0x16, OneWayStreamsBlocked = 0x17;

    public const byte NewConnectionId = 0x18, RetireConnectionId = 0x19, PathChallenge = 0x1A, PathResponse = 0x1B, Close = 0x1C, CloseByApplication = 0x1D, HandshakeDone = 0x1E;
}

/// <summary>Reads the fields of frames, one after the other. A frame that is cut is an error of the client's, for the packet was its own.</summary>
internal ref struct FrameReader(ReadOnlySpan<byte> payload)
{
    private ReadOnlySpan<byte> _rest = payload;

    public readonly bool IsAtEnd => _rest.IsEmpty;

    public readonly int Left => _rest.Length;

    /// <summary>The type of the next frame, which has one byte whatever it is: the longer ways to say it are not to be used (RFC 9000, 12.4).</summary>
    public byte Type()
    {
        byte type = _rest[0];
        if (type >= 0x40)
            throw new QuicException(QuicError.FrameEncoding, "A frame is of a type that there is not.");
        _rest = _rest[1..];
        return type;
    }

    public long Number()
    {
        if (!Varint.TryRead(_rest, out long value, out int size))
            throw Cut();
        _rest = _rest[size..];
        return value;
    }

    public ReadOnlySpan<byte> Take(long length)
    {
        if (length > _rest.Length)
            throw Cut();
        ReadOnlySpan<byte> taken = _rest[..(int)length];
        _rest = _rest[(int)length..];
        return taken;
    }

    /// <summary>What makes a packet longer, of which there may be much.</summary>
    public void SkipPadding() => _rest = _rest.TrimStart(FrameType.Padding);

    private static QuicException Cut() => new(QuicError.FrameEncoding, "A frame is not of the length that it says.");
}

/// <summary>
/// Writes the fields of frames into what is left of a packet. Who writes has seen that there is room. It gives none of it away: the memory is of the pool, and holds what was another's,
/// so that all it counts is what it has written itself.
/// </summary>
internal ref struct FrameWriter(Span<byte> room)
{
    private readonly Span<byte> _room = room;

    public int Length { get; private set; }

    public readonly int Left => _room.Length - Length;

    /// <summary>The most bytes of a frame of a type and so many numbers.</summary>
    public static int MostOf(int numbers) => 1 + numbers * Varint.MostBytes;

    public static int SizeOf(long number) => number < 1 << 6 ? 1 : number < 1 << 14 ? 2 : number < 1 << 30 ? 4 : 8;

    public void Byte(byte value) => _room[Length++] = value;

    public void Number(long value) => Length += Varint.Write(_room[Length..], value);

    /// <summary>One that has two bytes, whatever it is: room is reckoned with that.</summary>
    public void Short(int value)
    {
        Byte((byte)(0x40 | (value >> 8)));
        Byte((byte)value);
    }

    /// <summary>What goes as it is held, of a length that both sides know.</summary>
    public void Raw(ulong value)
    {
        MemoryMarshal.Write(_room[Length..], value);
        Length += sizeof(ulong);
    }

    public void Bytes(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(_room[Length..]);
        Length += bytes.Length;
    }
}
