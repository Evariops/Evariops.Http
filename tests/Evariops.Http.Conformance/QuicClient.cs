using System.Security.Cryptography;
using Evariops.Http.Http3;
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

    public static readonly QuicLimits Limits = new(ConnectionWindow: 40_000, StreamWindow: 20_000, OneWayStreamWindow: 4_000, Streams: 8, OneWayStreams: 3, IdleTimeout: 30_000);

    private static readonly byte[] s_firstDestination = [1, 2, 3, 4, 5, 6, 7, 8], s_server = [11, 12, 13, 14, 15, 16, 17, 18];

    private readonly PacketKeys _initial = PacketKeys.OfInitial(s_firstDestination, isServer: false);
    private PacketKeys? _handshake;
    private readonly long[] _next = new long[3], _largest = [PacketNumber.None, PacketNumber.None, PacketNumber.None];
    private readonly SortedDictionary<long, byte[]>[] _crypto = [new(), new(), new()];
    private readonly long[] _cryptoTaken = new long[3];
    private readonly long[] _cryptoSaid = new long[3];

    public QuicClient(TestIdentity identity, QuicLimits? limits = null, byte[]? parameters = null, byte[]? name = null)
    {
        Name = name ?? [21, 22, 23, 24];
        Tls = new TlsClient(identity.Server.Profile == TlsProfile.Strict);
        Tls.Hello.Also(Protocols, Vector(ShortVector("h3"u8.ToArray()))).Also(PskModes, 1, 1).Also(QuicParameters, parameters ?? Parameters());
        var first = new byte[1200];
        PacketHeader.WriteLong(first, PacketKind.Initial, s_firstDestination, Name, 4);
        (first[^1], first[7 + 8 + Name.Length + 1], first[7 + 8 + Name.Length + 2]) = (0, 0x40, 0x20);
        Assert.True(PacketHeader.TryRead(first, 8, out PacketHeader header));
        Link = new QuicLink(new TlsOffer([identity.Server], ["h3"u8.ToArray()]), header, s_server, new byte[16], limits ?? Limits, () => Wakes++);
    }

    public TlsClient Tls { get; }

    public QuicLink Link { get; }

    public ApplicationKeys? Keys { get; private set; }

    public byte[] Name { get; }

    /// <summary>The time, in microseconds.</summary>
    public long Now { get; set; } = 1_000_000;

    /// <summary>How many times the connection said by itself that it has something to send.</summary>
    public int Wakes { get; private set; }

    /// <summary>All that the server sent, and the lengths of its datagrams.</summary>
    public List<Heard> Heard { get; } = [];

    public List<int> Datagrams { get; } = [];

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

    public void Send(params byte[] datagram) => Link.Receive(datagram, Now);

    /// <summary>Sends a packet that holds this, and hears what the server answers.</summary>
    public void Say(int space, params byte[] payload)
    {
        Send(Packet(space, payload, length: space == Initial ? 1200 : 0));
        Hear();
    }

    public void Say(params byte[] payload) => Say(Application, payload);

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
        SayCrypto(Initial, sessions.Length == 0 ? Tls.SayHello()[5..] : Tls.SayHello(sessions)[5..]);
        Hear();
        for (int i = 0; i < 20 && Keys is null; i++) // the server sends three times as much as it got, until it knows that the client is there
            Say(_handshake is null ? Initial : Handshake, Ack(_largest[_handshake is null ? Initial : Handshake]));
        Assert.NotNull(Keys);
        SayCrypto(Handshake, Tls.FinishMessage);
        Tls.Finish(); // as a record, which is of no use here
        Assert.True(Link.IsAgreed);
        Hear();
        Assert.Contains(Heard, static h => h.Type == 0x1E);
        return this;
    }

    /// <summary>The server hears that all has come, and says nothing to it.</summary>
    public void AcknowledgeAll()
    {
        if (_largest[Application] >= 0)
            Say(Ack(_largest[Application]));
    }

    // ---- What it hears -------------------------------------------------------------------------------------------------

    /// <summary>Takes all that the server has to send.</summary>
    public void Hear()
    {
        var datagram = new byte[1500];
        for (int length; (length = Link.Write(datagram, Now)) > 0;)
        {
            Datagrams.Add(length);
            Assert.InRange(length, 1, 1200);
            Take(datagram.AsSpan(0, length).ToArray());
        }
    }

    /// <summary>Lets all that the server has to send go, and reads none of it.</summary>
    public void Drop()
    {
        var datagram = new byte[1200];
        while (Link.Write(datagram, Now) > 0)
        {
        }
    }

    private void Take(byte[] datagram)
    {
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

            Assert.True(number > _largest[space]);
            _largest[space] = number;
            Numbers[space].Add(number);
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

            if (type == 2)
            {
                var ranges = new List<long> { reader.Number(), reader.Number(), reader.Number(), reader.Number() };
                for (long i = 2 * ranges[2]; i > 0; i--)
                    ranges.Add(reader.Number());
                Heard.Add(new Heard(space, type, [.. ranges], []));
                continue;
            }

            int count = type switch { 1 or 0x1E or 0x1B => 0, 6 or 0x10 or 0x12 or 0x13 or 0x19 => 1, 4 => 3, 5 or 0x11 or 0x1D => 2, 0x1C => 2, >= 8 and < 16 => 2, _ => throw new InvalidOperationException($"A frame of type {type:x}.") };
            var numbers = new long[count];
            for (int i = 0; i < count; i++)
                numbers[i] = reader.Number();
            byte[] bytes = type == 0x1B ? reader.Take(8).ToArray() : type is 6 or 0x1C or (>= 8 and < 16) ? reader.Take(reader.Number()).ToArray() : [];
            if (type == 0x1D)
                Assert.Equal(0, numbers[1]);
            Heard.Add(new Heard(space, type, numbers, bytes));
            if (type == 6)
                TakeCrypto(space, numbers[0], bytes);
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
            _handshake ??= PacketKeys.OfHandshake(Tls.HandshakeSecrets.Server, Tls.HandshakeSecrets.Client);
        if (space == Handshake && Tls.ApplicationSecrets.Client is not null)
            Keys ??= new ApplicationKeys(Tls.ApplicationSecrets.Server, Tls.ApplicationSecrets.Client) { IsConfirmed = true };
    }

    /// <summary>All that the server sent on a stream, whatever the order; and whether it ended it.</summary>
    public (byte[] Bytes, bool IsEnded) Sent(long id)
    {
        var bytes = new SortedDictionary<long, byte>();
        long end = -1;
        foreach (Heard one in Heard.Where(h => h.Type is >= 8 and < 16 && h.Numbers[0] == id))
        {
            for (int i = 0; i < one.Bytes.Length; i++)
                bytes[one.Numbers[1] + i] = one.Bytes[i];
            if ((one.Type & 1) != 0)
                end = one.Numbers[1] + one.Bytes.Length;
        }

        Assert.Equal(bytes.Count, bytes.Count == 0 ? 0 : bytes.Keys.Last() + 1); // without a hole
        return ([.. bytes.Values], end == bytes.Count);
    }

    /// <summary>Up to where the server sent a stream, and whether it has ended it.</summary>
    public long Taken(long id) => Heard.Where(h => h.Type is >= 8 and < 16 && h.Numbers[0] == id).Select(static h => h.Numbers[1] + h.Bytes.Length).DefaultIfEmpty().Max();

    public bool IsEnded(long id) => Heard.Any(h => h.Type is >= 8 and < 16 && (h.Type & 1) != 0 && h.Numbers[0] == id);

    /// <summary>What ended the connection: the type of the frame, the error, and what it says.</summary>
    public (int Space, byte Type, long Error)[] Ends => [.. Heard.Where(static h => h.Type is 0x1C or 0x1D).Select(static h => (h.Space, h.Type, h.Numbers[0]))];

    public static byte[] Random(int length) => RandomNumberGenerator.GetBytes(length);

    public void Dispose()
    {
        Link.Dispose();
        Tls.Dispose();
        _initial.Dispose();
        _handshake?.Dispose();
        Keys?.Dispose();
    }
}
