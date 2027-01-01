using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>A certificate for all the tests of a class.</summary>
public sealed class CnsaIdentity : IDisposable
{
    internal TestIdentity Identity { get; } = new();

    public void Dispose() => Identity.Dispose();
}

/// <summary>What RFC 9000 wants of a connection, of its streams and of what they may send, over datagrams that a test makes one by one.</summary>
public sealed class QuicConnections(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
{
    private readonly List<QuicClient> _clients = [];

    public void Dispose() => _clients.ForEach(static c => c.Dispose());

    private QuicClient Client(QuicLimits? limits = null, byte[]? parameters = null, byte[]? name = null)
    {
        var client = new QuicClient(cnsa.Identity, limits, parameters, name);
        _clients.Add(client);
        return client;
    }

    private static async Task<IQuicStream> AcceptAsync(QuicClient client) => (await client.Link.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!;

    private static async Task<byte[]> ReadAsync(IQuicStream stream, int count)
    {
        var bytes = new byte[count];
        int read = 0;
        while (read < count && await stream.ReadAsync(bytes.AsMemory(read)).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken) is > 0 and int some)
            read += some;
        return bytes[..read];
    }

    // ---- The handshake ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_client_and_the_server_agree(bool isCnsa)
    {
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(TlsCryptography.OfSystem.Supports(kind), "The cryptography below has not all of this.");
        using var identity = new TestIdentity(kind);
        using var client = new QuicClient(identity);
        client.Connect();
        Assert.All(client.Datagrams, static l => Assert.InRange(l, 1, 1200));
        Assert.Equal((-1, 2), (client.Tls.Resumed, client.Tls.Sessions.Count));
        Assert.Empty(client.Ends);

        // It comes back, and is not shown the certificate again
        using var again = new QuicClient(identity);
        again.Connect(client.Tls.Sessions[0]);
        Assert.Equal(0, again.Tls.Resumed);
        Assert.Equal([8, 20], again.Tls.Flight);
        Assert.InRange(again.Datagrams.Count, 1, 5);
    }

    /// <summary>7.2: a client keeps the name that it began with until the end of the handshake. Who gives another is not it.</summary>
    [Fact]
    public void Another_name_in_the_handshake_is_not_taken()
    {
        QuicClient client = Client();
        client.Begin();
        client.Send(client.Packet(Handshake, Crypto(0, client.Tls.FinishMessage), source: [21, 22, 23, 25]));
        Assert.False(client.Link.IsAgreed);
        client.Send(client.Packet(Handshake, Crypto(0, client.Tls.FinishMessage)));
        Assert.True(client.Link.IsAgreed);
    }

    /// <summary>8.1: until the client has shown that it is there, it is not sent more than three times what came: with a certificate of CNSA 2.0, there is more.</summary>
    [Fact]
    public void Who_is_not_known_to_be_there_is_not_sent_much()
    {
        QuicClient client = Client();
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        Assert.InRange(client.Datagrams.Sum(), 6 * 1200 - 10, 6 * 1200);
        Assert.Equal(6, client.Datagrams.Count);
        client.Send(new byte[1200]); // which says nothing, and counts
        client.Hear();
        Assert.InRange(client.Datagrams.Sum(), 9 * 1200 - 20, 9 * 1200);
        Assert.Equal(9, client.Datagrams.Count);
        client.Now += Trip;
        client.Say(Handshake, Ack(client.Numbers[Handshake][^1]));
        Assert.NotNull(client.Keys);
    }

    /// <summary>14.1: a datagram with an Initial has 1200 bytes at least, or it is not of a client.</summary>
    [Fact]
    public void A_hello_in_a_short_datagram_is_not_taken()
    {
        QuicClient client = Client();
        client.Send(client.Packet(Initial, Crypto(0, client.Tls.SayHello()[5..500]), length: 1199));
        client.Hear();
        Assert.Empty(client.Datagrams);
    }

    /// <summary>7: TLS comes in pieces, in any order, some of them twice.</summary>
    [Fact]
    public void A_hello_may_come_in_any_order()
    {
        QuicClient client = Client();
        byte[] hello = client.Tls.SayHello()[5..];
        client.Send(client.Packet(Initial, Crypto(1000, hello[1000..]), length: 1200));
        client.Send(client.Packet(Initial, Crypto(400, hello[400..1100]), length: 1200));
        client.Hear();
        Assert.DoesNotContain(client.Heard, static h => h.Type == 6);
        client.Send(client.Packet(Initial, [.. Crypto(300, hello[300..500]), .. Crypto(0, hello[..350])], length: 1200));
        client.Hear();
        Assert.Contains(client.Heard, static h => h is { Space: Handshake, Type: 6 });
    }

    /// <summary>RFC 9001, 5.7: what comes before the client has finished is not taken, for nobody has shown yet who it is.</summary>
    [Fact]
    public void Nothing_is_served_before_the_end_of_the_handshake()
    {
        QuicClient client = Client();
        client.Begin();
        client.Send(client.Packet(Application, Stream(0, 0, [1], isLast: true)));
        Assert.False(client.Link.AcceptAsync().IsCompleted);
        Assert.False(client.Link.IsAgreed);
        // In one datagram with the end of the handshake, it is
        client.Send([.. client.Packet(Handshake, Crypto(0, client.Tls.FinishMessage)), .. client.Packet(Application, Stream(4, 0, [1], isLast: true))]);
        Assert.True(client.Link.IsAgreed);
    }

    public static TheoryData<string> WrongParameters => [.. s_wrongParameters.Keys];

    private static readonly Dictionary<string, byte[]> s_wrongParameters = new()
    {
        ["18: one that is cut"] = [.. Parameters(), 4, 5, 1],
        ["18: one without its length"] = [.. Parameters(), 4],
        ["7.4: one that is there twice"] = [.. Parameters(), .. Parameter(4, 1)],
        ["7.3: no name"] = Parameter(4, Number(1000)),
        ["7.3: another name"] = Parameters(name: [21, 22, 23]),
        ["18.2: the first name of the server"] = [.. Parameters(), .. Parameter(0, 1)],
        ["18.2: what ends a connection"] = [.. Parameters(), .. Parameter(2, new byte[16])],
        ["18.2: another address"] = [.. Parameters(), .. Parameter(13, new byte[50])],
        ["18.2: the name of a server that asked to try again"] = [.. Parameters(), .. Parameter(16, 1)],
        ["18.2: datagrams that are too short"] = [.. Parameters(), .. Parameter(3, Number(1199))],
        ["18.2: an exponent that is too large"] = [.. Parameters(), .. Parameter(10, 21)],
        ["18.2: a delay that is too long"] = [.. Parameters(), .. Parameter(11, Number(1 << 14))],
        ["18.2: less names than two"] = [.. Parameters(), .. Parameter(14, 1)],
        ["4.6: more streams than there are"] = [.. Parameters(), .. Parameter(8, Number((1L << 60) + 1))],
        ["18.2: a number with something behind"] = [.. Parameters(), .. Parameter(1, 1, 1)],
        ["18.2: a flag that says something"] = [.. Parameters(), .. Parameter(12, 1)],
    };

    [Theory]
    [MemberData(nameof(WrongParameters))]
    public void Parameters_that_are_wrong_end_the_connection(string what)
    {
        QuicClient client = Client(parameters: s_wrongParameters[what]);
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        Assert.Contains((Initial, FrameType.Close, (long)QuicError.TransportParameter), client.Ends);
        Assert.True(client.Link.IsOver);
    }

    /// <summary>18.1: what is not known is ignored.</summary>
    [Fact]
    public void Parameters_that_are_not_known_change_nothing() => Client(parameters: [.. Parameter(27, 1, 2, 3), .. Parameters(), .. Parameter(31 * 1000 + 27), .. Parameter(58, 1)]).Connect();

    /// <summary>RFC 9001, 4.8: an alert of TLS ends the connection, under its own number.</summary>
    [Fact]
    public void An_alert_of_TLS_ends_the_connection()
    {
        QuicClient client = Client();
        client.Tls.Hello.With(TlsWire.Protocols, TlsWire.Vector(TlsWire.ShortVector("h2"u8.ToArray())));
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        Assert.Equal([(Initial, FrameType.Close, 0x100 + (long)TlsAlert.NoApplicationProtocol)], client.Ends);
    }

    // ---- Frames that are wrong ------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, (QuicError Error, Func<QuicClient, byte[]> Frames)> s_wrong = new()
    {
        ["12.4: no frame"] = (QuicError.ProtocolViolation, static _ => []),
        ["12.4: a type that there is not"] = (QuicError.FrameEncoding, static _ => [0x1F]),
        ["12.4: a type in more bytes than it takes"] = (QuicError.FrameEncoding, static _ => [0x40, 0x01]),
        ["19: a frame that is cut"] = (QuicError.FrameEncoding, static _ => [FrameType.MaxData]),
        ["19: a number that is cut"] = (QuicError.FrameEncoding, static _ => [FrameType.MaxData, 0x80, 0]),
        ["19.3: packets that were not sent"] = (QuicError.ProtocolViolation, static c => Ack(c.Numbers[Application][^1] + 1)),
        ["19.3: packets below 0"] = (QuicError.FrameEncoding, static _ => Frame(2, 0, 0, 0, 1)),
        ["19.3.1: more packets below 0"] = (QuicError.FrameEncoding, static _ => Frame(2, 0, 0, 1, 0, 0, 0)),
        ["19.3.1: numbers that are far below 0"] = (QuicError.FrameEncoding, static _ => Frame(2, 0, 0, 1, 0, (1L << 62) - 1, (1L << 62) - 1)),
        ["19.3.1: packets below 0, and that were not sent"] = (QuicError.FrameEncoding, static _ => Frame(2, 1_000_000, 0, 0, 1_000_001)),
        ["19.3.1: more packets below 0, and that were not sent"] = (QuicError.FrameEncoding, static _ => Frame(2, 1_000_000, 0, 2, 0, 0, 0, 1_000_000, 0)),
        ["19.4: the end of what the server sends"] = (QuicError.StreamState, static _ => Frame(FrameType.ResetStream, 3, 0, 0)),
        ["19.5: a stop to what the client sends"] = (QuicError.StreamState, static _ => Frame(FrameType.StopSending, 2, 0)),
        ["19.5: a stop to a stream that is not there"] = (QuicError.StreamState, static _ => Frame(FrameType.StopSending, 3, 0)),
        ["19.7: a token, that is the server's to give"] = (QuicError.ProtocolViolation, static _ => [FrameType.NewToken, 1, 1]),
        ["19.8: bytes on a stream of the server"] = (QuicError.StreamState, static _ => Stream(3, 0, [1])),
        ["19.8: bytes on a stream both ways of the server"] = (QuicError.StreamState, static _ => Stream(1, 0, [1])),
        ["19.8: a stream longer than any"] = (QuicError.FrameEncoding, static _ => Stream(0, (1L << 62) - 1, [1])),
        ["19.10: room on what the client sends"] = (QuicError.StreamState, static _ => Frame(FrameType.MaxStreamData, 2, 1000)),
        ["19.10: room on a stream that is not there"] = (QuicError.StreamState, static _ => Frame(FrameType.MaxStreamData, 7, 1000)),
        ["19.11: more streams than there are"] = (QuicError.FrameEncoding, static _ => Frame(FrameType.MaxOneWayStreams, (1L << 60) + 1)),
        ["19.13: a stream of the server that the client waits on"] = (QuicError.StreamState, static _ => Frame(FrameType.StreamDataBlocked, 3, 0)),
        ["19.14: a wait for more streams than there are"] = (QuicError.FrameEncoding, static _ => Frame(FrameType.StreamsBlocked, (1L << 60) + 1)),
        ["19.15: a name of nothing"] = (QuicError.FrameEncoding, static _ => [FrameType.NewConnectionId, 1, 0, 0, .. new byte[16]]),
        ["19.15: a name that is too long"] = (QuicError.FrameEncoding, static _ => [FrameType.NewConnectionId, 1, 0, 21, .. new byte[37]]),
        ["19.15: a name that gives itself up"] = (QuicError.FrameEncoding, static _ => [FrameType.NewConnectionId, 1, 2, 4, .. new byte[20]]),
        ["19.15: more names than are kept"] = (QuicError.ConnectionIdLimit, static _ => [FrameType.NewConnectionId, 1, 0, 4, .. new byte[20], FrameType.NewConnectionId, 2, 0, 4, .. new byte[20]]),
        ["19.16: the one name of the server"] = (QuicError.ProtocolViolation, static _ => Frame(FrameType.RetireConnectionId, 0)),
        ["19.18: an answer to nothing"] = (QuicError.ProtocolViolation, static _ => [FrameType.PathResponse, .. new byte[8]]),
        ["19.20: that the handshake is over"] = (QuicError.ProtocolViolation, static _ => [FrameType.HandshakeDone]),
        ["4.1: more bytes on a stream than there may be"] = (QuicError.FlowControl, static _ => Stream(0, 20_000, [1])),
        ["4.1: more bytes on a stream one way"] = (QuicError.FlowControl, static _ => Stream(2, 4_000, [1])),
        ["4.1: more bytes on all of them"] = (QuicError.FlowControl, static _ => [.. Stream(0, 19_999, [1]), .. Stream(4, 19_999, [1]), .. Stream(8, 0, [1])]),
        ["4.1: more bytes, by the end of a stream"] = (QuicError.FlowControl, static _ => Frame(FrameType.ResetStream, 0, 0, 20_001)),
        ["4.5: bytes behind the end"] = (QuicError.FinalSize, static _ => [.. Stream(0, 0, [1, 2], isLast: true), .. Stream(0, 2, [3])]),
        ["4.5: another end"] = (QuicError.FinalSize, static _ => [.. Stream(0, 0, [1, 2], isLast: true), .. Stream(0, 0, [1], isLast: true)]),
        ["4.5: an end before what came"] = (QuicError.FinalSize, static _ => [.. Stream(0, 5, [1, 2]), .. Stream(0, 0, [1], isLast: true)]),
        ["4.5: a stream given up before what came"] = (QuicError.FinalSize, static _ => [.. Stream(0, 5, [1, 2]), .. Frame(FrameType.ResetStream, 0, 0, 6)]),
        ["4.6: more streams than there may be"] = (QuicError.StreamLimit, static _ => Stream(8 * 4, 0, [1])),
        ["4.6: more streams one way"] = (QuicError.StreamLimit, static _ => Stream(3 * 4 + 2, 0, [1])),
        ["4.6: more streams, by words of what they are sent"] = (QuicError.StreamLimit, static _ => Frame(FrameType.MaxStreamData, 8 * 4, 1)),
        ["7.5: TLS with a hole that is too large"] = (QuicError.CryptoBufferExceeded, static _ => Crypto(70_000, [1])),
        ["RFC 9001, 6: new keys by TLS"] = (QuicError.Crypto + (int)TlsAlert.UnexpectedMessage, static _ => Crypto(0, [24, 0, 0, 1, 0])),
    };

    public static TheoryData<string> Wrong => [.. s_wrong.Keys];

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task A_wrong_frame_ends_the_connection(string what)
    {
        (QuicError error, Func<QuicClient, byte[]> frames) = s_wrong[what];
        QuicClient client = Client().Connect();
        ValueTask<IQuicStream?> next = client.Link.AcceptAsync();
        client.Say([.. frames(client)]);
        Assert.Equal([(Application, FrameType.Close, (long)error)], client.Ends);
        Assert.True(client.Link.IsOver);
        for (IQuicStream? stream = await next; stream is not null; stream = await client.Link.AcceptAsync()) // those that came before the error may still be there
            await Assert.ThrowsAnyAsync<IOException>(async () => await stream.WriteAsync(new byte[1], true));
    }

    /// <summary>10.2: one that the server ends is over once its client is told, and not before: whoever carries it closes the port then.</summary>
    [Fact]
    public async Task A_connection_is_over_once_its_client_is_told()
    {
        QuicClient client = Client().Connect();
        client.Link.Close(0x100);
        Assert.False(client.Link.IsOver);
        client.Hear();
        Assert.Equal([(Application, FrameType.CloseByApplication, 0x100L)], client.Ends);
        Assert.True(client.Link.IsOver);
    }

    /// <summary>12.4: only the frames of the handshake are in its packets.</summary>
    [Theory]
    [InlineData(new byte[] { FrameType.MaxData, 1 })]
    [InlineData(new byte[] { FrameType.Stream, 0, 1 })]
    [InlineData(new byte[] { FrameType.CloseByApplication, 0, 0 })]
    [InlineData(new byte[] { FrameType.HandshakeDone })]
    public void A_frame_before_its_time_ends_the_connection(byte[] frame)
    {
        QuicClient client = Client();
        client.Say(Initial, frame);
        Assert.Equal([(Initial, FrameType.Close, (long)QuicError.ProtocolViolation)], client.Ends);
    }

    /// <summary>A frame that a client may send, on whatever stream and in whatever order.</summary>
    private static byte[] AnyFrame(Random random)
    {
        long both = 4 * random.Next(8), comes = random.Next(4) == 0 ? 4 * random.Next(3) + 2 : both, end = 50 * (comes % 7 + 1), start = random.Next((int)end), most = random.Next(100_000);
        int length = random.Next((int)(end - start) + 1);
        return random.Next(16) switch
        {
            < 6 => Stream(comes, start, new byte[length], isLast: start + length == end),
            6 => Stream(comes, 0, new byte[end], isLast: true),
            7 => random.Next(4) == 0 ? Frame(FrameType.ResetStream, comes, 1, end) : [FrameType.Ping],
            8 => random.Next(4) == 0 ? Frame(FrameType.StopSending, both, 1) : [FrameType.Padding, FrameType.Padding],
            9 => Frame(FrameType.MaxData, most),
            10 => Frame(FrameType.MaxStreamData, both, most),
            11 => Frame(FrameType.MaxOneWayStreams, random.Next(10)),
            12 => Frame(FrameType.StreamDataBlocked, comes, most),
            13 => [FrameType.PathChallenge, .. new byte[8]],
            14 => Ack(random.Next(3)),
            _ => Frame(FrameType.StreamsBlocked, most),
        };
    }

    /// <summary>What may be anything.</summary>
    private static byte[] AnyBytes(Random random)
    {
        var bytes = new byte[random.Next(1, 40)];
        random.NextBytes(bytes);
        bytes[0] = (byte)random.Next(FrameType.HandshakeDone + 1);
        for (int at = 1; at < bytes.Length; at++)
            bytes[at] &= 0x3F;
        return bytes;
    }

    /// <summary>Whatever the client sends, and whoever serves it meanwhile, the connection goes on or ends, and nothing else.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Any_frames_are_taken_or_refused(int seed)
    {
        var random = new Random(seed);
        int longest = 0, wrong = 0;
        for (int i = 0; i < 100; i++)
        {
            QuicClient client = Client().Connect();
            int frames = 0;
            var served = new List<Task>();
            Task<IQuicStream?> next = client.Link.AcceptAsync().AsTask();
            for (; !client.Link.IsOver && frames < 300; frames++)
            {
                client.Send(client.Packet(Application, random.Next(50) == 0 ? AnyBytes(random) : [.. AnyFrame(random), .. AnyFrame(random)]));
                client.Drop(); // for it may have changed its name
                for (; next.IsCompleted && await next is { } stream; next = client.Link.AcceptAsync().AsTask())
                    served.Add(ServeAsync(new StreamInLane(stream, client.Link.Lane), random.Next(6)));
            }

            longest = Math.Max(longest, frames);
            wrong += client.Link.IsOver ? 1 : 0;
            client.Link.Close(0);
            for (; await next is { } stream; next = client.Link.AcceptAsync().AsTask()) // that came last
                served.Add(ServeAsync(new StreamInLane(stream, client.Link.Lane), 5));
            await Task.WhenAll(served).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // nobody waits for ever
        }

        Assert.InRange(longest, 100, 300);
        Assert.InRange(wrong, 50, 100);
    }

    private static async Task ServeAsync(IQuicStream stream, int how)
    {
        var bytes = new byte[100];
        try
        {
            if (how == 0)
                stream.AbortRead(1);
            for (int count = 1; how != 1 && count > 0;)
            {
                count = await stream.ReadAsync(bytes);
                if (stream.IsBidirectional)
                    await stream.WriteAsync(new byte[how == 2 ? 20_000 : 10], isLast: false);
            }

            if (how == 3)
                stream.AbortWrite(1);
            if (stream.IsBidirectional && how != 4)
                await stream.WriteAsync(default, isLast: true);
        }
        catch (IOException)
        {
        }

        await stream.DisposeAsync();
    }

    // ---- What the client sends --------------------------------------------------------------------------------------------

    /// <summary>2.2: the bytes of a stream are read in their order, whatever that of the packets, and once.</summary>
    [Fact]
    public async Task Bytes_come_in_any_order()
    {
        QuicClient client = Client().Connect();
        byte[] text = QuicClient.Random(5000);
        client.Say([.. Stream(0, 4000, text[4000..], isLast: true)]);
        client.Say([.. Stream(0, 1000, text[1000..1900]), .. Stream(0, 1500, text[1500..1600])]);
        IQuicStream stream = await AcceptAsync(client);
        ValueTask<int> reading = stream.ReadAsync(new byte[10]);
        Assert.False(reading.IsCompleted);
        client.Say(Stream(0, 0, text[..500]));
        Assert.Equal(10, await reading.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        client.Say(Stream(0, 1800, text[1800..2700]));
        client.Say(Stream(0, 2700, text[2700..3600]));
        client.Say([.. Stream(0, 3600, text[3600..4000]), .. Stream(0, 300, text[300..1000])]);
        Assert.False(stream.IsEnded);
        Assert.Equal(text[10..], await ReadAsync(stream, 5000));
        Assert.True(stream.IsEnded);
        Assert.Equal(0, await stream.ReadAsync(new byte[10]));
        client.Say(Stream(0, 4000, text[4000..], isLast: true)); // once more
        Assert.Empty(client.Ends);
    }

    /// <summary>3.2: a stream begins with the first word of it, and those before it with it.</summary>
    [Fact]
    public async Task Streams_begin_in_their_order()
    {
        QuicClient client = Client().Connect();
        client.Say(Frame(FrameType.MaxStreamData, 8, 1000));
        client.Say(Frame(FrameType.StreamDataBlocked, 2, 0));
        client.Say(Stream(12, 0, [1]));
        foreach ((long id, bool isBidirectional) in ((long, bool)[])[(0, true), (4, true), (8, true), (2, false), (12, true)])
        {
            IQuicStream stream = await AcceptAsync(client);
            Assert.Equal((id, isBidirectional), (stream.Id, stream.IsBidirectional));
        }

        Assert.False(client.Link.AcceptAsync().IsCompleted);
    }

    /// <summary>4.1: the client may send more once half of what it sent is read, on a stream and on all of them. It is once the server reads on: until then, it has what it was given.</summary>
    [Fact]
    public async Task The_client_has_its_room_back_as_it_is_read()
    {
        QuicClient client = Client().Connect();
        void Say(int from, int to)
        {
            for (int length; from < to; from += length)
            {
                length = Math.Min(1000, to - from);
                client.Say(Stream(0, from, new byte[length]));
            }
        }

        Say(0, 9_999);
        IQuicStream stream = await AcceptAsync(client);
        Assert.Equal(9_999, (await stream.ReadAsync()).Length);
        ValueTask<ReadOnlyMemory<byte>> next = stream.ReadAsync();
        Say(9_999, 10_000);
        Assert.Equal(1, (await next).Length);
        client.Hear();
        Assert.DoesNotContain(client.Heard, static h => h.Type is FrameType.MaxStreamData or FrameType.MaxData);
        int wakes = client.Wakes;
        next = stream.ReadAsync();
        Assert.True(client.Wakes > wakes);
        client.Hear();
        Assert.Equal([0, 30_000], Assert.Single(client.Heard, static h => h.Type == FrameType.MaxStreamData).Numbers);
        Say(10_000, 20_000);
        for (int left = 10_000; left > 0; next = stream.ReadAsync())
            left -= (await next).Length;
        client.Hear();
        Assert.Equal([60_000], Assert.Single(client.Heard, static h => h.Type == FrameType.MaxData).Numbers);
        Assert.Equal([0, 40_000], client.Heard.Last(static h => h.Type == FrameType.MaxStreamData).Numbers);
    }

    /// <summary>3.5 and 4.5: a stream that the server wants no more of is stopped. What still comes counts, and the client has its room back at once.</summary>
    [Fact]
    public async Task A_stream_that_is_not_read_is_stopped()
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, new byte[1000]));
        IQuicStream stream = await AcceptAsync(client);
        await ReadAsync(stream, 1000);
        ValueTask<int> waits = stream.ReadAsync(new byte[10]);
        stream.AbortRead(77);
        await Assert.ThrowsAnyAsync<IOException>(async () => await waits);
        client.Hear();
        Assert.Equal([0, 77], Assert.Single(client.Heard, static h => h.Type == FrameType.StopSending).Numbers);
        for (int i = 1; i < 20; i++)
            client.Say(Stream(0, 1000 * i, new byte[1000]));
        Assert.Equal([60_000], Assert.Single(client.Heard, static h => h.Type == FrameType.MaxData).Numbers);
        Assert.DoesNotContain(client.Heard, static h => h.Type == FrameType.MaxStreamData);
        client.Say(Stream(0, 20_000, [1]));
        Assert.Equal((long)QuicError.FlowControl, Assert.Single(client.Ends).Error);
    }

    /// <summary>3.5: whoever serves a stream learns that its client wants no more of it, though it neither reads nor writes. One whose client has only said all that it had to does not.</summary>
    [Theory]
    [InlineData("stops", true)]
    [InlineData("resets before all came", true)]
    [InlineData("resets where it is", true)]
    [InlineData("resets after its end", false)]
    [InlineData("ends its side", false)]
    [InlineData("stops another", false)]
    [InlineData("closes the connection", true)]
    [InlineData("is given up", true)]
    public async Task Who_serves_a_stream_is_told_that_the_client_has_left(string how, bool isTold)
    {
        QuicClient client = Client().Connect();
        client.Say([.. Stream(0, 0, [1, 2, 3]), .. Stream(4, 0, [1])]);
        IQuicStream stream = await AcceptAsync(client);
        CancellationToken left = stream.ClientLeft;
        Assert.False(left.IsCancellationRequested);
        switch (how)
        {
            case "stops":
                client.Say(Frame(FrameType.StopSending, 0, 9));
                break;
            case "resets before all came":
                client.Say(Frame(FrameType.ResetStream, 0, 9, 4));
                break;
            case "resets where it is":
                client.Say(Frame(FrameType.ResetStream, 0, 9, 3));
                break;
            case "resets after its end":
                client.Say([.. Stream(0, 3, [], isLast: true), .. Frame(FrameType.ResetStream, 0, 9, 3)]);
                break;
            case "ends its side":
                client.Say(Stream(0, 3, [], isLast: true));
                break;
            case "stops another":
                client.Say(Frame(FrameType.StopSending, 4, 9));
                break;
            case "closes the connection":
                client.Say(Frame(FrameType.CloseByApplication, 0, 0));
                break;
            default:
                stream.AbortWrite(9);
                break;
        }

        Assert.Equal(isTold, left.IsCancellationRequested);
        Assert.Equal(isTold, stream.ClientLeft.IsCancellationRequested);
    }

    /// <summary>
    /// 3.2: a stream that the client gives up fails for who reads it, but when all of it came before, and its end. Without that end it is not whole, though every byte is there that was sent: what a client sends of a file and
    /// then thinks better of would be taken for the file.
    /// </summary>
    [Theory]
    [InlineData(3, true)]
    [InlineData(3, false)]
    [InlineData(15_000, false)]
    public async Task A_stream_that_the_client_gives_up(int length, bool hasEnded)
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, [1, 2, 3], isLast: hasEnded));
        client.Say(Frame(FrameType.ResetStream, 0, 9, length));
        IQuicStream stream = await AcceptAsync(client);
        if (hasEnded)
        {
            Assert.Equal([1, 2, 3], await ReadAsync(stream, 10));
            Assert.True(stream.IsEnded);
            return;
        }

        await Assert.ThrowsAnyAsync<IOException>(async () => await stream.ReadAsync(new byte[10]));
        if (length == 3)
            return;
        client.Say(Frame(FrameType.ResetStream, 4, 9, 15_000));
        Assert.Equal([70_000], Assert.Single(client.Heard, static h => h.Type == FrameType.MaxData).Numbers); // what will never come is read
    }

    /// <summary>Whoever has read all that came, and waits for more, is told at once.</summary>
    [Fact]
    public async Task Who_waits_for_more_learns_that_the_client_gives_up()
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, [1, 2, 3]));
        IQuicStream stream = await AcceptAsync(client);
        Assert.Equal(3, (await stream.ReadAsync()).Length);
        Task<ReadOnlyMemory<byte>> reading = stream.ReadAsync().AsTask();
        Assert.False(reading.IsCompleted);
        client.Say(Frame(FrameType.ResetStream, 0, 9, 3));
        await Assert.ThrowsAnyAsync<IOException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// 4.6: when a request is over for both, the client may begin another. It is told so with the next response, one by one: a client that is told of many at once begins them all
    /// at once, and fills the queue of a narrow place.
    /// </summary>
    [Fact]
    public async Task The_client_may_begin_other_streams_when_some_are_over()
    {
        QuicClient client = Client().Connect();
        for (int i = 0; i < 20; i++)
        {
            client.Say(Stream(4 * i, 0, [1], isLast: true));
            IQuicStream stream = await AcceptAsync(client);
            await ReadAsync(stream, 1);
            await stream.WriteAsync(new byte[] { 2 }, isLast: true);
            await stream.DisposeAsync();
            client.Hear();
            client.AcknowledgeAll();
            Assert.Empty(client.Ends);
        }

        Assert.Equal(Enumerable.Range(9, 19).Select(static i => (long)i), client.Heard.Where(static h => h.Type == FrameType.MaxStreams).Select(static h => h.Numbers[0]));
    }

    /// <summary>And where nothing else is to be told, by itself, when a quarter of them are over.</summary>
    [Fact]
    public async Task The_client_may_begin_other_streams_when_nothing_else_is_told()
    {
        QuicClient client = Client().Connect();
        for (int i = 0; i < 8; i++)
        {
            client.Say(Stream(4 * i, 0, [1], isLast: true));
            IQuicStream stream = await AcceptAsync(client);
            await ReadAsync(stream, 1);
            await stream.WriteAsync(new byte[] { 2 }, isLast: true);
            await stream.DisposeAsync();
            client.Hear();
        }

        Assert.DoesNotContain(client.Heard, static h => h.Type == FrameType.MaxStreams);
        client.AcknowledgeAll();
        client.HearAll();
        Assert.Equal([16], client.Heard.Where(static h => h.Type == FrameType.MaxStreams).Select(static h => h.Numbers[0]));
        for (int i = 8; i < 10; i++)
        {
            client.Say(Stream(4 * i, 0, [1], isLast: true));
            IQuicStream stream = await AcceptAsync(client);
            await ReadAsync(stream, 1);
            await stream.WriteAsync(new byte[] { 2 }, isLast: true);
            await stream.DisposeAsync();
            client.Hear();
        }

        client.AcknowledgeAll();
        client.HearAll();
        Assert.Equal([16, 18], client.Heard.Where(static h => h.Type == FrameType.MaxStreams).Select(static h => h.Numbers[0]));
    }

    // ---- What the server sends -----------------------------------------------------------------------------------------------

    /// <summary>What is written leaves, up to what the client takes of a stream and of all of them, and goes on when it takes more.</summary>
    [Fact]
    public async Task The_server_holds_to_what_the_client_takes()
    {
        QuicClient client = Client().Connect();
        client.Say([.. Stream(0, 0, [1], isLast: true), .. Stream(4, 0, [1], isLast: true)]);
        IQuicStream one = await AcceptAsync(client), other = await AcceptAsync(client);
        byte[] first = QuicClient.Random(40_000), second = QuicClient.Random(40_000);
        await one.WriteAsync(first, isLast: true);
        await other.WriteAsync(second, isLast: true);
        client.HearAll();
        int Sent(long id) => client.Sent(id).Bytes.Length;
        Assert.InRange(Sent(0), 23_000, 27_000); // each has its turn
        Assert.Equal(50_000, Sent(0) + Sent(4));
        client.Say(Frame(FrameType.MaxData, 200_000));
        client.HearAll();
        Assert.Equal((30_000, 30_000), (Sent(0), Sent(4)));
        client.Say(Frame(FrameType.MaxStreamData, 0, 35_000));
        client.HearAll();
        Assert.Equal((35_000, 30_000), (Sent(0), Sent(4)));
        client.Say([.. Frame(FrameType.MaxStreamData, 0, 100_000), .. Frame(FrameType.MaxStreamData, 0, 1_000), .. Frame(FrameType.MaxData, 1), .. Frame(FrameType.MaxStreamData, 4, 40_000)]); // none takes anything back
        client.HearAll();
        Assert.True(client.Sent(0).IsEnded && client.Sent(4).IsEnded);
        Assert.Equal(first, client.Sent(0).Bytes);
        Assert.Equal(second, client.Sent(4).Bytes);
    }

    /// <summary>Who writes goes on at once, up to a bound; past it, once the client has what was lent.</summary>
    [Fact]
    public async Task Who_writes_a_lot_waits_for_the_client()
    {
        QuicClient client = Client(parameters: Parameters(data: 10_000_000, streamData: 10_000_000)).Connect();
        client.Say(Stream(0, 0, [1], isLast: true));
        IQuicStream stream = await AcceptAsync(client);
        byte[] piece = QuicClient.Random(200_000);
        Assert.True(stream.WriteAsync(piece, isLast: false).IsCompleted && stream.WriteAsync(piece, isLast: false).IsCompleted);
        ValueTask waits = stream.WriteAsync(piece, isLast: true);
        client.Hear();
        Assert.False(waits.IsCompleted);
        client.HearAll();
        await waits.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal([.. piece, .. piece, .. piece], client.Sent(0).Bytes);
        Assert.True(client.Sent(0).IsEnded);

        // The client has all of it, and there is room for others
        client.Say(Stream(4, 0, [1], isLast: true));
        stream = await AcceptAsync(client);
        Assert.True(stream.WriteAsync(piece, isLast: false).IsCompleted && stream.WriteAsync(piece, isLast: false).IsCompleted);
    }

    /// <summary>19.3.1: what is between the packets that came did not come: what it held is still lent.</summary>
    [Fact]
    public async Task A_packet_that_has_not_come_is_missed()
    {
        QuicClient client = Client(parameters: Parameters(data: 10_000_000, streamData: 10_000_000)).Connect();
        client.Say(Stream(0, 0, [1], isLast: true));
        IQuicStream stream = await AcceptAsync(client);
        ValueTask waits = stream.WriteAsync(new byte[600_000], isLast: true);
        for (client.Hear(); !client.IsEnded(0); client.AcknowledgeAll())
            client.Now += Trip;
        const int After = 2; // the packets behind the one that is missed: one more, and it would be lost
        long missed = client.Numbers[Application][^(1 + After)];
        client.Send(client.Packet(Application, client.Acknowledgment(Application, but: missed)));
        Assert.False(waits.IsCompleted);
        client.Send(client.Packet(Application, Frame(FrameType.Ack, missed, 0, 0, 0)));
        await waits.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 21.4: a client that says that it has what it never got would be sent more than its path takes. Now and then a number is given to no packet: who has all that came does not have it, and who says so is
    /// refused.
    /// </summary>
    [Fact]
    public async Task A_client_does_not_have_what_was_never_sent()
    {
        foreach (bool isHonest in (bool[])[true, false])
        {
            QuicClient client = Client(parameters: Parameters(data: 10_000_000, streamData: 10_000_000)).Connect();
            client.Say(Stream(0, 0, [1], isLast: true));
            IQuicStream stream = await AcceptAsync(client);
            ValueTask written = stream.WriteAsync(new byte[2_000_000], isLast: true);
            long[] Missing() => [.. Enumerable.Range(0, client.Numbers[Application].Count - 1).Where(i => client.Numbers[Application][i + 1] - client.Numbers[Application][i] > 1).Select(i => client.Numbers[Application][i] + 1)];
            if (isHonest)
            {
                client.HearAll();
                await written.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Equal(2_000_000, client.Sent(0).Bytes.Length);
                Assert.InRange(Missing().Length, 3, 40); // of some 1,700 packets
                Assert.Empty(client.Ends);
                Assert.All(Missing(), static number => Assert.True(number >= 64)); // nobody needs that for so few
                continue;
            }

            for (client.Hear(); client.Numbers[Application][^1] < 1_000 && client.Ends.Length == 0;)
            {
                client.Now += Trip;
                client.Say(Ack(client.Numbers[Application][^1])); // all, whether they came or not
            }

            Assert.Equal([(Application, FrameType.Close, (long)QuicError.ProtocolViolation)], client.Ends);
            await Assert.ThrowsAnyAsync<IOException>(async () => await written);
        }
    }

    /// <summary>3.5: the client wants no more, and is told where what it got ends.</summary>
    [Fact]
    public async Task A_client_may_stop_what_it_is_sent()
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, [1], isLast: true));
        IQuicStream stream = await AcceptAsync(client);
        await stream.WriteAsync(new byte[50_000], isLast: false);
        client.HearAll();
        client.Say(Frame(FrameType.StopSending, 0, 55));
        Assert.Equal([0, 55, 30_000], Assert.Single(client.Heard, static h => h.Type == FrameType.ResetStream).Numbers);
        await Assert.ThrowsAnyAsync<IOException>(async () => await stream.WriteAsync(new byte[1], isLast: true));
        client.Say(Frame(FrameType.MaxStreamData, 0, 100_000));
        Assert.Equal(30_000, client.Sent(0).Bytes.Length);
    }

    /// <summary>What nobody ends is not taken for whole: the client sees that it is not.</summary>
    [Fact]
    public async Task A_stream_that_is_left_is_cut()
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = await AcceptAsync(client);
        await stream.WriteAsync(new byte[10], isLast: false);
        client.Hear();
        await stream.DisposeAsync();
        client.Hear();
        Assert.Equal([0, (long)Http3Error.RequestCancelled, 10], Assert.Single(client.Heard, static h => h.Type == FrameType.ResetStream).Numbers);
        Assert.Equal([0, (long)Http3Error.RequestCancelled], Assert.Single(client.Heard, static h => h.Type == FrameType.StopSending).Numbers);
    }

    /// <summary>4.6: the server begins as many streams as the client takes, and waits for more.</summary>
    [Fact]
    public async Task The_server_begins_no_more_streams_than_it_may()
    {
        QuicClient client = Client(parameters: Parameters(oneWayStreams: 1)).Connect();
        IQuicStream first = await client.Link.OpenAsync();
        await first.WriteAsync(new byte[] { 1, 2 }, isLast: true);
        client.Say(Frame(FrameType.MaxStreams, 5)); // those are of the other kind
        ValueTask<IQuicStream> waits = client.Link.OpenAsync();
        Assert.False(waits.IsCompleted);
        Assert.Equal([1, 2], client.Sent(3).Bytes);
        client.Say([.. Frame(FrameType.MaxOneWayStreams, 2), .. Frame(FrameType.MaxOneWayStreams, 1)]); // which takes nothing back
        Assert.Equal(7, (await waits.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Id);
    }

    // ---- What came, and what is told of it --------------------------------------------------------------------------------------

    private static long[][] Acks(QuicClient client) => [.. client.Heard.Where(static h => h is { Type: FrameType.Ack, Space: Application }).Select(static h => h.Numbers)];

    /// <summary>13.2: every second packet is acknowledged at once, and one alone after 25 ms; one that is not in its place, at once.</summary>
    [Fact]
    public void Packets_are_acknowledged_in_time()
    {
        QuicClient client = Client().Connect();
        client.Say(FrameType.Ping);
        Assert.Empty(Acks(client));
        Assert.Equal(client.Now + 25_000, client.Link.LookAt);
        client.Now += 8_000;
        client.Say(FrameType.Ping);
        Assert.Equal([[1, 0, 0, 1]], Acks(client));
        client.Say(FrameType.Ping);
        client.Now += 24_000;
        client.Hear();
        Assert.Single(Acks(client));
        client.Now += 1_000;
        client.Hear();
        Assert.Equal([2, 25_000 >> 3, 0, 2], Acks(client)[1]);
        client.Send(client.Packet(Application, [FrameType.Ping], number: 5));
        client.Hear();
        Assert.Equal([5, 0, 1, 0, 1, 2], Acks(client)[2]); // 5, and 0 to 2
        client.Send(client.Packet(Application, [FrameType.Ping], number: 4));
        client.Hear();
        Assert.Equal([5, 0, 1, 1, 0, 2], Acks(client)[3]);
        client.AcknowledgeAll();
        Assert.InRange(client.Link.LookAt - client.Now, 1_000_000, long.MaxValue); // nothing to do for now
    }

    /// <summary>13.2.1: what only acknowledges is not acknowledged: two ends would go on for ever.</summary>
    [Fact]
    public void An_acknowledgment_has_no_answer()
    {
        QuicClient client = Client().Connect();
        int datagrams = client.Datagrams.Count;
        for (int i = 0; i < 5; i++)
            client.AcknowledgeAll();
        client.Now += 1_000_000;
        client.Hear();
        Assert.Equal(datagrams, client.Datagrams.Count);
    }

    /// <summary>13.2.4: once the client has heard of its packets, it is not told of them again.</summary>
    [Fact]
    public void What_the_client_has_heard_is_not_told_again()
    {
        QuicClient client = Client().Connect();
        client.Say(FrameType.Ping);
        client.Say(FrameType.Ping);
        client.AcknowledgeAll();
        client.Say(FrameType.Ping);
        client.Say(FrameType.Ping);
        Assert.Equal([[1, 0, 0, 1], [4, 0, 0, 2]], Acks(client));
    }

    /// <summary>12.3: a packet that comes twice is taken once.</summary>
    [Fact]
    public void A_packet_counts_once()
    {
        QuicClient client = Client().Connect();
        byte[] packet = client.Packet(Application, [FrameType.PathChallenge, 1, 2, 3, 4, 5, 6, 7, 8]);
        client.Send([.. packet]);
        client.Hear();
        client.Send([.. packet]);
        client.Hear();
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Assert.Single(client.Heard, static h => h.Type == FrameType.PathResponse).Bytes);
        client.Say(FrameType.Ping);
        client.AcknowledgeAll(); // the server need not remember the packet any more
        client.Send([.. packet]);
        client.Hear();
        Assert.Single(client.Heard, static h => h.Type == FrameType.PathResponse);
    }

    /// <summary>5.1.2: a client that gives up its name is called by the next, and hears that the first is not used any more.</summary>
    [Fact]
    public void A_client_may_change_its_name()
    {
        QuicClient client = Client().Connect();
        byte[] New(byte sequence, byte before, byte first) => [FrameType.NewConnectionId, sequence, before, 4, first, 2, 2, 2, .. new byte[16]];
        client.Say(New(1, 0, 91));
        client.Say(New(1, 0, 91)); // twice
        client.Send(client.Packet(Application, New(2, 1, 92)));
        var datagram = new byte[1200];
        int length = client.Write(datagram, client.Now, out _, out _);
        Assert.Equal([91, 2, 2, 2], datagram[1..5]);
        Assert.True(client.Keys!.TryOpen(datagram.AsSpan(0, length), 5, client.Numbers[Application][^1], out _, out ReadOnlySpan<byte> payload));
        Assert.True(payload.IndexOf((ReadOnlySpan<byte>)[FrameType.RetireConnectionId, 0]) >= 0);
    }

    /// <summary>
    /// 5.1.2, and CVE-2024-22189: a client that wants its name given up again and again, and never says that it has heard so, has the server remember them all. A few wait, and the next ends the connection,
    /// whether the server had the time to tell of the others or not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_client_that_changes_its_name_all_the_time_is_cut(bool isTold)
    {
        QuicClient client = Client().Connect();
        var datagram = new byte[1200];
        long largest = client.Numbers[Application][^1];
        bool isOver = false;
        int names = 0;
        while (!isOver && names < 5_000)
        {
            names++;
            client.Send(client.Packet(Application, [FrameType.NewConnectionId, .. Number(names), .. Number(names), 4, 91, 0, (byte)(names >> 8), (byte)names, .. new byte[16]]));
            client.Now += 1_000;
            if (!isTold && names < 40)
                continue;
            for (int length; (length = client.Write(datagram, client.Now, out _, out _)) > 0;)
            {
                Assert.True(client.Keys!.TryOpen(datagram.AsSpan(0, length), 5, largest, out largest, out ReadOnlySpan<byte> payload)); // by any of its names, which all have four bytes
                isOver |= payload.IndexOf((ReadOnlySpan<byte>)[FrameType.Close, (byte)QuicError.ConnectionIdLimit]) >= 0;
            }
        }

        Assert.True(isOver && client.Link.IsOver);
        Assert.InRange(names, 33, 1_000);
    }

    /// <summary>8.2.2, CVE-2023-49295 and CVE-2023-6193: whoever asks thousands of times whether the server is there gets a few answers, and may ask again.</summary>
    [Fact]
    public void Thousands_of_questions_have_a_few_answers()
    {
        QuicClient client = Client().Connect();
        client.HearAll();
        client.Heard.Clear();
        client.Datagrams.Clear();
        byte[] questions = [.. Enumerable.Range(0, 100).SelectMany(static i => new byte[] { FrameType.PathChallenge, 1, 2, 3, 4, 5, 6, 7, (byte)i })];
        for (int i = 0; i < 100; i++)
            client.Send(client.Packet(Application, questions));
        client.Hear();
        Assert.InRange(client.Heard.Count(static h => h.Type == FrameType.PathResponse), 1, 4);
        Assert.InRange(client.Datagrams.Count, 1, 3);
        client.Say(FrameType.PathChallenge, 8, 7, 6, 5, 4, 3, 2, 1);
        Assert.Equal([8, 7, 6, 5, 4, 3, 2, 1], client.Heard.Last(static h => h.Type == FrameType.PathResponse).Bytes);
        Assert.Empty(client.Ends);
    }

    // ---- The end ----------------------------------------------------------------------------------------------------------------

    /// <summary>10.2: the client is told why it is over, once; and again when it goes on, less and less often.</summary>
    [Fact]
    public async Task The_server_ends_the_connection()
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = await AcceptAsync(client);
        await stream.ReadAsync(new byte[1]);
        ValueTask<int> waits = stream.ReadAsync(new byte[1]);
        client.Link.Close(0x100);
        await Assert.ThrowsAnyAsync<IOException>(async () => await waits);
        Assert.Null(await client.Link.AcceptAsync());
        await Assert.ThrowsAnyAsync<IOException>(async () => await client.Link.OpenAsync());
        client.Hear();
        Assert.Equal([(Application, FrameType.CloseByApplication, 0x100L)], client.Ends);
        for (int i = 0; i < 100; i++)
            client.Say(FrameType.Ping);
        Assert.Equal(8, client.Ends.Length); // for 1, 2, 4... 64 datagrams
    }

    /// <summary>10.2.2: when the client says that it is over, nothing more is said.</summary>
    [Fact]
    public async Task The_client_ends_the_connection()
    {
        QuicClient client = Client().Connect();
        client.Say(Stream(0, 0, [1]));
        IQuicStream stream = await AcceptAsync(client);
        int datagrams = client.Datagrams.Count;
        client.Say([.. Frame(FrameType.CloseByApplication, 0x100, 2), 65, 66]);
        await Assert.ThrowsAnyAsync<IOException>(async () => await stream.WriteAsync(new byte[10], isLast: true));
        Assert.Null(await client.Link.AcceptAsync());
        for (int i = 0; i < 10; i++)
            client.Say(FrameType.Ping);
        Assert.Equal(datagrams, client.Datagrams.Count);
    }

    /// <summary>10.2.3: before the end of the handshake, the client is told by all the keys that it may have, and nothing of what the application means by it.</summary>
    [Fact]
    public async Task An_end_during_the_handshake_is_told_by_all_keys()
    {
        QuicClient client = Client();
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        client.Send(new byte[1200]);
        client.Link.Close(0x10C);
        client.Hear();
        Assert.Equal([(Initial, FrameType.Close, (long)QuicError.Application), (Handshake, FrameType.Close, (long)QuicError.Application)], client.Ends);
    }
}
