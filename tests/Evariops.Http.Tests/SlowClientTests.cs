using System.Text;
using Evariops.Http.Hosting;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>Clients that keep the server waiting with something in its hands, whatever they do meanwhile: each loses what it does not go on with, soon enough.</summary>
public sealed class SlowClientTests
{
    private static readonly byte[] s_large = new byte[1_000_000];

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, s_large);
            return default;
        })
        .MapGet("/middle", static x => x.Response.Send("text/plain"u8, new byte[200_000]))
        .Map(Verb.Get, "/waits", static _ => new ValueTask(new TaskCompletionSource().Task))
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Post, "/whole", static async exchange => { await exchange.Request.ReadWholeAsync(2_000_000); exchange.Response.Number(exchange.Request.Body.Length); })
        .Map(Verb.Post, "/pieces", static async exchange =>
        {
            long length = 0;
            while (await exchange.Request.ReadAsync())
                length += exchange.Request.Body.Length;
            exchange.Response.Number(length);
        })
        .Map(Verb.Get, "/ws", static async exchange =>
        {
            using WebSocketLink socket = exchange.AcceptWebSocket();
            do
            {
                while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                    socket.Write(kind, message);
            }
            while (await socket.WaitAsync());
        });

    // ---- Over HTTP/1.1 -----------------------------------------------------------------------------------------------

    /// <summary>A response that nobody reads: the last of its connection as any other, and one that a slower one follows.</summary>
    [Theory]
    [InlineData("GET /large HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("GET /large HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n")]
    [InlineData("GET /large HTTP/1.0\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\n\r\nGET /large HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n")]
    [InlineData("GET /large HTTP/1.1\r\nHost: a\r\n\r\nGET /waits HTTP/1.1\r\nHost: a\r\n\r\n")]
    public async Task A_client_that_does_not_read_is_cut(string requests)
    {
        var connection = new EngineConnection(s_router) { Taken = 0 };
        await connection.SendAsync(requests);
        connection.Wait(60);
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>A large response is written at once, and takes the time that its client needs: a minute was once all that there was for the whole of it.</summary>
    [Fact]
    public async Task A_client_that_reads_slowly_has_all_of_its_response()
    {
        var connection = new EngineConnection(s_router) { Taken = 0 };
        await connection.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\n");
        for (int i = 0; i < 1000; i++)
        {
            connection.Taken += 1000;
            connection.Wait(1);
        }

        for (int i = 0; i < 100; i++)
        {
            connection.Taken += 25_000; // all at once, and nothing for as long as it may
            connection.Wait(60);
        }

        Assert.Null(connection.Aborted);
        connection.Wait(2);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>One that takes a byte now and then would hold its response for ever. That is late at the rate that a body is (240 bytes a second), once it has had a minute.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(230, true)]
    [InlineData(250, false)]
    public async Task A_client_that_takes_next_to_nothing_is_cut(int bytesPerSecond, bool isCut)
    {
        var connection = new EngineConnection(s_router) { Taken = 12_345_678 }; // of responses before this one
        await connection.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\n");
        for (int i = 0; i < 60; i++)
        {
            connection.Wait(1);
            connection.Taken += bytesPerSecond;
        }

        Assert.Null(connection.Aborted);
        for (int i = 0; i < 600; i++)
        {
            connection.Wait(1);
            connection.Taken += bytesPerSecond;
        }

        Assert.Equal(isCut ? CutReasons.TooSlow : null, connection.Aborted);
    }

    /// <summary>Where the transport does not say what is taken, a response has a time that goes with its length: 4 KB a second, and a minute at the least.</summary>
    [Theory]
    [InlineData("/large", 244)]
    [InlineData("/middle", 60)]
    public async Task What_nobody_sees_is_given_time(string path, int seconds)
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");
        connection.Wait(seconds);
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>What a client sends at first does not buy it hours of silence.</summary>
    [Theory]
    [InlineData("/whole", "Content-Length: 1000001\r\n\r\n")]
    [InlineData("/pieces", "Content-Length: 1000001\r\n\r\n")]
    [InlineData("/whole", "Transfer-Encoding: chunked\r\n\r\nF4241\r\n")]
    public async Task A_body_that_stops_on_its_way_cuts_the_connection(string path, string how)
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync($"POST {path} HTTP/1.1\r\nHost: a\r\n" + how);
        await connection.SendWholeAsync(s_large);
        connection.Wait(60);
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    // ---- Over HTTP/2 -------------------------------------------------------------------------------------------------

    private static byte[] Post(int stream, string path, params byte[][] others) =>
        Frame(Headers, EndHeaders, stream, [0x83, 0x86, .. Literal(":path", path), .. Literal(":authority", "a"), .. others.SelectMany(static o => o)]);

    /// <summary>A body that comes byte after byte is too slow, as it is over HTTP/1.1. Its stream alone ends: the client may do better on the others.</summary>
    [Theory]
    [InlineData("/whole", false)]
    [InlineData("/whole", true)]
    [InlineData("/pieces", true)]
    public async Task A_body_of_HTTP2_that_comes_byte_after_byte_ends_its_stream(string path, bool isLengthTold)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Post(1, path, isLengthTold ? [Literal("content-length", "1000")] : [])]);
        connection.TakeAnswer();
        var got = new List<(byte Type, byte Flags, int Stream, byte[] Payload)>();
        for (int i = 0; i < 5; i++)
        {
            await connection.SendAsync(Frame(Data, 0, 1, [42]));
            connection.Wait(1);
            got.AddRange(Read(connection.TakeAnswer()));
        }

        Assert.Empty(got);
        connection.Wait(1);
        Assert.Equal([(RstStream, 1, 8)], Read(connection.TakeAnswer()).Select(static f => (f.Type, f.Stream, (int)f.Payload[3])));
        await connection.SendAsync(Get(3, "/"));
        for (int i = 0; i < 1000 && !got.Exists(static f => f is { Type: Data, Stream: 3 }); i++)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken); // the handler of the first may be there, to hear that it is over: it answers for this one then
            got.AddRange(Read(connection.TakeAnswer()));
        }

        Assert.Contains(got, static f => f is { Type: Data, Stream: 3 });
        Assert.Null(connection.Aborted);
    }

    /// <summary>One that is streamed, without a length, may be a conversation: gRPC has such.</summary>
    [Fact]
    public async Task A_body_that_is_streamed_may_be_as_slow_as_it_likes()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Post(1, "/pieces")]);
        for (int i = 0; i < 10; i++)
        {
            await connection.SendAsync(Frame(Data, 0, 1, [42]));
            connection.Wait(50);
        }

        connection.TakeAnswer();
        await connection.SendAsync(Frame(Data, EndStream, 1, []));
        Assert.Equal("10"u8.ToArray(), Assert.Single(Read(connection.TakeAnswer()), static f => f is { Type: Data, Stream: 1 }).Payload);
        Assert.Null(connection.Aborted);
    }

    /// <summary>The headers of a request, of which a few bytes come now and then: as long a time as a head of HTTP/1.1 has, and not from each frame on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Headers_of_HTTP2_that_do_not_end_cut_the_connection(bool isAmongOthers)
    {
        const byte Continuation = 9;
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. isAmongOthers ? Get(1, "/waits") : [], .. Frame(Headers, 0, 3, [0x82])]);
        for (int i = 0; i < 6; i++)
        {
            connection.Wait(5);
            Assert.Null(connection.Aborted);
            await connection.SendAsync(Frame(Continuation, 0, 3, [0x86]));
        }

        connection.Wait(5);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>All was served, and the client reads none of it, but asks whether the server is there.</summary>
    [Fact]
    public async Task A_client_of_HTTP2_that_does_not_read_is_cut()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0x7F, 0, 0, 0]), .. Frame(WindowUpdate, 0, 0, [0x7F, 0, 0, 0]), .. Enumerable.Range(0, 10).SelectMany(static i => Get(2 * i + 1, "/large"))]);
        for (int i = 0; i < 4; i++)
        {
            connection.Wait(15);
            Assert.Null(connection.Aborted);
            await connection.SendAsync(Frame(Ping, 0, 0, new byte[8]));
        }

        connection.Wait(5);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    // ---- WebSockets --------------------------------------------------------------------------------------------------

    private static byte[] Upgrade => Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");

    /// <summary>Nor does it over HTTP/2: what came at once does not buy an hour of silence, whatever the client does on other streams meanwhile.</summary>
    [Theory]
    [InlineData("/whole")]
    [InlineData("/pieces")]
    public async Task A_body_of_HTTP2_that_stops_on_its_way_ends_its_stream(string path)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Post(1, path, Literal("content-length", "1000000"))]);
        for (int i = 0; i < 20; i++)
            await connection.SendAsync(Frame(Data, 0, 1, new byte[16_000]));
        for (int second = 1; second <= 60; second++)
        {
            await connection.SendAsync(Get(2 * second + 1, "/"));
            connection.Wait(1);
            Assert.DoesNotContain(Read(connection.TakeAnswer()), static f => f is { Type: RstStream, Stream: 1 });
        }

        connection.Wait(1);
        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: RstStream, Stream: 1 });
        Assert.Null(connection.Aborted);
    }

    private static byte[] Connect => [.. Preface, .. Frame(Headers, EndHeaders, 1, [.. Literal(":method", "CONNECT"), .. Literal(":protocol", "websocket"), 0x86, .. Literal(":path", "/ws"), .. Literal(":authority", "a")])];

    /// <summary>The beginning of a message of 100 KB, in a frame or in several, and nothing behind it. A small one may wait for as long as a client that says nothing: it costs nothing.</summary>
    [Theory]
    [InlineData(false, 60_000, true, true)]
    [InlineData(false, 60_000, false, true)]
    [InlineData(false, 1_000, true, false)]
    [InlineData(false, 1_000, false, false)]
    [InlineData(true, 60_000, true, true)]
    [InlineData(true, 60_000, false, true)]
    [InlineData(true, 1_000, true, false)]
    public async Task A_message_that_stops_on_its_way_ends_its_WebSocket(bool isHttp2, int length, bool isCut, bool isEnded)
    {
        var connection = new EngineConnection(s_router, isHttp2);
        await connection.SendAsync(isHttp2 ? Connect : Upgrade);
        connection.TakeAnswer();
        byte[] begun = isCut ? [0x82, 0xFF, 0, 0, 0, 0, 0, 1, 0x86, 0xA0, 0, 0, 0, 0, .. new byte[length]]
            : [0x02, 0xFE, (byte)(length >> 8), (byte)length, 0, 0, 0, 0, .. new byte[length]];
        for (int at = 0; at < begun.Length; at += 16_000)
        {
            byte[] piece = begun[at..Math.Min(begun.Length, at + 16_000)];
            await connection.SendAsync(isHttp2 ? Frame(Data, 0, 1, piece) : piece);
        }

        connection.Wait(5);
        Assert.False(IsEnded());
        for (int i = 0; i < (isEnded ? 12 : 10) && !IsEnded(); i++)
            connection.Wait(5);
        Assert.Equal(isEnded, IsEnded());
        if (isEnded)
            return;

        // The rest of it comes at last, and the message goes back
        connection.TakeAnswer();
        await connection.SendAsync(isHttp2 ? Frame(Data, 0, 1, isCut ? new byte[16_000] : [0x80, 0x80, 0, 0, 0, 0]) : isCut ? new byte[99_000] : [0x80, 0x80, 0, 0, 0, 0]);
        Assert.False(IsEnded());

        bool IsEnded() => connection.Aborted is not null || (_isReset |= isHttp2 && Read(connection.TakeAnswer()).Exists(static f => f is { Type: RstStream, Stream: 1 }));
    }

    private bool _isReset;
}
