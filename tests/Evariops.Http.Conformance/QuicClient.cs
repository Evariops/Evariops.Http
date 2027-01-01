using System.Security.Cryptography;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

/// <summary>A frame that the server sent: its numbers, in their order, and the bytes that it carries.</summary>
internal sealed record Heard(int Space, byte Type, long[] Numbers, byte[] Bytes);

/// <summary>
/// A client of QUIC and the connection that the server has for it, one datagram after the other: it says what a test wants, right or wrong. Its packets are made by the keys
/// that are checked elsewhere, against the RFC and against another client.
/// </summary>
internal sealed class QuicClient : IDisposable
{
    public const int Initial = 0, Handshake = 1, Application = 2;

    /// <summary>Microseconds from the server to the client and back, where a test has time go by.</summary>
    public const int Trip = 10_000;

    public static readonly QuicLimits Limits = new(ConnectionWindow: 40_000, StreamWindow: 20_000, OneWayStreamWindow: 4_000, Streams: 8, OneWayStreams: 3, IdleTimeout: 30_000);

    private static readonly byte[] s_firstDestination = [1, 2, 3, 4, 5, 6, 7, 8], s_server = [11, 12, 13, 14, 15, 16, 17, 18];

    private readonly PacketKeys _initial = PacketKeys.OfInitial(TlsCryptography.OfSystem, s_firstDestination, isServer: false);
    private PacketKeys? _handshake;
    private readonly long[] _next = new long[3], _largest = [PacketNumber.None, PacketNumber.None, PacketNumber.None];
    private readonly SortedDictionary<long, byte[]>[] _crypto = [new(), new(), new()];
    private sealed class Came
    {
        public readonly Ranges Ranges = new();
        public readonly List<Heard> Frames = [];
        public long End = -1;
    }

    private readonly Dictionary<long, Came> _streams = [];
    private readonly Ranges[] _numbers = [new(), new(), new()];
    private readonly long[] _cryptoTaken = new long[3];
    private readonly long[] _cryptoSaid = new long[3];

    public QuicClient(TestIdentity identity, QuicLimits? limits = null, byte[]? parameters = null, byte[]? name = null, IPath? at = null, bool marks = false, TlsCryptography? cryptography = null)
    {
        _marks = marks;
        At = at;
        Name = name ?? [21, 22, 23, 24];
        Tls = new TlsClient(identity.Server.Signature == TlsSignature.MLDsa87);
        Tls.Hello.Also(Protocols, Vector(ShortVector("h3"u8.ToArray()))).Also(PskModes, 1, 1).Also(QuicParameters, parameters ?? Parameters());
        var first = new byte[1200];
        PacketHeader.WriteLong(first, PacketKind.Initial, s_firstDestination, Name, 4);
        (first[^1], first[7 + 8 + Name.Length + 1], first[7 + 8 + Name.Length + 2]) = (0, 0x40, 0x20);
        Assert.True(PacketHeader.TryRead(first, 8, out PacketHeader header));
        Link = new QuicLink(new TlsOffer(identity.Exchanges, [identity.Server], ["h3"u8.ToArray()], cryptography ?? UnderTest.Cryptography), header, s_server, new byte[16], limits ?? Limits, default, Now, () => Wakes++, at, marks);
    }

    public TlsClient Tls { get; }

    public QuicLink Link { get; }

    public ApplicationKeys? Keys { get; private set; }

    public byte[] Name { get; }

    /// <summary>The time, in microseconds.</summary>
    public long Now { get; set; } = 1_000_000;

    /// <summary>How many packets it makes before it takes another key.</summary>
    public long UpdatesAfter { get; init; } = long.MaxValue;

    /// <summary>How many times the connection said by itself that it has something to send.</summary>
    public int Wakes { get; private set; }

    /// <summary>All that the server sent, and the lengths of its datagrams.</summary>
    public List<Heard> Heard { get; } = [];

    public List<int> Datagrams { get; } = [];

    /// <summary>Which of them, by their place, are lost on the way.</summary>
    public Func<int, bool> IsLost { get; set; } = static _ => false;

    /// <summary>
    /// The largest datagram that gets to the client. Where that is more than every path takes, the server has room for larger ones than get there, and is to find out by itself.
    /// </summary>
    public int Carries { get; set; } = QuicLink.LeastDatagram;

    /// <summary>What the server is given to write a datagram in.</summary>
    public byte[] Room => new byte[Carries == QuicLink.LeastDatagram && !HasRoom ? QuicLink.LeastDatagram : UdpRoom.Length];

