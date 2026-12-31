using System.Buffers;
using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Conformance;

/// <summary>What RFC 9114 and RFC 9204 want of the streams and frames of a client: each wrong one ends the connection or its stream, with the error that they name.</summary>
public sealed class Http3Frames
{
    private const int None = 0x100, StreamCreation = 0x103, ClosedCritical = 0x104, Unexpected = 0x105, FrameError = 0x106, Load = 0x107, Id = 0x108,
        SettingsError = 0x109, MissingSettings = 0x10A, Incomplete = 0x10D, Message = 0x10E, Decompression = 0x200, EncoderError = 0x201, DecoderError = 0x202;

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/fields", static exchange =>
        {
            var all = new StringBuilder();
            for (int i = 0; i < exchange.Request.HeaderCount; i++)
            {
                exchange.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
                all.Append(Encoding.Latin1.GetString(name)).Append('=').Append(Encoding.Latin1.GetString(value)).Append(';');
            }

            exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(all.ToString()));
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1_000_000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Number(body.Length);
        });

    private static byte[] Settings_(params long[] pairs) => Frame(Settings, [.. pairs.SelectMany(static p => Number(p))]);

    private static byte[] Control(params byte[][] frames) => [0, .. Settings_(), .. frames.SelectMany(static f => f)];

    private static byte[] Post(params byte[][] others) => Block([.. Request("POST"), .. others]);

    private static byte[] Raw(params byte[] block) => Frame(Headers, block);

    // ---- The streams of a connection -----------------------------------------------------------------------------

    public static TheoryData<string, int, byte[][]> WrongForTheConnection => new()
    {
        { "6.2.1: a second control stream", StreamCreation, [Control(), Control()] },
        { "6.2.1: a control stream without settings first", MissingSettings, [[0, .. Frame(GoAway, 0)]] },
        { "6.2.1: an unknown frame before the settings", MissingSettings, [[0, .. Frame(0x21)]] },
        { "6.2.2: a push stream of a client", StreamCreation, [[1, 0]] },
        { "7.1: a number shorter than its frame", FrameError, [Control(Frame(GoAway, 0, 0))] },
        { "7.1: a number longer than its frame", FrameError, [Control(Frame(GoAway, 0x40))] },
        { "7.1: a frame without its number", FrameError, [Control(Frame(MaxPushId))] },
        { "7.2.1: DATA on the control stream", Unexpected, [Control(Frame(Data, 1))] },
        { "7.2.2: HEADERS on the control stream", Unexpected, [Control(Get())] },
        { "7.2.3: a push that never was is cancelled", Id, [Control(Frame(CancelPush, 0))] },
        { "7.2.4: a second SETTINGS", Unexpected, [Control(Settings_())] },
        { "7.2.4: a setting told twice", SettingsError, [[0, .. Settings_(6, 100, 6, 100)]] },
        { "7.2.4: one that nobody knows told twice", SettingsError, [[0, .. Settings_(64, 0, 64, 0)]] },
        { "7.2.4: the last of many told twice", SettingsError, [[0, .. Settings_([.. Enumerable.Range(100, 200).SelectMany(static i => (long[])[i, 1]), 299, 2])]] },
        { "7.2.4: settings that are cut", FrameError, [[0, .. Frame(Settings, 6)]] },
        { "7.2.4: settings too long", Load, [[0, .. Number(Settings), .. Number(1 << 20)]] },
        { "7.2.4.1: ENABLE_PUSH of HTTP/2", SettingsError, [[0, .. Settings_(2, 0)]] },
        { "7.2.4.1: MAX_CONCURRENT_STREAMS of HTTP/2", SettingsError, [[0, .. Settings_(3, 1)]] },
        { "7.2.4.1: INITIAL_WINDOW_SIZE of HTTP/2", SettingsError, [[0, .. Settings_(4, 1)]] },
        { "7.2.4.1: MAX_FRAME_SIZE of HTTP/2", SettingsError, [[0, .. Settings_(5, 1)]] },
        { "8441, 3: ENABLE_CONNECT_PROTOCOL of 2", SettingsError, [[0, .. Settings_(8, 2)]] },
        { "7.2.5: PUSH_PROMISE on the control stream", Unexpected, [Control(Frame(PushPromise, 0))] },
        { "7.2.6: GOAWAY that grows", Id, [Control(Frame(GoAway, 4), Frame(GoAway, 8))] },
        { "7.2.7: MAX_PUSH_ID that shrinks", Id, [Control(Frame(MaxPushId, 8), Frame(MaxPushId, 4))] },
        { "7.2.8: PRIORITY of HTTP/2", Unexpected, [Control(Frame(2, 0))] },
        { "7.2.8: PING of HTTP/2", Unexpected, [Control(Frame(6, 0))] },
        { "7.2.8: WINDOW_UPDATE of HTTP/2", Unexpected, [Control(Frame(8, 0))] },
        { "7.2.8: CONTINUATION of HTTP/2", Unexpected, [Control(Frame(9, 0))] },
        { "10.5: thousands of frames that say nothing", Load, [Control([.. Enumerable.Repeat(Frame(0x21), 11_000)])] },
        { "9204, 4.2: a second encoder stream", StreamCreation, [[2], [2]] },
        { "9204, 4.2: a second decoder stream", StreamCreation, [[3], [3]] },
        { "9204, 4.3.1: a table larger than is allowed", EncoderError, [[2, 0x3F, 0x01]] },
        { "9204, 4.3.1: a table of a few bytes", EncoderError, [[2, 0x20, 0x21]] },
        { "9204, 4.3.1: a table whose size has no end", EncoderError, [[2, 0x3F, .. Enumerable.Repeat((byte)0x80, 20)]] },
        { "9204, 4.3.2: a field in a table without room", EncoderError, [[2, 0xC0, 1, (byte)'a']] },
        { "9204, 4.4.1: a block acknowledged that needed none", DecoderError, [[3, 0x80]] },
        { "9204, 4.4.3: fields counted that never were", DecoderError, [[3, 0x01]] },
        { "9204, 4.4.3: a count of none", DecoderError, [[3, 0x00]] },
    };

    [Theory]
    [MemberData(nameof(WrongForTheConnection))]
    public async Task A_wrong_stream_ends_the_connection(string what, int error, byte[][] streams)
    {
        var connection = new QuicInMemory(s_router);
        foreach (byte[] bytes in streams)
            await connection.OpenOtherAsync(bytes);
        Assert.True(error == await connection.Closed, $"{what}: {await connection.Closed:x}");
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("control", new byte[] { 0, 4, 0 })]
    [InlineData("control, before its settings", new byte[] { 0 })]
    [InlineData("encoder", new byte[] { 2 })]
    [InlineData("encoder, that says something", new byte[] { 2, 0x20, 0x20 })]
    [InlineData("encoder, that says half of something", new byte[] { 2, 0x20, 0x3F })]
    [InlineData("encoder, that says more of it", new byte[] { 2, 0x3F, 0x80 })]
    [InlineData("decoder", new byte[] { 3 })]
    public async Task A_stream_that_the_connection_needs_does_not_end(string what, byte[] begins)
    {
        foreach (bool resets in (bool[])[false, true])
        {
            var connection = new QuicInMemory(s_router);
            QuicInMemoryStream stream = await connection.OpenOtherAsync(begins);
            await stream.TakenAsync(); // it is known for what it is
            if (resets)
                stream.Reset();
            else
                await stream.SendAsync([], ends: true);
            Assert.True(ClosedCritical == await connection.Closed, what);
        }
    }

    // ---- The frames of a request ---------------------------------------------------------------------------------

    public static TheoryData<string, int, byte[]> WrongForTheConnectionInARequest => new()
    {
        { "4.1: DATA before HEADERS", Unexpected, Frame(Data, 1) },
        { "4.1: HEADERS after the trailers", Unexpected, [.. Post(), .. Block(Literal("x", "a")), .. Block(Literal("x", "a"))] },
        { "4.1: DATA after the trailers", Unexpected, [.. Post(), .. Block(Literal("x", "a")), .. Frame(Data, 1)] },
        { "7.1: HEADERS that are cut", FrameError, Get()[..^1] },
        { "7.1: DATA that is cut", FrameError, [.. Post(), .. Number(Data), .. Number(5), 1, 2] },
        { "7.1: an unknown frame that is cut", FrameError, [.. Number(0x21), .. Number(5), 1, 2] },
        { "7.1: a frame without its length", FrameError, [.. Post(), 0] },
        { "7.2.3: CANCEL_PUSH on a request", Unexpected, Frame(CancelPush, 0) },
        { "7.2.4: SETTINGS on a request", Unexpected, [.. Post(), .. Settings_()] },
        { "7.2.5: PUSH_PROMISE of a client", Unexpected, [.. Post(), .. Frame(PushPromise, 0, 0, 0)] },
        { "7.2.6: GOAWAY on a request", Unexpected, Frame(GoAway, 0) },
        { "7.2.7: MAX_PUSH_ID on a request", Unexpected, Frame(MaxPushId, 0) },
        { "7.2.8: PRIORITY of HTTP/2", Unexpected, Frame(2, 0) },
        { "7.2.8: CONTINUATION of HTTP/2", Unexpected, [.. Post(), .. Frame(9, 0)] },
        { "4.2.2: headers without end", Load, Block([.. Request(), .. Enumerable.Repeat(new byte[] { 0xD1 }, 6000)]) },
        { "9204, 2.2.1: a block that needs entries", Decompression, Raw(1, 0) },
        { "9204, 4.5.1: a block without its beginning", Decompression, Raw(0) },
        { "9204, 4.5.1.2: it counts from before the first", Decompression, Raw(0, 0x80) },
        { "9204, 3.1: an entry that the table of the protocol has not", Decompression, Raw(0, 0, 0xFF, 36) },
        { "9204, 4.5.2: an entry of the client's table", Decompression, Raw(0, 0, 0x80) },
        { "9204, 4.5.3: one behind where it counts from", Decompression, Raw(0, 0, 0x10) },
        { "9204, 4.5.4: a name of the client's table", Decompression, Raw(0, 0, 0x40, 0) },
        { "9204, 4.5.5: a name behind where it counts from", Decompression, Raw(0, 0, 0x00, 0) },
        { "9204, 4.1.1: an integer without end", Decompression, Raw(0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF) },
        { "9204, 4.1.2: a string that is cut", Decompression, Raw(0, 0, 0x51, 5, (byte)'/') },
        { "7541, 5.2: a coded string that says its end", Decompression, Raw(0, 0, 0x51, 0x84, 0xFF, 0xFF, 0xFF, 0xFF) },
    };

    [Theory]
    [MemberData(nameof(WrongForTheConnectionInARequest))]
    public async Task A_wrong_frame_ends_the_connection(string what, int error, byte[] request)
    {
        var connection = new QuicInMemory(s_router);
        await connection.AskAsync(request);
        Assert.True(error == await connection.Closed, $"{what}: {await connection.Closed:x}");
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    public static TheoryData<string, int, byte[]> WrongForTheStream => new()
    {
        { "4.1: a stream without a request", Incomplete, [] },
        { "4.1: a stream of unknown frames alone", Incomplete, Frame(0x21, 1, 2, 3) },
        { "4.1.2: more body than was told", Message, [.. Post(Literal("content-length", "1")), .. Frame(Data, 1, 2)] },
        { "4.1.2: more body than was told, in two frames", Message, [.. Post(Literal("content-length", "1")), .. Frame(Data, 1), .. Frame(Data, 2)] },
        { "4.1.2: less body than was told", Message, [.. Post(Literal("content-length", "3")), .. Frame(Data, 1, 2)] },
        { "4.1.2: a body that was told and is not there", Message, Post(Literal("content-length", "3")) },
        { "4.1.2: a pseudo-header among trailers", Message, [.. Post(), .. Block(Literal(":path", "/"))] },
        { "4.2: a name in upper case", Message, Block([.. Request(), Literal("X", "a")]) },
        { "10.3: a value that begins with a space", Message, Block([.. Request(), Literal("x", " a")]) },
        { "10.3: a value that ends with a tab", Message, Block([.. Request(), Literal("x", "a\t")]) },
        { "4.2: a name with a space", Message, Block([.. Request(), Literal("x y", "a")]) },
        { "4.2: an empty name", Message, Block([.. Request(), Literal("", "a")]) },
        { "4.2: a value of two lines", Message, Block([.. Request(), Literal("x", "a\r\nb")]) },
        { "4.2: a value with a NUL", Message, Block([.. Request(), Literal("x", "a\0b")]) },
        { "4.2: connection", Message, Block([.. Request(), Literal("connection", "close")]) },
        { "4.2: transfer-encoding", Message, Block([.. Request(), Literal("transfer-encoding", "chunked")]) },
        { "4.2: te of anything but trailers", Message, Block([.. Request(), Literal("te", "gzip")]) },
        { "4.3: an unknown pseudo-header", Message, Block([.. Request(), Literal(":other", "a")]) },
        { "4.3: a pseudo-header of responses", Message, Block([.. Request(), Literal(":status", "200")]) },
        { "4.3: a pseudo-header after a field", Message, Block(Literal(":method", "GET"), Literal(":scheme", "https"), Literal(":authority", "a"), Literal("x", "a"), Literal(":path", "/")) },
        { "4.3.1: no method", Message, Block(Request()[1..]) },
        { "4.3.1: no scheme", Message, Block([.. Request().Where(static (_, i) => i != 1)]) },
        { "4.3.1: an empty method", Message, Block(Request("")) },
        { "4.3.1: an empty scheme", Message, Block([.. Request().Select(static (f, i) => i == 1 ? Literal(":scheme", "") : f)]) },
        { "4.3.1: a scheme that is none", Message, Block([.. Request().Select(static (f, i) => i == 1 ? Literal(":scheme", "$fail") : f)]) },
        { "4.3.1: a scheme with a separator", Message, Block([.. Request().Select(static (f, i) => i == 1 ? Literal(":scheme", "https://a") : f)]) },
        { "4.3.1: a scheme that begins by a digit", Message, Block([.. Request().Select(static (f, i) => i == 1 ? Literal(":scheme", "1http") : f)]) },
        { "4.3.1: an empty :authority", Message, Block([.. Request().Select(static (f, i) => i == 2 ? Literal(":authority", "") : f)]) },
        { "4.3.1: another name in the place of :method", Message, Block([Literal(":$method", "GET"), .. Request()[1..]]) },
        { "4.3.1: a method told again after the fields", Message, Block([.. Request(), Literal("user-agent", "a"), Literal(":method", "GET")]) },
        { "4.3.1: no path", Message, Block(Request()[..3]) },
        { "4.3.1: an empty path", Message, Block(Request("GET", "")) },
        { "4.3.1: a method told twice", Message, Block([Literal(":method", "GET"), .. Request()]) },
        { "4.3.1: a path told twice", Message, Block([.. Request(), Literal(":path", "/")]) },
        { "4.3.1: neither :authority nor host", Message, Block([.. Request().Where(static (_, i) => i != 2)]) },
        { "4.3.1: an :authority and another host", Message, Block([.. Request(), Literal("host", "b")]) },
        { "4.4: CONNECT with a path, and no protocol", Message, Block(Request("CONNECT")) },
        { "8441, 4: a protocol without CONNECT", Message, Block([.. Request(), Literal(":protocol", "websocket")]) },
    };

    /// <summary>The connection goes on: another request is served.</summary>
    [Theory]
    [MemberData(nameof(WrongForTheStream))]
    public async Task A_wrong_request_ends_its_stream_alone(string what, int error, byte[] request)
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream wrong = await connection.AskAsync(request);
        Assert.True(error == await wrong.AnswerCut, $"{what}: {await wrong.AnswerCut:x}");
        await wrong.Over;
        Assert.Equal(200, StatusOf((await (await connection.AskAsync(Get())).AnswerAsync())[0].Payload));
        Assert.False(connection.IsClosed);
    }

    // ---- What is right --------------------------------------------------------------------------------------------

    public static TheoryData<string, byte[]> Right => new()
    {
        { "4.1: trailers", [.. Post(), .. Frame(Data, 1, 2, 3), .. Block(Literal("x", "a"))] },
        { "4.1: a body in several frames", [.. Post(Literal("content-length", "3")), .. Frame(Data, 1), .. Frame(Data), .. Frame(Data, 2, 3)] },
        { "4.2: te of trailers", [.. Post(Literal("te", "trailers")), .. Frame(Data, 1, 2, 3)] },
        { "4.3.1: a host in the place of :authority", [.. Block([.. Request("POST").Where(static (_, i) => i != 2), Literal("host", "a")]), .. Frame(Data, 1, 2, 3)] },
        { "4.3.1: both, and the same", [.. Post(Literal("host", "a")), .. Frame(Data, 1, 2, 3)] },
        { "7.2.8: frames that are reserved to be ignored", [.. Frame(0x21), .. Post(), .. Frame(0x40, 1, 2), .. Frame(Data, 1, 2, 3), .. Frame(0x1F * 1_000_000_007L + 0x21, new byte[5000])] },
        { "7.1: numbers of more bytes than they need", [0x40, 0x01, 0x80, 0, 0, (byte)(Post().Length - 2), .. Post()[2..], 0xC0, 0, 0, 0, 0, 0, 0, 0, 0x40, 3, 1, 2, 3] },
    };

    [Theory]
    [MemberData(nameof(Right))]
    public async Task What_is_right_is_served(string what, byte[] request)
    {
        var connection = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> answer = await (await connection.AskAsync(request)).AnswerAsync();
        Assert.True(200 == StatusOf(answer[0].Payload), what);
        Assert.Equal("3", Encoding.ASCII.GetString(BodyOf(answer)));
    }

    /// <summary>9204, 4.5: each way to tell a field, and the names and values that the table of the protocol has.</summary>
    [Fact]
    public async Task Fields_are_told_in_every_way()
    {
        var connection = new QuicInMemory(s_router);
        byte[] huffman = [0x8C, 0xF1, 0xE3, 0xC2, 0xE5, 0xF2, 0x3A, 0x6B, 0xA0, 0xAB, 0x90, 0xF4, 0xFF]; // www.example.com (RFC 7541, C.4.1)
        List<(long Type, byte[] Payload)> answer = await (await connection.AskAsync(Raw(
        [
            0, 0x7F, 0, // counts from anywhere, for it uses nothing of it
            0xC0 | 17, 0xC0 | 23, // GET, https
            0x50, .. huffman, // :authority
            0x51, 7, .. "/fields"u8,
            0xC0 | 31, // accept-encoding: gzip, deflate, br
            0xFF, 95 - 63, // user-agent, empty
            0x5F, 90 - 15, 1, (byte)'o', // origin
            0x70 | 0x0F, 72 - 15, 2, .. "fr"u8, // accept-language, which nobody may keep
            0x23, .. "x-a"u8, 1, (byte)'1',
            0x37, 1, .. "x-longer"u8, 0, // which nobody may keep either
        ]))).AnswerAsync();
        Assert.Equal("accept-encoding=gzip, deflate, br;user-agent=;origin=o;accept-language=fr;x-a=1;x-longer=;", Encoding.ASCII.GetString(BodyOf(answer)));
    }

    /// <summary>4.2.2: what is too large is told so, and the connection goes on.</summary>
    [Theory]
    [InlineData(40_000, 431)]
    [InlineData(200_000, 431)]
    [InlineData(20_000, 200)]
    public async Task Headers_that_are_too_large_are_told_so(int length, int status)
    {
        var connection = new QuicInMemory(s_router);
        Assert.Equal(status, StatusOf((await (await connection.AskAsync(Block([.. Request(), Literal("x", new string('a', length))]))).AnswerAsync())[0].Payload));
        Assert.Equal(200, StatusOf((await (await connection.AskAsync(Get())).AnswerAsync())[0].Payload));
    }

    /// <summary>RFC 9110, 9.1: any token is a method, and one that is not known is not wrong. Nor is another scheme (RFC 9114, 4.3.1).</summary>
    [Theory]
    [InlineData("$GET", "https", 501)]
    [InlineData("GET", "http", 200)]
    [InlineData("GET", "HTTPS", 200)]
    [InlineData("GET", "coap+tcp-1.0", 200)]
    public async Task What_is_not_known_is_not_wrong(string method, string scheme, int status)
    {
        var connection = new QuicInMemory(s_router);
        byte[] request = Block([.. Request(method).Select((f, i) => i == 1 ? Literal(":scheme", scheme) : f)]);
        Assert.Equal(status, StatusOf((await (await connection.AskAsync(request)).AnswerAsync())[0].Payload));
    }

    [Fact]
    public async Task A_target_that_is_too_long_is_told_so()
    {
        var connection = new QuicInMemory(s_router);
        Assert.Equal(414, StatusOf((await (await connection.AskAsync(Get("/" + new string('a', 9000)))).AnswerAsync())[0].Payload));
    }

    /// <summary>6.2, 7.2.8 and 9: what is not known is ignored, wherever it is, and what may be said and changes nothing is taken.</summary>
    [Fact]
    public async Task What_is_not_known_changes_nothing()
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream unknown = await connection.OpenOtherAsync([0x21, 1, 2, 3]);
        await connection.OpenOtherAsync([0, .. Settings_(1, 4096, 7, 100, 6, 1 << 20, 8, 1, 0x33, 1, 0x1F * 5 + 0x21, 12345), .. Frame(0x21, new byte[5000]),
            .. Frame(MaxPushId, 4), .. Frame(MaxPushId, 4), .. Frame(MaxPushId, 8), .. Frame(0xF0700, 0, (byte)'u'), .. Frame(GoAway, 8), .. Frame(GoAway, 4)]);
        await connection.OpenOtherAsync([2, 0x20]);
        await connection.OpenOtherAsync([3, 0x40, 0x7F, 0x80, 0x01, 0x44]);
        await (await connection.OpenOtherAsync([])).SendAsync([], ends: true);
        await (await connection.OpenOtherAsync([0x40])).SendAsync([], ends: true);
        connection.Open(isRequest: false).Reset();
        Assert.Equal(StreamCreation, await unknown.ReadRefused);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(200, StatusOf((await (await connection.AskAsync(Get())).AnswerAsync())[0].Payload));
        Assert.False(connection.IsClosed);
    }

    /// <summary>6.2.1, 7.2.4 and RFC 9220, 3: the server's settings are the first of its control stream.</summary>
    [Fact]
    public async Task The_server_tells_its_settings()
    {
        var connection = new QuicInMemory(s_router);
        byte[] told = await (await connection.Control).TakeAsync();
        Assert.Equal(0, told[0]);
        (long type, byte[] payload) = Assert.Single(Read(told[1..]));
        Assert.Equal(Settings, type);
        Assert.Equal([.. Number(6), .. Number(32 * 1024), .. Number(8), .. Number(1)], payload);
    }
}
