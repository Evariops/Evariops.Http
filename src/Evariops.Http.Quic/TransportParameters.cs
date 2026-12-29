using Evariops.Http.Http3;

namespace Evariops.Http.Quic;

/// <summary>What each end says of itself with its first message of TLS, and that it is held to (RFC 9000, 18).</summary>
internal sealed class TransportParameters
{
    private const int OriginalDestination = 0x00, IdleTimeout = 0x01, ResetToken = 0x02, MostPayload = 0x03, Data = 0x04, StreamDataOfOurs = 0x05, StreamDataOfTheirs = 0x06, StreamDataOneWay = 0x07,
        Streams = 0x08, OneWayStreams = 0x09, AckDelayExponent = 0x0A, MostAckDelay = 0x0B, NoMigration = 0x0C, PreferredAddress = 0x0D, MostIds = 0x0E, FirstSource = 0x0F, RetrySource = 0x10;

    private const long MostStreams = 1L << 60;

    /// <summary>The bytes that may be sent to the client: on all of its streams, on one that it began, and on one of the server's.</summary>
    public long MaxData { get; private set; }

    public long MaxStreamData { get; private set; }

    public long MaxOneWayStreamData { get; private set; }

    /// <summary>The streams that the server may begin, that go one way.</summary>
    public long MaxOneWayStreams { get; private set; }

    /// <summary>Milliseconds after which the client forgets a connection where nothing goes on, or 0: never.</summary>
    public long MaxIdle { get; private set; }

    /// <summary>The most bytes of a datagram that it takes.</summary>
    public long MaxPayload { get; private set; } = 65_527;

    /// <summary>What the delays that it tells are to be multiplied by, as a power of two; and the longest of them, in milliseconds.</summary>
    public int AckExponent { get; private set; } = 3;

    public long MaxAckDelay { get; private set; } = 25;

    /// <summary>Reads those of a client.</summary>
    /// <param name="bytes">As TLS has carried them.</param>
    /// <param name="source">How the client named itself in its first packet: who changed that on the way is found out so (7.3).</param>
    /// <exception cref="QuicException">They are none, or say what a client may not.</exception>
    public static TransportParameters Read(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> source)
    {
        var all = new TransportParameters();
        ulong seen = 0;
        while (!bytes.IsEmpty)
        {
            if (!Varint.TryRead(bytes, out long id, out int idSize) || !Varint.TryRead(bytes[idSize..], out long length, out int lengthSize) || length > bytes.Length - idSize - lengthSize)
                throw Wrong("cut");
            ReadOnlySpan<byte> value = bytes.Slice(idSize + lengthSize, (int)length);
            bytes = bytes[(idSize + lengthSize + (int)length)..];
            if (id >= 64)
                continue; // one that is not known
            if ((seen & (1UL << (int)id)) != 0)
                throw Wrong("there twice");
            seen |= 1UL << (int)id;
            all.Take((int)id, value, source);
        }

        return (seen & (1UL << FirstSource)) != 0 ? all : throw Wrong("missing: the name of the client");
    }

    private void Take(int id, ReadOnlySpan<byte> value, ReadOnlySpan<byte> source)
    {
        switch (id)
        {
            case OriginalDestination or ResetToken or PreferredAddress or RetrySource:
                throw Wrong("for a server to say");
            case IdleTimeout:
                MaxIdle = Number(value, 0, long.MaxValue);
                break;
            case MostPayload:
                MaxPayload = Number(value, 1200, long.MaxValue);
                break;
            case Data:
                MaxData = Number(value, 0, long.MaxValue);
                break;
            case StreamDataOfOurs: // the client says so of those that it begins
                MaxStreamData = Number(value, 0, long.MaxValue);
                break;
            case StreamDataOfTheirs: // the server begins none that goes both ways
                Number(value, 0, long.MaxValue);
                break;
            case StreamDataOneWay:
                MaxOneWayStreamData = Number(value, 0, long.MaxValue);
                break;
            case Streams:
                Number(value, 0, MostStreams);
                break;
            case OneWayStreams:
                MaxOneWayStreams = Number(value, 0, MostStreams);
                break;
            case AckDelayExponent:
                AckExponent = (int)Number(value, 0, 20);
                break;
            case MostAckDelay:
                MaxAckDelay = Number(value, 0, (1 << 14) - 1);
                break;
            case NoMigration when !value.IsEmpty:
                throw Wrong("not empty");
            case MostIds:
                Number(value, 2, long.MaxValue);
                break;
            case FirstSource when !value.SequenceEqual(source):
                throw Wrong("of another client");
        }
    }

    private static long Number(ReadOnlySpan<byte> value, long least, long most) =>
        Varint.TryRead(value, out long number, out int size) && size == value.Length && number >= least && number <= most ? number : throw Wrong("no number, or out of its bounds");

    private static QuicException Wrong(string what) => new(QuicError.TransportParameter, $"A parameter of the transport is {what}.");

    /// <summary>What the server gives a client from the start, and what it names itself.</summary>
    /// <param name="firstDestination">How the client first named the server, before anything else.</param>
    /// <param name="retrySource">How the server named itself when it asked the client to begin again, or nothing: it did not.</param>
    /// <param name="source">How the server names itself.</param>
    /// <param name="resetToken">What ends a connection by that name when the server has forgotten it.</param>
    /// <param name="limits">What a client may do.</param>
    public static byte[] Write(ReadOnlySpan<byte> firstDestination, ReadOnlySpan<byte> retrySource, ReadOnlySpan<byte> source, ReadOnlySpan<byte> resetToken, in QuicLimits limits)
    {
        var bytes = new byte[200];
        var writer = new FrameWriter(bytes);
        Add(ref writer, OriginalDestination, firstDestination);
        Add(ref writer, FirstSource, source);
        if (!retrySource.IsEmpty)
            Add(ref writer, RetrySource, retrySource);
        Add(ref writer, ResetToken, resetToken);
        Add(ref writer, IdleTimeout, limits.IdleTimeout);
        Add(ref writer, Data, limits.ConnectionWindow);
        Add(ref writer, StreamDataOfTheirs, limits.StreamWindow);
        Add(ref writer, StreamDataOneWay, limits.OneWayStreamWindow);
        Add(ref writer, Streams, limits.Streams);
        Add(ref writer, OneWayStreams, limits.OneWayStreams);
        Add(ref writer, NoMigration, default(ReadOnlySpan<byte>));
        return bytes[..writer.Length];
    }

    private static void Add(ref FrameWriter writer, int id, ReadOnlySpan<byte> value)
    {
        writer.Number(id);
        writer.Number(value.Length);
        writer.Bytes(value);
    }

    private static void Add(ref FrameWriter writer, int id, long value)
    {
        writer.Number(id);
        writer.Number(FrameWriter.SizeOf(value));
        writer.Number(value);
    }
}

/// <summary>What a client may do, and what the server holds for it.</summary>
/// <param name="ConnectionWindow">The bytes that it may send before they are read, on all of its streams.</param>
/// <param name="StreamWindow">The same on a stream of a request.</param>
/// <param name="OneWayStreamWindow">And on one that goes one way.</param>
/// <param name="Streams">The requests that it may have at a time.</param>
/// <param name="OneWayStreams">Its other streams.</param>
/// <param name="IdleTimeout">Milliseconds after which a connection where nothing goes on is over.</param>
internal readonly record struct QuicLimits(int ConnectionWindow, int StreamWindow, int OneWayStreamWindow, int Streams, int OneWayStreams, int IdleTimeout);