    /// <summary>Whether it is given more, though no datagram that is larger gets there.</summary>
    public bool HasRoom { get; init; }

    /// <summary>The numbers of its packets, of each space.</summary>
    public List<long>[] Numbers { get; } = [[], [], []];

    // ---- Words ---------------------------------------------------------------------------------------------------

    public static byte[] Number(long value)
    {
        var bytes = new byte[Varint.MostBytes];
        return bytes[..Varint.Write(bytes, value)];
    }

    public static byte[] Frame(byte type, params long[] numbers) => [type, .. numbers.SelectMany(Number)];

    public static byte[] Parameter(long id, params byte[] value) => [.. Number(id), .. Number(value.Length), .. value];

    /// <summary>What a client says of itself.</summary>
    public static byte[] Parameters(long data = 50_000, long streamData = 30_000, long oneWayData = 10_000, long oneWayStreams = 3, byte[]? name = null) =>
        [.. Parameter(4, Number(data)), .. Parameter(5, Number(streamData)), .. Parameter(6, Number(1000)), .. Parameter(7, Number(oneWayData)), .. Parameter(9, Number(oneWayStreams)), .. Parameter(15, name ?? [21, 22, 23, 24])];

    public static byte[] Stream(long id, long offset, byte[] bytes, bool isLast = false) => [(byte)(0x0E | (isLast ? 1 : 0)), .. Number(id), .. Number(offset), .. Number(bytes.Length), .. bytes];

    public static byte[] Crypto(long offset, byte[] bytes) => [6, .. Number(offset), .. Number(bytes.Length), .. bytes];

    /// <summary>All the packets up to this one have come.</summary>
    public static byte[] Ack(long largest) => Frame(2, largest, 0, 0, largest);

    // ---- What it sends -----------------------------------------------------------------------------------------------

    /// <summary>A packet that holds this.</summary>
    public byte[] Packet(int space, byte[] payload, long? number = null, int length = 0, byte[]? destination = null, byte[]? source = null)
    {
        const int NumberLength = 4;
        var packet = new byte[Math.Max(1500, payload.Length + 100)];
        destination ??= space == Initial && _largest[Initial] < 0 ? s_firstDestination : s_server;
        int numberAt = space == Application ? PacketHeader.WriteShort(packet, destination, spins: false, NumberLength)
            : PacketHeader.WriteLong(packet, space == Initial ? PacketKind.Initial : PacketKind.Handshake, destination, source ?? Name, NumberLength);
        payload.CopyTo(packet, numberAt + NumberLength);
        packet = packet[..Math.Max(length, numberAt + NumberLength + payload.Length + PayloadKey.Tag)];
        long own = number ?? _next[space];
        _next[space] = Math.Max(_next[space], own + 1);
        if (space == Application)
            Keys!.Seal(packet, numberAt, NumberLength, own);
        else
            (space == Initial ? _initial : _handshake!).Seal(packet, numberAt, NumberLength, own);
        return packet;
    }

    /// <summary>Where it is, or null: where it was at first.</summary>
    public IPath? At { get; set; }

    /// <summary>Where the datagrams of the server have gone, one after the other.</summary>
    public List<IPath?> Went { get; } = [];

    /// <summary>What routers say on what it sends.</summary>
    public Mark Says { get; set; }

    /// <summary>What the datagrams of the server have said to routers, one after the other.</summary>
    public List<Mark> Said { get; } = [];

    /// <summary>What routers have said on those that came, by the packets of each row; and whether it tells.</summary>
    public MarksTold[] Marked { get; } = new MarksTold[3];

    public bool TellsMarks { get; set; } = true;

    /// <summary>What routers do to the marks of the server.</summary>
    public Func<Mark, Mark> Routers { get; set; } = static mark => mark;

    private readonly bool _marks;
    private Mark _heard; // on the datagram that is being read

    public void Send(params byte[] datagram) => Receive(datagram, Now, At, Says);

    /// <summary>In the lane of the connection: the handler of one of its requests may be there, on another thread, and is waited for.</summary>
    private Lane.Turn Enter()
    {
        Lane.Turn turn;
        while (!Link.Lane.TryEnter(out turn))
            Wait(Link.Lane);
        return turn;
    }

    /// <summary>For who cannot leave what he has to do: whoever is in the lane is waited for, and what was left before is done when that is this thread.</summary>
    internal static void Wait(Lane lane)
    {
        if (lane.IsHere)
            lane.DoLeft();
        else
            Thread.Yield();
    }

