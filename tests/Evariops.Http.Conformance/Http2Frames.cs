using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Evariops.Http.Hosting;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Conformance;

/// <summary>What RFC 9113 wants of the frames of a client: each wrong one ends the connection or its stream, with the error that the RFC names.</summary>
public sealed class Http2Frames
{
    private const byte Priority = 2, PushPromise = 5, Continuation = 9;
    private const byte Ack = 1, Padded = 8, HasPriority = 0x20;
    private const int Protocol = 1, FlowControl = 3, StreamClosed = 5, FrameSize = 6, Refused = 7, Compression = 9, Calm = 11;

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/waits", static _ => new ValueTask(new TaskCompletionSource().Task))
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, new byte[100_000]);
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1_000_000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Number(body.Length);
        });

    // ---- The client --------------------------------------------------------------------------------------------

    private static byte[] Begins(int stream, byte flags, params byte[][] fields) => Frame(Headers, flags, stream, [.. fields.SelectMany(static f => f)]);

    private static byte[][] Request(string method = "GET", string path = "/") =>
        [Literal(":method", method), Literal(":scheme", "http"), Literal(":path", path), Literal(":authority", "a")];

    /// <summary>A request that has a body, which is to come.</summary>
    private static byte[] Post(int stream) => Begins(stream, EndHeaders, Request("POST"));

    private static byte[] Number(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Setting(ushort id, uint value) => [(byte)(id >> 8), (byte)id, .. Number(value)];

    private static async Task<(EngineConnection Connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> Frames)> SendAsync(params byte[][] frames)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(Preface);
        connection.TakeAnswer();
        await connection.SendAsync([.. frames.SelectMany(static f => f)]);
        return (connection, Read(connection.TakeAnswer()));
    }

    private static int ErrorOf(byte[] payload) => BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(payload.Length - 4));

    // ---- Errors of the connection ------------------------------------------------------------------------------

    public static TheoryData<string, int, byte[][]> WrongForTheConnection => new()
    {
        { "4.2: a frame larger than is allowed", FrameSize, [Frame(Data, 0, 1, new byte[16_385])] },
        { "4.3: headers that cannot be decoded", Compression, [Begins(1, EndHeaders | EndStream, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF])] },
        { "5.1: DATA on a stream that never was", Protocol, [Frame(Data, EndStream, 1, [])] },
        { "5.1: RST_STREAM on a stream that never was", Protocol, [Frame(RstStream, 0, 1, Number(8))] },
        { "5.1: WINDOW_UPDATE on a stream that never was", Protocol, [Frame(WindowUpdate, 0, 1, Number(1))] },
        { "5.1: CONTINUATION of nothing", Protocol, [Frame(Continuation, EndHeaders, 1, [])] },
        { "5.1: HEADERS on a stream that ended", StreamClosed, [Get(1, "/"), Get(1, "/")] },
        { "5.1.1: a stream of an even number", Protocol, [Get(2, "/")] },
        { "5.1.1: a stream lower than the last", Protocol, [Get(5, "/"), Get(3, "/")] },
        { "6.1: DATA on no stream", Protocol, [Frame(Data, 0, 0, [1])] },
        { "6.1: padding as long as its frame", Protocol, [Post(1), Frame(Data, Padded, 1, [3, 0, 0])] },
        { "6.2: HEADERS on no stream", Protocol, [Get(0, "/")] },
        { "6.2: padding as long as its frame", Protocol, [Frame(Headers, Padded | EndHeaders, 1, [5, 0, 0])] },
        { "6.2: another frame among the headers", Protocol, [Begins(1, EndStream, Request()), Frame(Ping, 0, 0, new byte[8])] },
        { "6.2: headers of another stream among them", Protocol, [Begins(1, EndStream, Request()), Frame(Continuation, EndHeaders, 3, [])] },
        { "5.5: an unknown frame among the headers", Protocol, [Begins(1, EndStream, Request()), Frame(0x42, 0, 1, [])] },
        { "6.3: PRIORITY on no stream", Protocol, [Frame(Priority, 0, 0, new byte[5])] },
        { "6.4: RST_STREAM on no stream", Protocol, [Frame(RstStream, 0, 0, Number(8))] },
        { "6.4: RST_STREAM of another size", FrameSize, [Post(1), Frame(RstStream, 0, 1, new byte[3])] },
        { "6.5: SETTINGS on a stream", Protocol, [Frame(Settings, 0, 1, [])] },
        { "6.5: SETTINGS of another size", FrameSize, [Frame(Settings, 0, 0, new byte[5])] },
        { "6.5: an acknowledgment that says something", FrameSize, [Frame(Settings, Ack, 0, Setting(3, 1))] },
        { "6.5.2: ENABLE_PUSH of 2", Protocol, [Frame(Settings, 0, 0, Setting(2, 2))] },
        { "6.5.2: INITIAL_WINDOW_SIZE too large", FlowControl, [Frame(Settings, 0, 0, Setting(4, 0x80000000))] },
        { "6.5.2: MAX_FRAME_SIZE too small", Protocol, [Frame(Settings, 0, 0, Setting(5, 16_383))] },
        { "6.5.2: MAX_FRAME_SIZE too large", Protocol, [Frame(Settings, 0, 0, Setting(5, 0x1000000))] },
        { "6.6: a client does not push", Protocol, [Frame(PushPromise, EndHeaders, 1, Number(2))] },
        { "6.7: PING on a stream", Protocol, [Frame(Ping, 0, 1, new byte[8])] },
        { "6.7: PING of another size", FrameSize, [Frame(Ping, 0, 0, new byte[7])] },
        { "6.8: GOAWAY on a stream", Protocol, [Frame(GoAway, 0, 1, new byte[8])] },
        { "6.9: WINDOW_UPDATE of nothing", Protocol, [Frame(WindowUpdate, 0, 0, Number(0))] },
        { "6.9: WINDOW_UPDATE of another size", FrameSize, [Frame(WindowUpdate, 0, 0, new byte[3])] },
        { "6.9.1: a window too large", FlowControl, [Frame(WindowUpdate, 0, 0, Number(int.MaxValue))] },
        { "6.9.2: a stream's window too large by a setting", FlowControl, [Get(1, "/waits"), Frame(WindowUpdate, 0, 1, Number(int.MaxValue - 65_535)), Frame(Settings, 0, 0, Setting(4, 65_536))] },
        { "6.9.2: the same, though the next setting makes it small", FlowControl, [Get(1, "/waits"), Frame(WindowUpdate, 0, 1, Number(int.MaxValue - 65_535)), Frame(Settings, 0, 0, [.. Setting(4, 65_536), .. Setting(4, 0)])] },
        { "10.5.1: headers without end", Calm, [Begins(1, EndStream, Request()), .. Enumerable.Repeat(Frame(Continuation, 0, 1, new byte[16_384]), 5)] },
        { "10.5: thousands of resets (CVE-2023-44487)", Calm, [.. Enumerable.Range(0, 2_000).SelectMany(static i => new[] { Get(2 * i + 1, "/waits"), Frame(RstStream, 0, 2 * i + 1, Number(8)) })] },
        { "10.5: thousands of pings (CVE-2019-9512)", Calm, [.. Enumerable.Repeat(Frame(Ping, 0, 0, new byte[8]), 11_000)] },
        { "10.5: thousands of priorities (CVE-2019-9513)", Calm, [Get(1, "/waits"), .. Enumerable.Range(0, 11_000).Select(static i => Frame(Priority, 0, 1, [.. Number((uint)(2 * i + 3)), 15]))] },
        { "10.5: thousands of settings (CVE-2019-9515)", Calm, [.. Enumerable.Repeat(Frame(Settings, 0, 0, []), 11_000)] },
        { "10.5.1: hundreds of heads that are too large", Calm, [.. Enumerable.Range(0, 150).Select(static i => Begins(2 * i + 1, EndHeaders | EndStream, [.. Request(), .. Enumerable.Repeat(Literal("x", new string('a', 120)), 100), .. Enumerable.Repeat(Literal("y", "b"), 5)]))] },
        { "10.5: thousands of empty frames (CVE-2019-9518)", Calm, [Get(1, "/waits"), .. Enumerable.Repeat(Frame(Data, 0, 1, []), 11_000)] },
    };

    [Theory]
    [MemberData(nameof(WrongForTheConnection))]
    public async Task A_wrong_frame_ends_the_connection(string what, int error, byte[][] frames)
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(frames);
        (byte _, byte _, int stream, byte[] payload) = Assert.Single(got, static f => f.Type == GoAway);
        Assert.True((0, error) == (stream, ErrorOf(payload)), $"{what}: {ErrorOf(payload)}");
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // once what it had to say was taken
    }

    // ---- Errors of a stream ------------------------------------------------------------------------------------

    public static TheoryData<string, int, byte[][]> WrongForTheStream => new()
    {
        { "5.1: DATA after the end of the stream", StreamClosed, [Get(1, "/waits"), Frame(Data, 0, 1, [1])] },
        { "6.3: PRIORITY of another size", FrameSize, [Get(1, "/waits"), Frame(Priority, 0, 1, new byte[4])] },
        { "6.9: a stream's WINDOW_UPDATE of nothing", Protocol, [Get(1, "/waits"), Frame(WindowUpdate, 0, 1, Number(0))] },
        { "6.9.1: a stream's window too large", FlowControl, [Get(1, "/waits"), Frame(WindowUpdate, 0, 1, Number(int.MaxValue))] },
        { "8.1: a second head that does not end the stream", Protocol, [Post(1), Begins(1, EndHeaders, Literal("x", "a"))] },
        { "8.1: a pseudo-header among trailers", Protocol, [Post(1), Begins(1, EndHeaders | EndStream, Literal(":path", "/"))] },
        { "8.1.1: more body than was told", Protocol, [Begins(1, EndHeaders, [.. Request("POST"), Literal("content-length", "1")]), Frame(Data, EndStream, 1, [1, 2])] },
        { "8.1.1: less body than was told", Protocol, [Begins(1, EndHeaders, [.. Request("POST"), Literal("content-length", "3")]), Frame(Data, EndStream, 1, [1, 2])] },
        { "8.1.1: a body that was told and is not there", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request("POST"), Literal("content-length", "3")])] },
        { "8.2.1: a name in upper case", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("X", "a")])] },
        { "8.2.1: a name with a space", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("x y", "a")])] },
        { "8.2.1: an empty name", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("", "a")])] },
        { "8.2.1: a value of two lines", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("x", "a\r\nb")])] },
        { "8.2.1: a value that begins with a space", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("x", " a")])] },
        { "8.2.1: a value that ends with a tab", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("x", "a\t")])] },
        { "8.2.1: a value that is a space", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("x", " ")])] },
        { "8.2.1: a value with a NUL", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("x", "a\0b")])] },
        { "8.2.2: connection", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("connection", "close")])] },
        { "8.2.2: transfer-encoding", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("transfer-encoding", "chunked")])] },
        { "8.2.2: te of anything but trailers", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal("te", "gzip")])] },
        { "8.5: CONNECT with a path, and no protocol", Protocol, [Begins(1, EndHeaders | EndStream, Request("CONNECT"))] },
        { "8.3: an unknown pseudo-header", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal(":other", "a")])] },
        { "8.3: a pseudo-header of responses", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal(":status", "200")])] },
        { "8.3: a pseudo-header after a field", Protocol, [Begins(1, EndHeaders | EndStream, Literal(":method", "GET"), Literal(":scheme", "http"), Literal("x", "a"), Literal(":path", "/"))] },
        { "8.3.1: no method", Protocol, [Begins(1, EndHeaders | EndStream, Request()[1..])] },
        { "8.3.1: no scheme", Protocol, [Begins(1, EndHeaders | EndStream, Literal(":method", "GET"), Literal(":path", "/"))] },
        { "8.3.1: an empty scheme", Protocol, [Begins(1, EndHeaders | EndStream, Literal(":method", "GET"), Literal(":scheme", ""), Literal(":path", "/"))] },
        { "8.3.1: a scheme that is none", Protocol, [Begins(1, EndHeaders | EndStream, Literal(":method", "GET"), Literal(":scheme", "$fail"), Literal(":path", "/"))] },
        { "8.3.1: no path", Protocol, [Begins(1, EndHeaders | EndStream, Request()[..2])] },
        { "8.3.1: an empty path", Protocol, [Begins(1, EndHeaders | EndStream, Request(path: ""))] },
        { "8.3.1: a path that is none", Protocol, [Begins(1, EndHeaders | EndStream, Request(path: "a"))] },
        { "8.3.1: two methods", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal(":method", "GET")])] },
        { "8.3.1: two paths", Protocol, [Begins(1, EndHeaders | EndStream, [.. Request(), Literal(":path", "/")])] },
        { "8.3.1: an authority with a user", Protocol, [Begins(1, EndHeaders | EndStream, Literal(":method", "GET"), Literal(":scheme", "http"), Literal(":path", "/"), Literal(":authority", "u@a"))] },
    };

    /// <summary>The others go on: the next request is answered.</summary>
    [Theory]
    [MemberData(nameof(WrongForTheStream))]
    public async Task A_wrong_stream_ends_alone(string what, int error, byte[][] frames)
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(frames);
        (byte _, byte _, int stream, byte[] payload) = Assert.Single(got, static f => f.Type == RstStream);
        Assert.True((1, error) == (stream, ErrorOf(payload)), $"{what}: {ErrorOf(payload)}");
        Assert.DoesNotContain(got, static f => f.Type is GoAway or Headers);
        await connection.SendAsync(Get(3, "/"));
        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: Data, Stream: 3 } && f.Payload.AsSpan().SequenceEqual("root"u8));
    }

    // ---- What is right -----------------------------------------------------------------------------------------

    public static TheoryData<string, byte[][]> Right => new()
    {
        { "4.1: flags that mean nothing", [Frame(Headers, EndStream | EndHeaders | 0xC2, 1, [.. Request().SelectMany(static f => f)])] },
        { "5.5: a frame of an unknown type", [Frame(0x42, 0xFF, 0, new byte[100]), Get(1, "/")] },
        { "6.2: padding", [Frame(Headers, EndStream | EndHeaders | Padded, 1, [2, .. Request().SelectMany(static f => f), 0, 0])] },
        { "6.2: a priority", [Frame(Headers, EndStream | EndHeaders | HasPriority, 1, [0, 0, 0, 0, 15, .. Request().SelectMany(static f => f)])] },
        { "6.3: a priority of a stream to come", [Frame(Priority, 0, 1, [0, 0, 0, 0, 15]), Get(1, "/")] },
        { "6.10: headers in three frames", [Begins(1, EndStream, Request()[..1]), Frame(Continuation, 0, 1, Request()[1]), Frame(Continuation, EndHeaders, 1, [.. Request()[2], .. Request()[3]])] },
        { "6.5.2: a setting that is not known", [Frame(Settings, 0, 0, Setting(0x99, 7)), Get(1, "/")] },
        { "8.2.2: te of trailers", [Begins(1, EndStream | EndHeaders, [.. Request(), Literal("te", "trailers")])] },
        { "8.3.1: no authority", [Begins(1, EndStream | EndHeaders, Request()[..3])] },
    };

    [Theory]
    [MemberData(nameof(Right))]
    public async Task What_is_right_is_served(string what, byte[][] frames)
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(frames);
        Assert.True(got.Exists(static f => f is { Type: Data, Stream: 1, Flags: EndStream } && f.Payload.AsSpan().SequenceEqual("root"u8)), what);
        Assert.False(connection.Served.IsCompleted);
    }

    /// <summary>3.4.</summary>
    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\rX")]
    public async Task What_does_not_begin_as_HTTP2_is_not_served(string start)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(start);
        Assert.True(connection.Served.IsCompleted);
        var late = new EngineConnection(s_router, isHttp2: true);
        await late.SendAsync([.. Preface.AsSpan(0, 24), .. Get(1, "/")]); // no settings
        Assert.Equal(Protocol, ErrorOf(Assert.Single(Read(late.TakeAnswer()), static f => f.Type == GoAway).Payload));
    }

    /// <summary>3.4, 6.5.3 and 6.7.</summary>
    [Fact]
    public async Task Settings_and_pings_are_acknowledged()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(Preface);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = Read(connection.TakeAnswer());
        Assert.Equal((Settings, (byte)0), (got[0].Type, got[0].Flags)); // the server's own, first of all
        Assert.Contains(got, static f => f is { Type: Settings, Flags: Ack, Payload.Length: 0 });
        await connection.SendAsync(Frame(Ping, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Assert.Single(Read(connection.TakeAnswer()), static f => f is { Type: Ping, Flags: Ack }).Payload);
        await connection.SendAsync(Frame(Ping, Ack, 0, new byte[8]));
        Assert.Empty(connection.TakeAnswer());
    }

    /// <summary>RFC 9110, 10.1.1: a client that asks whether to send its body is told to when the body is wanted, and not when it is not.</summary>
    [Fact]
    public async Task A_client_that_waits_to_send_is_told_to()
    {
        byte[] expects = Literal("expect", "100-continue");
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(Begins(1, EndHeaders, [.. Request("POST"), expects]), Begins(3, EndHeaders, [.. Request("POST", "/none"), expects]));
        Assert.Equal([0x08, 3, (byte)'1', (byte)'0', (byte)'0'], Assert.Single(got, static f => f is { Type: Headers, Stream: 1 }).Payload);
        Assert.Equal("404", Encoding.ASCII.GetString(Assert.Single(got, static f => f is { Type: Headers, Stream: 3 }).Payload, 2, 3));
        await connection.SendAsync(Frame(Data, EndStream, 1, [1, 2, 3]));
        got = Read(connection.TakeAnswer());
        Assert.Equal(0x88, Assert.Single(got, static f => f is { Type: Headers, Stream: 1 }).Payload[0]);
        Assert.Contains(got, static f => f is { Type: Data, Stream: 1, Payload: [(byte)'3'] });
    }

    /// <summary>5.1.2: as many as the server said, which its settings tell.</summary>
    [Fact]
    public async Task One_stream_too_many_is_refused_and_may_be_asked_again()
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync([.. Enumerable.Range(0, 257).Select(static i => Get(2 * i + 1, "/waits"))]);
        Assert.Equal((513, Refused), (Assert.Single(got).Stream, ErrorOf(got[0].Payload)));
        Assert.False(connection.Served.IsCompleted);
    }

    /// <summary>6.9: no more than the client takes, of the stream and of the connection; then as it opens them, and as its settings change them (6.9.2).</summary>
    [Fact]
    public async Task A_response_follows_the_windows_of_its_client()
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(Frame(Settings, 0, 0, Setting(4, 10)), Get(1, "/large"));
        Assert.Equal(10, Sum(got));
        await connection.SendAsync(Frame(WindowUpdate, 0, 1, Number(5)));
        Assert.Equal(5, Sum(Read(connection.TakeAnswer())));
        await connection.SendAsync(Frame(Settings, 0, 0, Setting(4, 0))); // -15 now
        await connection.SendAsync(Frame(WindowUpdate, 0, 1, Number(15)));
        Assert.Equal(5, Sum(Read(connection.TakeAnswer()))); // 15 were given, 10 taken back
        await connection.SendAsync(Frame(WindowUpdate, 0, 1, Number(1_000_000)));
        got = Read(connection.TakeAnswer());
        Assert.Equal(65_535 - 20, Sum(got)); // that of the connection
        Assert.All(got.Where(static f => f.Type == Data), static f => Assert.True(f.Payload.Length <= 16_384));
        await connection.SendAsync(Frame(WindowUpdate, 0, 0, Number(1_000_000)));
        got = Read(connection.TakeAnswer());
        Assert.Equal(100_000 - 65_535, Sum(got));
        Assert.Equal(EndStream, got[^1].Flags);

        static int Sum(List<(byte Type, byte Flags, int Stream, byte[] Payload)> frames) => frames.Where(static f => f.Type == Data).Sum(static f => f.Payload.Length);
    }

    /// <summary>6.5.3: settings hold in their order, and so the last of those of a kind.</summary>
    [Fact]
    public async Task Of_several_windows_in_a_frame_the_last_holds()
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(Frame(Settings, 0, 0, Setting(4, 0)), Get(1, "/large"));
        Assert.DoesNotContain(got, static f => f.Type == Data);
        await connection.SendAsync(Frame(Settings, 0, 0, [.. Setting(4, 5_000), .. Setting(4, 1), .. Setting(4, 10)]));
        Assert.Equal(10, Assert.Single(Read(connection.TakeAnswer()), static f => f.Type == Data).Payload.Length);
    }

    /// <summary>6.9.1: the server gives back what it reads, and what it does not allow is an error.</summary>
    [Fact]
    public async Task A_body_is_received_within_the_windows_of_the_server()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Post(1)]);
        byte[] piece = Frame(Data, 0, 1, new byte[16_000]);
        long given = 0;
        for (int i = 0; i < 60; i++)
            await connection.SendAsync(piece);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = Read(connection.TakeAnswer());
        given = got.Where(static f => f is { Type: WindowUpdate, Stream: 1 }).Sum(static f => (long)BinaryPrimitives.ReadInt32BigEndian(f.Payload));
        Assert.True(given > 0);
        await connection.SendAsync(Frame(Data, EndStream, 1, []));
        Assert.Contains(Read(connection.TakeAnswer()), static f => f.Type == Data && f.Payload.AsSpan().SequenceEqual("960000"u8));

        (EngineConnection _, got) = await SendAsync([Get(1, "/waits"), Begins(3, EndHeaders, Request("GET", "/waits")), .. Enumerable.Repeat(Frame(Data, 0, 3, new byte[16_384]), 60)]); // nobody reads them
        Assert.Contains(got, static f => f.Type is RstStream or GoAway && ErrorOf(f.Payload) == FlowControl);
    }

    [Fact]
    public async Task Frames_are_the_same_wherever_they_are_cut()
    {
        byte[] sent = [.. Preface, .. Post(1), .. Frame(Data, 0, 1, "abc"u8.ToArray()), .. Frame(Data, EndStream | Padded, 1, [1, .. "de"u8, 0]), .. Get(3, "/")];
        for (int cut = 1; cut < sent.Length; cut++)
        {
            var connection = new EngineConnection(s_router, isHttp2: true);
            await connection.SendAsync(sent[..cut]);
            await connection.SendAsync(sent[cut..]);
            string[] bodies = [.. Read(connection.TakeAnswer()).Where(static f => f.Type == Data).OrderBy(static f => f.Stream).Select(static f => Encoding.ASCII.GetString(f.Payload))];
            Assert.Equal(["5", "root"], bodies);
        }
    }

    // ---- Reproductions of CVEs ------------------------------------------------------------------------------------

    /// <summary>What a client may send for the server to reset the stream itself.</summary>
    private static readonly Dictionary<string, Func<int, byte[]>> s_resets = new()
    {
        // CVE-2025-8671, "MadeYouReset": of a request that runs. The sixth way, a second head, ends the connection at once: it is among the wrong frames above
        ["a window of nothing more"] = static id => [.. Get(id, "/waits"), .. Frame(WindowUpdate, 0, id, Number(0))],
        ["a window too large"] = static id => [.. Get(id, "/waits"), .. Frame(WindowUpdate, 0, id, Number(int.MaxValue))],
        ["a priority of another size"] = static id => [.. Get(id, "/waits"), .. Frame(Priority, 0, id, new byte[4])],
        ["a priority of the stream on itself"] = static id => [.. Get(id, "/waits"), .. Frame(Priority, 0, id, [.. Number((uint)id), 15])],
        ["a body behind its end"] = static id => [.. Get(id, "/waits"), .. Frame(Data, 0, id, [1])],
        ["a longer body than was told"] = static id => [.. Begins(id, EndHeaders, [.. Request("POST"), Literal("content-length", "1")]), .. Frame(Data, 0, id, [1, 2])],
        // CVE-2019-9514: of requests that are none
        ["a field without a name"] = static id => Begins(id, EndHeaders | EndStream, [.. Request(), Literal("", "a")]),
        ["no path"] = static id => Begins(id, EndHeaders | EndStream, Request()[..2]),
    };

    public static TheoryData<string> Resets => [.. s_resets.Keys];

    /// <summary>
    /// The client takes back nothing, and has the server do it: the stream is over for both, and whoever serves it goes on. Each time costs as much as a reset of the client's, so that no more run than if it
    /// had been one (CVE-2023-44487).
    /// </summary>
    [Theory]
    [MemberData(nameof(Resets))]
    public async Task Who_has_the_server_reset_streams_all_the_time_is_cut(string what)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(Preface);
        connection.TakeAnswer();
        int streams = 0, resets = 0;
        byte[]? end = null;
        while (end is null && streams < 3_000)
        {
            await connection.SendAsync(s_resets[what](2 * streams++ + 1));
            foreach ((byte type, _, _, byte[] payload) in Read(connection.TakeAnswer()))
            {
                resets += type == RstStream ? 1 : 0;
                end = type == GoAway ? payload : end;
            }
        }

        Assert.NotNull(end);
        Assert.Equal((Calm, streams), (ErrorOf(end), resets));
        Assert.InRange(streams, 900, 1_200);
    }

    /// <summary>
    /// CVE-2026-49975: a block says a large field of the table again and again, a byte for each. What it would make is never made: up to 32 KB it is a head, up to four times that it is told that it is too
    /// large, and behind that nothing more is read.
    /// </summary>
    [Theory]
    [InlineData(5, 200)]
    [InlineData(10, 431)]
    [InlineData(16_000, 0)] // 62 MB
    public async Task A_field_that_is_said_thousands_of_times_is_not_made_so(int times, int status)
    {
        const byte Newest = 0x80 | 62; // the first index behind the table of the protocol
        byte[] large = [0x40, 1, (byte)'x', 0x7F, 0xBD, 0x1D, .. new byte[3_900].Select(static _ => (byte)'a')]; // 3,900 is 127, and 61 and 29 times 128
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(Begins(1, EndHeaders | EndStream, [.. Request(), large]));
        Assert.Contains(got, static f => f is { Type: Data, Stream: 1 });

        byte[] again = Begins(3, EndHeaders | EndStream, [.. Request(), [.. Enumerable.Repeat(Newest, times)]]);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Task sending = connection.SendAsync(again);
        Assert.True(sending.IsCompleted); // the server has read it, on this thread
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200_000);
        await sending;
        got = Read(connection.TakeAnswer());
        if (status == 0)
        {
            Assert.Equal(Calm, ErrorOf(Assert.Single(got, static f => f.Type == GoAway).Payload));
            return;
        }

        byte[] head = Assert.Single(got, static f => f is { Type: Headers, Stream: 3 }).Payload;
        Assert.Equal(status, head[0] == 0x88 ? 200 : int.Parse(head.AsSpan(2, 3), System.Globalization.CultureInfo.InvariantCulture)); // a name of the table, and three digits
        await connection.SendAsync(Get(5, "/"));
        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: Data, Stream: 5 });
    }

    /// <summary>CVE-2019-9511: a client that takes a response byte after byte gets no more frames than it asks for, and nothing is sent in small pieces that it has asked for together.</summary>
    [Fact]
    public async Task A_client_that_takes_a_byte_at_a_time_costs_as_little_as_it_asks()
    {
        (EngineConnection connection, _) = await SendAsync(Frame(Settings, 0, 0, Setting(4, 0)), Get(1, "/large"));
        byte[] one = Frame(WindowUpdate, 0, 1, Number(1));
        for (int i = 0; i < 100; i++)
        {
            await connection.SendAsync(one);
            Assert.Equal([1], Assert.Single(Read(connection.TakeAnswer())).Payload.Select(static _ => 1));
        }

        await connection.SendAsync([.. Enumerable.Repeat(one, 1_000).SelectMany(static f => f)]);
        Assert.Equal(1_000, Assert.Single(Read(connection.TakeAnswer())).Payload.Length);
        Assert.False(connection.Served.IsCompleted);
    }

    /// <summary>CVE-2025-8671: a stream opened, reset, and opened again at the same identifier — the server refuses the second.</summary>
    [Fact]
    public async Task A_stream_opened_and_reset_is_not_opened_again()
    {
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(Get(1, "/waits"), Frame(RstStream, 0, 1, Number(8)), Get(1, "/"));
        Assert.Contains(got, static f => f.Type == GoAway && ErrorOf(f.Payload) == StreamClosed);
    }

    /// <summary>CVE-2024-27316: the headers of a request in thousands of frames of a byte each, which stay below what they may hold together.</summary>
    [Fact]
    public async Task A_flood_of_small_continuations_is_cut()
    {
        byte[][] frames = [Begins(1, EndStream, Request()), .. Enumerable.Repeat(Frame(Continuation, 0, 1, [0]), 11_000)];
        (EngineConnection connection, List<(byte Type, byte Flags, int Stream, byte[] Payload)> got) = await SendAsync(frames);
        Assert.Contains(got, static f => f.Type == GoAway && ErrorOf(f.Payload) == Calm);
    }

    /// <summary>
    /// CVE-2020-11080, and worse: a frame that is full of windows, each of which is of every stream. What it costs is that of its bytes, however many streams there are.
    /// It is the best of several times that counts, by what the same frame takes without a stream: it took a hundred times as long.
    /// </summary>
    [Fact]
    public async Task A_frame_full_of_settings_costs_no_more_with_many_streams()
    {
        byte[] full = Frame(Settings, 0, 0, [.. Enumerable.Range(0, 2_730).SelectMany(static i => Setting(4, 65_535 - (uint)(i & 1)))]);
        (EngineConnection alone, _) = await SendAsync();
        (EngineConnection crowded, _) = await SendAsync([.. Enumerable.Range(0, 256).Select(static i => Get(2 * i + 1, "/waits"))]);
        TimeSpan without = await TimeAsync(alone), with = await TimeAsync(crowded);
        Assert.True(with < 10 * without, $"{with.TotalMicroseconds} µs with streams, {without.TotalMicroseconds} without");
        await crowded.SendAsync(Frame(Ping, 0, 0, new byte[8]));
        Assert.Contains(Read(crowded.TakeAnswer()), static f => f.Type == Ping); // it is none the worse for it

        async Task<TimeSpan> TimeAsync(EngineConnection connection)
        {
            TimeSpan best = TimeSpan.MaxValue;
            for (int round = 0; round < 20; round++)
            {
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < 5; i++)
                    await connection.SendAsync(full);
                TimeSpan took = Stopwatch.GetElapsedTime(start);
                best = took < best ? took : best;
                connection.TakeAnswer();
            }

            return best;
        }
    }

    /// <summary>Who only got something wrong has the time to read why. What an abuser goes on sending is not read for that long.</summary>
    [Fact]
    public async Task An_abuser_is_not_waited_for()
    {
        (EngineConnection wrong, _) = await SendAsync(Frame(Data, 0, 0, [1]));
        (EngineConnection abuser, _) = await SendAsync([.. Enumerable.Repeat(Frame(Ping, 0, 0, new byte[8]), 11_000)]);
        await Task.WhenAll(wrong.Served, abuser.Served).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((true, false), (wrong.Clock.ClientStillSends, abuser.Clock.ClientStillSends));
    }

    /// <summary>VU#885548: a client that closes its window asks for much, and takes none of it. What all such clients make the server hold together is in the tests of its resilience.</summary>
    [Fact]
    public async Task A_client_whose_window_is_zero_is_cut()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, Setting(4, 0))]);
        for (int i = 0; i < 64; i++)
            await connection.SendAsync(Get(2 * i + 1, "/large"));
        connection.TakeAnswer();
        connection.Wait(60);
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>A body that comes a byte at a time has to come at some speed, as it has over HTTP/1.1 and HTTP/3: its stream ends.</summary>
    [Fact]
    public async Task A_body_that_drips_over_HTTP2_is_cut()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Post(1)]);
        connection.TakeAnswer();
        for (int i = 0; i < 20; i++)
        {
            await connection.SendAsync(Frame(Data, 0, 1, [42]));
            connection.Wait(3);
        }

        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: RstStream, Stream: 1 } && ErrorOf(f.Payload) == 8);
    }
}
