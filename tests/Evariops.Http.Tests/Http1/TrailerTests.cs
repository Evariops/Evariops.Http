using System.Buffers;
using System.Text;

namespace Evariops.Http.Tests.Http1;

public sealed class TrailerTests
{
    private static readonly Router s_router = new Router()
        .Map(Verb.Post, "/read", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1000);
            byte[] body = exchange.Request.Body.ToArray();
            string text = Encoding.Latin1.GetString(body);
            text += exchange.Request.TryGetTrailer("X-Sum"u8, out ReadOnlySpan<byte> sum) ? $"|{Encoding.Latin1.GetString(sum)}" : "|none";
            text += exchange.Request.TryGetHeader("x-sum"u8, out _) ? "|a field" : "";
            exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(text));
        })
        .Map(Verb.Get, "/write", static async exchange =>
        {
            Assert.Throws<InvalidOperationException>(() => exchange.Response.AddTrailer("x-sum"u8, "1"u8));
            exchange.Response.Start("text/plain"u8, -1);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("abc"u8.ToArray()));
            Assert.Throws<ArgumentException>(() => exchange.Response.AddTrailer("x-sum"u8, "1\r\n2"u8));
            exchange.Response.AddTrailer("x-sum"u8, "294"u8);
            exchange.Response.AddTrailer("x-other"u8, "a"u8);
        })
        .Map(Verb.Get, "/known", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, 3);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("abc"u8.ToArray()));
            exchange.Response.AddTrailer("x-sum"u8, "294"u8);
        });

    [Theory]
    [InlineData("0\r\nX-Sum: 294 \r\n\r\n", "abc|294")]
    [InlineData("0\r\nA: b\r\nx-sum:\t1\r\n\r\n", "abc|1")]
    [InlineData("0\r\nx-sum:\r\n\r\n", "abc|")]
    [InlineData("0\r\n\r\n", "abc|none")]
    public async Task What_comes_behind_a_body_is_there_once_it_was_read(string end, string answer)
    {
        string request = "POST /read HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n" + end;
        Assert.EndsWith("\r\n\r\n" + answer, await EngineConnection.AnswerAsync(s_router, request));
        for (int cut = 1; cut < request.Length; cut++)
        {
            var connection = new EngineConnection(s_router);
            await connection.SendAsync(request[..cut]);
            await connection.SendAsync(request[cut..]);
            Assert.EndsWith("\r\n\r\n" + answer, await connection.EndAsync());
        }
    }

    [Fact]
    public async Task What_goes_behind_a_body_follows_the_last_chunk()
    {
        Assert.EndsWith("\r\n\r\n3\r\nabc\r\n0\r\nx-sum: 294\r\nx-other: a\r\n\r\n", await EngineConnection.AnswerAsync(s_router, "GET /write HTTP/1.1\r\nHost: a\r\n\r\n"));
        string both = await EngineConnection.AnswerAsync(s_router, "GET /write HTTP/1.1\r\nHost: a\r\n\r\nGET /known HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.EndsWith("\r\n\r\nabc", both); // no room there, and nothing left of the one before
    }

    /// <summary>Events for a page, for one: each leaves when the handler says so.</summary>
    [Fact]
    public async Task A_piece_leaves_when_it_is_told_to()
    {
        var mayGoOn = new TaskCompletionSource();
        var connection = new EngineConnection(new Router().Map(Verb.Get, "/", async exchange =>
        {
            exchange.Response.Start("text/event-stream"u8, -1);
            await exchange.Response.FlushAsync();
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("data: 1\n\n"u8.ToArray()));
            await exchange.Response.FlushAsync();
            await mayGoOn.Task;
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("data: 2\n\n"u8.ToArray()));
        }));
        await connection.SendAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.EndsWith("\r\n\r\n9\r\ndata: 1\n\n\r\n", Encoding.Latin1.GetString(connection.TakeAnswer()));
        mayGoOn.SetResult();
        Assert.Equal("9\r\ndata: 2\n\n\r\n0\r\n\r\n", await connection.EndAsync());
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: a:80\r\n\r\n", "a:80 / ")]
    [InlineData("GET http://b:81/?q HTTP/1.1\r\nHost: a\r\n\r\n", "b:81 / q")]
    [InlineData("GET http://b HTTP/1.1\r\nHost: a\r\n\r\n", "b / ")]
    [InlineData("GET http://b?q=/ HTTP/1.1\r\nHost: a\r\nX: y\r\n\r\n", "b / q=/")]
    [InlineData("GET / HTTP/1.0\r\n\r\n", " / ")]
    public async Task The_authority_is_that_of_the_target_or_of_the_host(string request, string expected)
    {
        Router router = new Router().Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, [.. exchange.Request.Authority, .. " "u8, .. exchange.Request.Path, .. " "u8, .. exchange.Request.Query]);
            return default;
        });
        Assert.EndsWith("\r\n\r\n" + expected, await EngineConnection.AnswerAsync(router, request));
    }
}