    public void Receive(Span<byte> datagram, long now, IPath? from = null, Mark mark = Mark.None)
    {
        using (Enter())
            Link.Receive(datagram, now, from, mark);
    }

    public int Write(Span<byte> datagram, long now, out IPath? to, out Mark mark)
    {
        using (Enter())
            return Link.Write(datagram, now, out to, out mark);
    }

    /// <summary>Those go on, here, who waited for what came.</summary>
    public void GoOn()
    {
        while (Link.TryGetHeldBack(out Signal? next))
            next.GoOn(here: true);
    }

    /// <summary>Sends a packet that holds this, and hears what the server answers.</summary>
    public void Say(int space, params byte[] payload)
    {
        Send(Packet(space, payload, length: space == Initial ? 1200 : 0));
        Hear();
    }

    public void Say(params byte[] payload) => Say(Application, payload);

    /// <summary>The number of its next packet.</summary>
    public long Next(int space) => _next[space];

    /// <summary>What TLS says, in datagrams.</summary>
    public void SayCrypto(int space, byte[] message, int piece = 1000)
    {
        foreach (byte[] bytes in message.Chunk(piece))
        {
            Send(Packet(space, Crypto(_cryptoSaid[space], bytes), length: space == Initial ? 1200 : 0));
            _cryptoSaid[space] += bytes.Length;
        }
    }

    /// <summary>The whole handshake, up to what the server says once it is over.</summary>
    /// <param name="sessions">Those that it would go on with.</param>
    public QuicClient Connect(params TlsClient.Session[] sessions)
    {
        Begin(sessions);
        SayCrypto(Handshake, Tls.FinishMessage);
        Tls.Finish(); // as a record, which is of no use here
        Assert.True(Link.IsAgreed);
        Hear();
        Assert.Contains(Heard, static h => h.Type == 0x1E);
        return this;
    }

    /// <summary>The handshake up to where the client has all the keys, and has not finished.</summary>
    public void Begin(params TlsClient.Session[] sessions)
    {
        SayCrypto(Initial, sessions.Length == 0 ? Tls.SayHello()[5..] : Tls.SayHello(sessions)[5..]);
        Hear();
        for (int i = 0; i < 20 && Keys is null; i++) // the server sends three times as much as it got, until it knows that the client is there
        {
            Now += Trip;
            int space = _largest[Handshake] < 0 ? Initial : Handshake;
            Say(space, _marks ? Acknowledgment(space) : Ack(_largest[space]));
        }

        Assert.NotNull(Keys);
        Now += Trip;
    }

    /// <summary>Takes and acknowledges what the server sends, until there is nothing more: it does not send all at once.</summary>
    public void HearAll()
    {
        Hear();
        for (int before = -1; before < Datagrams.Count;)
        {
            before = Datagrams.Count;
            Now += Trip;
            AcknowledgeAll();
        }
    }

    /// <summary>The server hears what has come.</summary>
    public void AcknowledgeAll()
    {
        if (_largest[Application] >= 0)
            Say(Acknowledgment(Application));
    }

    /// <summary>All the packets that came of a space.</summary>
    /// <param name="space">Which one.</param>
    /// <param name="delay">For how many microseconds the client has kept that.</param>
    /// <param name="but">One that has not come after all.</param>
    public byte[] Acknowledgment(int space, long delay = 0, long? but = null)
    {
        const int Most = 32; // of the holes: the server has forgotten the packets of the others
        Ranges came = _numbers[space];
        if (but is { } missed)
            came.Remove(missed, missed + 1);
        (long start, long end) = came[came.Count - 1];
        int holes = Math.Min(Most, came.Count - 1);
        var numbers = new List<long> { end - 1, delay >> 3, holes, end - 1 - start };
        for (int i = came.Count - 2; i >= came.Count - 1 - holes; i--)
        {
            numbers.AddRange([start - came[i].End - 1, came[i].End - 1 - came[i].Start]);
            start = came[i].Start;
        }

        return _marks && TellsMarks ? Frame(FrameType.AckWithEcn, [.. numbers, Marked[space].Capable, Marked[space].Capable1, Marked[space].Congested]) : Frame(FrameType.Ack, [.. numbers]);
    }

    // ---- What it hears -------------------------------------------------------------------------------------------------

