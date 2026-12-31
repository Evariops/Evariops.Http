using System.Buffers;

namespace Evariops.Http.Tests.Http1;

public sealed class RequestTests
{
    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/hello", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "hello"u8);
            return default;
        })
        .Map(Verb.Post, "/echo", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1024);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Send("text/plain"u8, body);
        });

    [Fact]
    public async Task A_request_gets_the_response_of_its_route()
    {
        string answer = await EngineConnection.AnswerAsync(s_router, "GET /hello HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 OK\r\nDate: ", answer);
        Assert.EndsWith("Content-Type: text/plain\r\nContent-Length: 5\r\n\r\nhello", answer);
    }

    [Fact]
    public async Task Requests_that_come_together_are_answered_in_order()
    {
        string answer = await EngineConnection.AnswerAsync(s_router,
            "POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\n\r\none"
            + "POST /echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n3\r\ntwo\r\n0\r\n\r\n");
        Assert.Equal(2, answer.Split("HTTP/1.1 200 OK").Length - 1);
        Assert.True(answer.IndexOf("one", StringComparison.Ordinal) < answer.IndexOf("two", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("GET /none HTTP/1.1\r\nHost: a\r\n\r\n", 404)]
    [InlineData("POST /hello HTTP/1.1\r\nHost: a\r\nContent-Length: 0\r\n\r\n", 405)]
    [InlineData("GET /hello HTTP/1.1\r\n\r\n", 400)] // no host
    [InlineData("GET /hello HTTP/2.0\r\nHost: a\r\n\r\n", 505)]
    [InlineData("POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400)] // two lengths
    [InlineData("POST /echo HTTP/1.1\r\nHost: a\r\nContent-Length: 1025\r\n\r\n", 413)]
    public async Task What_cannot_be_served_is_told_why(string request, int status) =>
        Assert.StartsWith($"HTTP/1.1 {status} ", await EngineConnection.AnswerAsync(s_router, request));
}
