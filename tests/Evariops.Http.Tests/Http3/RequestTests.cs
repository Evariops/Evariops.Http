using System.Buffers;
using System.Text;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Http3;

/// <summary>A request and its response over HTTP/3, and what a handler may do between the two.</summary>
public sealed class RequestTests
{
    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Response.SendStatic("application/octet-stream"u8, s_large);
            return default;
        })
        .Map(Verb.Get, "/pieces", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, 300_000);
            for (int i = 0; i < 30; i++)
                await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(s_large.AsMemory(i * 10_000, 10_000)));
        })
        .Map(Verb.Get, "/twice", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "first"u8);
            exchange.Response.Send("text/plain"u8, "second"u8);
            return default;
        })
        .Map(Verb.Get, "/short", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, 100);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[10]));
        })
        .Map(Verb.Get, "/none", static exchange =>
        {
            exchange.Response.Status = 204;
            exchange.Response.Start(default, -1);
            return default;
        })
        .Map(Verb.Get, "/type", static exchange =>
        {
            exchange.Response.Send("text/plain\r\nx: y"u8, "a"u8);
            return default;
        })
        .Map(Verb.Get, "/cookies", static exchange =>
        {
            exchange.Request.TryGetHeader("cookie"u8, out ReadOnlySpan<byte> cookies);
            exchange.Response.Send("text/plain"u8, cookies);
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1_000_000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Send("text/plain"u8, body);
        })
        .Map(Verb.Post, "/echo", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, -1);
            while (await exchange.Request.ReadAsync())
                await exchange.Response.WriteAsync(exchange.Request.Body);
            exchange.Response.AddTrailer("x-end"u8, exchange.Request.TryGetTrailer("x-sum"u8, out ReadOnlySpan<byte> sum) ? sum : "none"u8);
        })
        .Map(Verb.Post, "/ignores", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "no thanks"u8);
            return default;
        });

    private static readonly byte[] s_large = [.. Enumerable.Range(0, 1_000_000).Select(static i => (byte)(i * 31 >> 3))];

    private static string Text(IEnumerable<(long Type, byte[] Payload)> frames) => Encoding.ASCII.GetString(BodyOf(frames));

    [Fact]
    public async Task A_request_gets_the_response_of_its_route()
    {
        var connection = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> frames = await (await connection.AskAsync(Get())).AnswerAsync();
        Assert.Equal([Headers, Data], frames.Select(static f => f.Type));
        Assert.Equal(200, StatusOf(frames[0].Payload));
        Assert.Equal("root", Text(frames));
        Assert.Equal(404, StatusOf((await (await connection.AskAsync(Get("/nowhere"))).AnswerAsync())[0].Payload));
        Assert.False(connection.IsClosed);
    }

    /// <summary>However its bytes come: a client may cut them anywhere.</summary>
    [Fact]
    public async Task A_request_may_come_byte_after_byte()
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream stream = connection.Open();
        foreach (byte b in (byte[])[.. Block(Request("POST")), .. Frame(0x21, 1, 2, 3), .. Frame(Data, "one "u8.ToArray()), .. Frame(Data), .. Frame(Data, "two"u8.ToArray())])
            await stream.SendAsync([b]);
        await stream.SendAsync([], ends: true);
        Assert.Equal("one two", Text(await stream.AnswerAsync()));
    }

    [Theory]
    [InlineData("/large", 1_000_000)]
    [InlineData("/pieces", 300_000)]
    public async Task A_large_response_comes_whole(string path, int length)
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream stream = connection.Open(window: 10_000);
        await stream.SendAsync(Get(path), ends: true);
        List<(long Type, byte[] Payload)> frames = await stream.AnswerAsync();
        Assert.True(s_large.AsSpan(0, length).SequenceEqual(BodyOf(frames)));
        await stream.Over;
    }

    /// <summary>Its length is told, and its body is not sent.</summary>
    [Theory]
    [InlineData("/")]
    [InlineData("/large")]
    [InlineData("/pieces")]
    public async Task HEAD_has_a_head_alone(string path)
    {
        var connection = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> frames = await (await connection.AskAsync(Block(Request("HEAD", path)))).AnswerAsync();
        Assert.Equal(200, StatusOf(Assert.Single(frames).Payload));
    }

    [Fact]
    public async Task A_status_without_a_body_ends_with_none()
    {
        var connection = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> frames = await (await connection.AskAsync(Get("/none"))).AnswerAsync();
        Assert.Equal(204, StatusOf(Assert.Single(frames).Payload));
    }

    [Fact]
    public async Task Bodies_and_trailers_go_both_ways()
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream stream = connection.Open();
        await stream.SendAsync(Block(Request("POST", "/echo")));
        Assert.Equal(200, StatusOf(Assert.Single(Read(await stream.TakeAsync())).Payload)); // before any of the body
        await stream.SendAsync(Frame(Data, "one"u8.ToArray()));
        Assert.Equal("one", Text(Read(await stream.TakeAsync())));
        await stream.SendAsync([.. Frame(Data, "two"u8.ToArray()), .. Block(Literal("x-sum", "6"))], ends: true);
        List<(long Type, byte[] Payload)> rest = await stream.AnswerAsync();
        Assert.Equal("two", Text(rest));
        Assert.Equal([0, 0, .. Literal("x-end", "6")], rest[^1].Payload);
        Assert.Equal(Headers, rest[^1].Type);
    }

    [Fact]
    public async Task A_client_that_waits_to_send_is_told_to()
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream stream = connection.Open();
        await stream.SendAsync(Block([.. Request("POST"), Literal("expect", "100-continue")]));
        Assert.Equal(100, StatusOf(Assert.Single(Read(await stream.TakeAsync())).Payload));
        await stream.SendAsync(Frame(Data, "body"u8.ToArray()), ends: true);
        List<(long Type, byte[] Payload)> frames = await stream.AnswerAsync();
        Assert.Equal(200, StatusOf(frames[0].Payload));
        Assert.Equal("body", Text(frames));
    }

    [Fact]
    public async Task Cookies_in_pieces_are_one_field()
    {
        var connection = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> frames = await (await connection.AskAsync(Block([.. Request("GET", "/cookies"), Literal("cookie", "a=1"), Literal("cookie", "b=2")]))).AnswerAsync();
        Assert.Equal("a=1; b=2", Text(frames));
    }

    // ---- Handlers that err ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_has_one_response()
    {
        var connection = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> frames = await (await connection.AskAsync(Get("/twice"))).AnswerAsync();
        Assert.Equal([Headers, Data], frames.Select(static f => f.Type));
        Assert.Equal("first", Text(frames));
    }

    [Fact]
    public async Task What_a_response_may_not_have_is_an_error_of_the_handler_alone()
    {
        var connection = new QuicInMemory(s_router);
        Assert.Equal(500, StatusOf((await (await connection.AskAsync(Get("/type"))).AnswerAsync())[0].Payload));
        Assert.Equal("root", Text(await (await connection.AskAsync(Get())).AnswerAsync()));
    }

    /// <summary>H3_INTERNAL_ERROR: it does not look whole.</summary>
    [Fact]
    public async Task A_response_shorter_than_was_told_is_cut()
    {
        var connection = new QuicInMemory(s_router);
        Assert.Equal(0x102, await (await connection.AskAsync(Get("/short"))).AnswerCut);
    }

    [Fact]
    public async Task A_body_too_large_is_refused()
    {
        var connection = new QuicInMemory(s_router);
        foreach (string[][] length in (string[][][])[[["content-length", "1000001"]], []])
        {
            List<(long Type, byte[] Payload)> frames = await (await connection.AskAsync(Block([.. Request("POST"), .. length.Select(static l => Literal(l[0], l[1]))]), Frame(Data, new byte[1_000_001]))).AnswerAsync();
            Assert.Equal(413, StatusOf(frames[0].Payload));
            Assert.Equal("""{"title":"Content Too Large","status":413,"detail":"The body may have 1000000 bytes at the most."}""", Text(frames));
        }
    }

    /// <summary>H3_NO_ERROR: the response counts, and what is left of the body is not wanted.</summary>
    [Fact]
    public async Task The_rest_of_a_body_that_nobody_reads_is_refused_in_the_end()
    {
        var connection = new QuicInMemory(s_router);
        QuicInMemoryStream stream = connection.Open(), another = connection.Open();
        await stream.SendAsync(Block(Request("POST", "/ignores")));
        Assert.Equal("no thanks", Text(await stream.AnswerAsync()));
        Assert.False(stream.IsReadRefused);
        await stream.SendAsync(Frame(Data, new byte[300_000]));
        Assert.Equal(0x100, await stream.ReadRefused);

        await another.SendAsync(Block(Request("POST", "/ignores")));
        Assert.Equal("no thanks", Text(await another.AnswerAsync()));
        for (int i = 0; i < 10 && !another.IsReadRefused; i++) // it has a few seconds
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            connection.Wait(1);
        }

        Assert.Equal(0x100, await another.ReadRefused);
        Assert.False(connection.IsClosed);
    }
}