    /// <summary>Takes all that the server has to send.</summary>
    public void Hear()
    {
        byte[] datagram = Room;
        for (int length; (length = Write(datagram, Now, out IPath? to, out Mark mark)) > 0;)
        {
            Datagrams.Add(length);
            Said.Add(mark);
            Went.Add(to);
            Assert.InRange(length, 1, datagram.Length);
            if (length <= Carries && !IsLost(Datagrams.Count - 1))
                Take(datagram.AsSpan(0, length).ToArray(), Routers(mark));
        }
    }

    /// <summary>Lets all that the server has to send go, and reads none of it.</summary>
    public void Drop()
    {
        var datagram = new byte[1200];
        while (Write(datagram, Now, out _, out _) > 0)
        {
        }
    }

    public void Take(byte[] datagram, Mark mark = Mark.None)
    {
        _heard = mark;
        for (Span<byte> rest = datagram; !rest.IsEmpty;)
        {
            Assert.True(PacketHeader.TryRead(rest, Name.Length, out PacketHeader header));
            Assert.Equal(Name, header.Destination.ToArray());
            int space = header.Kind switch { PacketKind.Initial => Initial, PacketKind.Handshake => Handshake, _ => Application };
            Span<byte> packet = rest[..header.Length];
            rest = rest[header.Length..];
            long number;
            ReadOnlySpan<byte> payload;
            if (space == Application)
            {
                if (Keys is null)
                    continue;
                Assert.True(Keys.TryOpen(packet, header.NumberAt, _largest[space], out number, out payload));
            }
            else
            {
                Assert.Equal(s_server, header.Source.ToArray());
                if (space == Handshake && _handshake is null)
                    continue;
                Assert.True((space == Initial ? _initial : _handshake!).TryOpen(packet, header.NumberAt, _largest[space], out number, out payload));
            }

            Assert.False(_numbers[space].Has(number, number + 1));
            _numbers[space].Add(number, number + 1);
            _largest[space] = Math.Max(_largest[space], number);
            Numbers[space].Add(number);
            Marked[space] = new MarksTold(Marked[space].Capable + (_heard == Mark.Capable ? 1 : 0), Marked[space].Capable1 + (_heard == Mark.Capable1 ? 1 : 0), Marked[space].Congested + (_heard == Mark.Congested ? 1 : 0));
            int before = Heard.Count;
            TakeFrames(space, payload);
            if (space == Initial && Heard.Skip(before).Any(static h => h.Type == 6))
                Assert.Equal(1200, datagram.Length); // 14.1
        }
    }

    private void TakeFrames(int space, ReadOnlySpan<byte> payload)
    {
        var reader = new FrameReader(payload);
        while (!reader.IsAtEnd)
        {
            byte type = reader.Type();
            if (type == 0)
            {
                reader.SkipPadding();
                continue;
            }

            if (type is 2 or 3)
            {
                var ranges = new List<long> { reader.Number(), reader.Number(), reader.Number(), reader.Number() };
                for (long i = 2 * ranges[2]; i > 0; i--)
                    ranges.Add(reader.Number());
                byte[] marks = type == 2 ? [] : [(byte)reader.Number(), (byte)reader.Number(), (byte)reader.Number()];
                Heard.Add(new Heard(space, type, [.. ranges], marks));
                if (space == Application)
                    Keys!.Acknowledge(ranges[0]);
                continue;
            }

            int count = type switch { 1 or 0x1E or 0x1A or 0x1B => 0, 6 or 0x10 or 0x12 or 0x13 or 0x19 => 1, 4 => 3, 5 or 0x11 or 0x1D => 2, 0x1C => 2, >= 8 and < 16 => 2, _ => throw new InvalidOperationException($"A frame of type {type:x}.") };
            var numbers = new long[count];
            for (int i = 0; i < count; i++)
                numbers[i] = reader.Number();
            byte[] bytes = type is 0x1A or 0x1B ? reader.Take(8).ToArray() : type is 6 or 0x1C or (>= 8 and < 16) ? reader.Take(reader.Number()).ToArray() : [];
            if (type == 0x1D)
                Assert.Equal(0, numbers[1]);
            Heard.Add(new Heard(space, type, numbers, bytes));
            if (type == 6)
                TakeCrypto(space, numbers[0], bytes);
            if (type is < 8 or >= 16)
                continue;
            if (!_streams.TryGetValue(numbers[0], out Came? came))
                _streams.Add(numbers[0], came = new Came());
            came.Ranges.Add(numbers[1], numbers[1] + bytes.Length);
            came.Frames.Add(Heard[^1]);
            if ((type & 1) != 0)
                came.End = numbers[1] + bytes.Length;
        }
    }

