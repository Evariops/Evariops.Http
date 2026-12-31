using System.Buffers;
using System.Text;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests.Http1;

public sealed class ResponseTests
{
    private const string Get = "GET / HTTP/1.1\r\nHost: a\r\n\r\n";

    private static Router Answers(Action<Exchange> answer) => new Router().Map(Verb.Get, "/", exchange =>
    {
        answer(exchange);
        return default;
    });

    private static int CountOf(string answer) => answer.Split("HTTP/1.1 ").Length - 1;

    // ---- One response for each request ------------------------------------------------------------------------

    [Fact]
    public async Task A_body_that_turns_out_wrong_after_the_response_gets_no_second_one()
    {
        string answer = await EngineConnection.AnswerAsync(new Router(), "POST /none HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\nZZ\r\n");
        Assert.StartsWith("HTTP/1.1 404 ", answer);
        Assert.Equal(1, CountOf(answer));
    }

    [Fact]
    public async Task What_is_no_request_is_refused_after_a_response_in_pieces_too()
    {
        Router router = new Router().Map(Verb.Get, "/", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, -1);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("piece"u8.ToArray()));
        });
        string answer = await EngineConnection.AnswerAsync(router, Get + "\0\0\0\0");
        Assert.Equal(2, CountOf(answer));
        Assert.Contains("HTTP/1.1 400 ", answer);
    }

    /// <summary>A first response that its client is slow to take, then a handler that waits and answers in pieces: both write to the connection.</summary>
    [Fact]
    public async Task A_handler_that_waits_behind_a_large_response_writes_as_it_likes()
    {
        var mayEnd = new TaskCompletionSource();
        var piece = new byte[40_000];
        Router router = new Router()
            .Map(Verb.Get, "/large", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, new byte[200_000]);
                return default;
            })
            .Map(Verb.Get, "/pieces", async exchange =>
            {
                await mayEnd.Task;
                exchange.Response.Start("text/plain"u8, 5 * piece.Length);
                for (int i = 0; i < 5; i++)
                    await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(piece));
            });
        var connection = new EngineConnection(router);
        await connection.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\nGET /pieces HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        mayEnd.SetResult();
        int length = 0;
        for (int i = 0; i < 50 && !connection.Served.IsCompleted; i++)
        {
            length += connection.TakeAnswer().Length;
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        length += connection.TakeAnswer().Length;
        Assert.True(length > 400_000, $"{length} bytes");
    }

    [Fact]
    public async Task A_client_that_takes_no_response_is_cut_while_the_next_handler_waits()
    {
        Router router = new Router()
            .Map(Verb.Get, "/large", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, new byte[200_000]);
                return default;
            })
            .Map(Verb.Get, "/waits", static async exchange =>
            {
                await Task.Yield();
                exchange.Response.SendStatus(200);
            });
        var connection = new EngineConnection(router);
        await connection.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\nGET /waits HTTP/1.1\r\nHost: a\r\n\r\n");
        for (int i = 0; i < 2000 && connection.Aborted is null; i++) // the time that counts begins once the handler is done, whenever that is
        {
            connection.Wait(70);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    // ---- What a handler may say -------------------------------------------------------------------------------

    [Theory]
    [InlineData("x-name", "a\r\nset-cookie: stolen=1")]
    [InlineData("x-name", "a\nb")]
    [InlineData("x-name", "a\0b")]
    [InlineData("x-name", " a")] // HTTP/2 has none: the same everywhere
    [InlineData("x-name", "a\t")]
    [InlineData("x-na me", "a")]
    [InlineData("x-name\r\nset-cookie", "a")]
    [InlineData("X-Name", "a")] // nor in upper case
    [InlineData("", "a")]
    [InlineData("content-length", "3")] // the server's own
    [InlineData("transfer-encoding", "chunked")]
    [InlineData("connection", "close")]
    public async Task A_field_that_would_change_the_response_is_refused(string name, string value)
    {
        string answer = await EngineConnection.AnswerAsync(Answers(exchange =>
        {
            Assert.Throws<ArgumentException>(() => exchange.Response.AddHeader(Encoding.Latin1.GetBytes(name), Encoding.Latin1.GetBytes(value)));
            exchange.Response.Send("text/plain"u8, "fine"u8);
        }), Get);
        Assert.StartsWith("HTTP/1.1 200 ", answer);
        Assert.DoesNotContain("stolen", answer);
        Assert.EndsWith("\r\n\r\nfine", answer);
    }

    [Fact]
    public async Task A_type_that_would_change_the_response_is_an_error_of_the_handler()
    {
        string answer = await EngineConnection.AnswerAsync(Answers(static exchange => exchange.Response.Send("text/plain\r\nset-cookie: stolen=1"u8, "a"u8)), Get);
        Assert.StartsWith("HTTP/1.1 500 ", answer);
        Assert.DoesNotContain("stolen", answer);
    }

    /// <summary>What was said of a response that never came is not said of the error.</summary>
    [Fact]
    public async Task The_fields_of_a_handler_that_fails_are_dropped()
    {
        string answer = await EngineConnection.AnswerAsync(Answers(static exchange =>
        {
            exchange.Response.AddHeader("content-encoding"u8, "br"u8);
            throw new NotSupportedException("on purpose");
        }), Get);
        Assert.StartsWith("HTTP/1.1 500 ", answer);
        Assert.DoesNotContain("content-encoding", answer);
    }

    [Theory]
    [InlineData(204)]
    [InlineData(304)]
    public async Task A_status_without_a_body_has_none_nor_a_length_nor_chunks(int status)
    {
        string whole = await EngineConnection.AnswerAsync(Answers(exchange => exchange.Response.SendStatus(status)), Get);
        string started = await EngineConnection.AnswerAsync(Answers(exchange =>
        {
            exchange.Response.Status = status;
            exchange.Response.Start(default, -1);
        }), Get);
        foreach (string answer in new[] { whole, started })
        {
            Assert.StartsWith($"HTTP/1.1 {status} ", answer);
            Assert.DoesNotContain("Transfer-Encoding", answer);
            Assert.DoesNotContain("Content-Length", answer);
            Assert.EndsWith("\r\n\r\n", answer);
            Assert.Equal(1, answer.Split("\r\n\r\n").Length - 1);
        }

        string withBody = await EngineConnection.AnswerAsync(Answers(exchange =>
        {
            exchange.Response.Status = status;
            exchange.Response.Send("text/plain"u8, "a body"u8);
        }), Get);
        Assert.StartsWith("HTTP/1.1 500 ", withBody); // an error of the handler, that a client would take for the next response
        Assert.DoesNotContain("a body", withBody);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task A_status_that_ends_no_request_is_an_error_of_the_handler(int status) =>
        Assert.StartsWith("HTTP/1.1 500 ", await EngineConnection.AnswerAsync(Answers(exchange => exchange.Response.SendStatus(status)), Get));

    [Theory]
    [InlineData(201, "Created")]
    [InlineData(301, "Moved Permanently")]
    [InlineData(302, "Found")]
    [InlineData(401, "Unauthorized")]
    [InlineData(403, "Forbidden")]
    [InlineData(409, "Conflict")]
    [InlineData(422, "Unprocessable Content")]
    [InlineData(429, "Too Many Requests")]
    [InlineData(503, "Service Unavailable")]
    public async Task A_status_has_its_name(int status, string name) =>
        Assert.StartsWith($"HTTP/1.1 {status} {name}\r\n", await EngineConnection.AnswerAsync(Answers(exchange => exchange.Response.SendStatus(status)), Get));

    /// <summary>RFC 9110, 15.5.6.</summary>
    [Fact]
    public async Task A_method_that_a_path_has_not_is_told_those_it_has()
    {
        Router router = Answers(static exchange => exchange.Response.SendStatus(200)).Map(Verb.Post, "/", static _ => default).Map(Verb.Put, "/other", static _ => default);
        string answer = await EngineConnection.AnswerAsync(router, "DELETE / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 405 ", answer);
        Assert.Contains("allow: GET, HEAD, POST\r\n", answer);
    }

    /// <summary>RFC 9110, 15.5.22.</summary>
    [Fact]
    public async Task Another_version_of_WebSockets_is_told_which_one_is_served()
    {
        string answer = await EngineConnection.AnswerAsync(Answers(static exchange => exchange.AcceptWebSocket()),
            "GET / HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 12\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 426 ", answer);
        Assert.Contains("sec-websocket-version: 13\r\n", answer);
        Assert.Contains("upgrade: websocket\r\n", answer);
        Assert.Contains("connection: ", answer, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A second response is an error of the handler: the client would take it for that of its next request.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_has_one_response(bool begins)
    {
        Router router = new Router().Map(Verb.Get, "/", exchange =>
        {
            if (begins)
                exchange.Response.Start("text/plain"u8, -1);
            else
                exchange.Response.Send("text/plain"u8, "first"u8);
            exchange.Response.Send("text/plain"u8, "second"u8);
            return default;
        });
        var connection = new EngineConnection(router);
        await connection.SendAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await connection.Served); // which the host is told of
        await connection.Output.FlushAsync(TestContext.Current.CancellationToken);
        string answer = Encoding.ASCII.GetString(connection.TakeAnswer());
        Assert.Equal(1, answer.Split("HTTP/1.1 ").Length - 1);
        Assert.DoesNotContain("second", answer);
    }

    /// <summary>A piece without a head, or behind a response that is whole, would be bytes that the client takes for something else.</summary>
    [Theory]
    [InlineData(true, "first")]
    [InlineData(false, "")]
    public async Task A_piece_goes_behind_a_head_alone(bool responds, string body)
    {
        Router router = new Router().Map(Verb.Get, "/", async exchange =>
        {
            if (responds)
                exchange.Response.Send("text/plain"u8, "first"u8);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("second"u8.ToArray()));
        }).Map(Verb.Get, "/pieces", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, -1);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("piece"u8.ToArray()));
        });
        var connection = new EngineConnection(router);
        await connection.SendAsync("GET /pieces HTTP/1.1\r\nHost: a\r\n\r\n"); // what it leaves behind is not to count
        connection.TakeAnswer();
        await connection.SendAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        if (responds)
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await connection.Served.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        await connection.Output.FlushAsync(TestContext.Current.CancellationToken);
        string answer = Encoding.ASCII.GetString(connection.TakeAnswer());
        Assert.StartsWith(responds ? "HTTP/1.1 200 " : "HTTP/1.1 500 ", answer);
        Assert.EndsWith("\r\n\r\n" + body, answer);
    }
}