    private void TakeCrypto(int space, long offset, byte[] bytes)
    {
        if (!_crypto[space].TryGetValue(offset, out byte[]? had) || had.Length < bytes.Length)
            _crypto[space][offset] = bytes;
        var ready = new List<byte>();
        foreach ((long start, byte[] piece) in _crypto[space])
        {
            if (start <= _cryptoTaken[space] + ready.Count && start + piece.Length > _cryptoTaken[space] + ready.Count)
                ready.AddRange(piece.AsSpan((int)(_cryptoTaken[space] + ready.Count - start)));
        }

        // Whole messages only
        int whole = 0;
        while (whole + 4 <= ready.Count && whole + 4 + ((ready[whole + 1] << 16) | (ready[whole + 2] << 8) | ready[whole + 3]) is var next && next <= ready.Count)
            whole = next;
        if (whole == 0)
            return;
        _cryptoTaken[space] += whole;
        Tls.HearMessages([.. ready.Take(whole)]);
        if (space == Initial && Tls.HandshakeSecrets.Client is not null)
            _handshake ??= PacketKeys.OfHandshake(TlsCryptography.OfSystem, Tls.HandshakeSecrets.Server, Tls.HandshakeSecrets.Client);
        if (space == Handshake && Tls.ApplicationSecrets.Client is not null)
            Keys ??= new ApplicationKeys(TlsCryptography.OfSystem, Tls.ApplicationSecrets.Server, Tls.ApplicationSecrets.Client, UpdatesAfter) { IsConfirmed = true };
    }

    /// <summary>All that came of a stream, and whether that is all of it.</summary>
    public (byte[] Bytes, bool IsEnded) Sent(long id)
    {
        if (!_streams.TryGetValue(id, out Came? came))
            return ([], false);
        Assert.Equal(1, came.Ranges.Count); // without a hole
        var bytes = new byte[came.Ranges[0].End];
        foreach (Heard one in came.Frames)
            one.Bytes.CopyTo(bytes, one.Numbers[1]);
        return (bytes, IsEnded(id));
    }

    /// <summary>Up to where a stream came, holes included, and whether all of it did.</summary>
    public long Taken(long id) => _streams.TryGetValue(id, out Came? came) && came.Ranges.Count > 0 ? came.Ranges[came.Ranges.Count - 1].End : 0;

    public bool IsEnded(long id) => _streams.TryGetValue(id, out Came? came) && came.End >= 0 && (came.End == 0 || came.Ranges.Has(0, came.End));

    /// <summary>What ended the connection: the type of the frame, the error, and what it says.</summary>
    public (int Space, byte Type, long Error)[] Ends => [.. Heard.Where(static h => h.Type is 0x1C or 0x1D).Select(static h => (h.Space, h.Type, h.Numbers[0]))];

    public static byte[] Random(int length) => RandomNumberGenerator.GetBytes(length);

    public void Dispose()
    {
        using (Enter())
            Link.Dispose();
        Tls.Dispose();
        _initial.Dispose();
        _handshake?.Dispose();
        Keys?.Dispose();
    }
}

/// <summary>A stream that is served on another thread than that of the client: what is done with it is done in the lane of its connection, which is waited for.</summary>
internal sealed class StreamInLane(IQuicStream stream, Lane lane) : IQuicStream
{
    private Lane.Turn Enter()
    {
        Lane.Turn turn;
        while (!lane.TryEnter(out turn))
            QuicClient.Wait(lane);
        return turn;
    }

    public long Id => stream.Id;

    public bool IsBidirectional => stream.IsBidirectional;

    public bool IsEnded => stream.IsEnded;

    public CancellationToken ClientLeft => stream.ClientLeft;

    public ValueTask<ReadOnlyMemory<byte>> ReadAsync() => stream.ReadAsync(); // any thread

    public ValueTask WriteAsync(in QuicPiece piece)
    {
        using (Enter())
            return stream.WriteAsync(piece);
    }

    public void Leave()
    {
        using (Enter())
            stream.Leave();
    }

    public void AbortRead(long error)
    {
        using (Enter())
            stream.AbortRead(error);
    }

    public void AbortWrite(long error)
    {
        using (Enter())
            stream.AbortWrite(error);
    }

    public ValueTask DisposeAsync()
    {
        using (Enter())
            return stream.DisposeAsync();
    }
}
