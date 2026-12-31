using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>Fields and pieces of a body that are texts, and not bytes that somebody has made of them.</summary>
public sealed class WrittenTextTests
{
    private const string Get = "GET / HTTP/1.1\r\nHost: a\r\n\r\n";

    [Fact]
    public async Task A_field_is_the_same_however_it_is_said()
    {
        string large = new('v', 5000);
        string answer = await EngineConnection.AnswerAsync(new Router().MapGet("/", x =>
        {
            x.Response.AddHeader("x-bytes"u8, "one"u8);
            x.Response.AddHeader("x-value"u8, "two");
            x.Response.AddHeader("X-Text", "Three");
            x.Response.AddHeader("x-large", large);
            x.Response.AddHeader("x-empty", "");
        }), Get);
        Assert.StartsWith("HTTP/1.1 204 ", answer);
        Assert.Contains($"\r\nx-bytes: one\r\nx-value: two\r\nx-text: Three\r\nx-large: {large}\r\nx-empty: \r\n", answer);
    }

    /// <summary>What could end the response and begin another is refused in a text too, and so is what HTTP has no one way to write.</summary>
    [Theory]
    [InlineData("x-name", "a\r\nset-cookie: stolen=1")]
    [InlineData("x-name", "a\0b")]
    [InlineData("x-name", " a")]
    [InlineData("x-name", "é")]
    [InlineData("x-na me", "a")]
    [InlineData("x-name\r\nset-cookie", "a")]
    [InlineData("x-é", "a")]
    [InlineData("", "a")]
    [InlineData("Content-Length", "3")]
    [InlineData("Connection", "close")]
    public async Task A_text_that_is_no_field_is_refused(string name, string value)
    {
        string answer = await EngineConnection.AnswerAsync(new Router().MapGet("/", x =>
        {
            Assert.Throws<ArgumentException>(() => x.Response.AddHeader(name, value));
            Assert.Throws<ArgumentException>(() => x.Response.AddHeader(Encoding.Latin1.GetBytes(name), value));
            x.Response.Text("fine"u8);
        }), Get);
        Assert.StartsWith("HTTP/1.1 200 ", answer);
        Assert.DoesNotContain("stolen", answer);
    }

    [Fact]
    public async Task A_name_longer_than_any_is_refused() =>
        Assert.StartsWith("HTTP/1.1 200 ", await EngineConnection.AnswerAsync(new Router().MapGet("/", static x =>
        {
            Assert.Throws<ArgumentException>(() => x.Response.AddHeader(new string('x', 1000), "a"));
            x.Response.Text("fine"u8);
        }), Get));

    /// <summary>A piece is copied before the call returns, by each version: what it was made of is the handler's again, though nothing has left yet.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Pieces_are_texts_in_each_version(int version)
    {
        string large = new('é', 10_000);
        Router router = new Router().MapGet("/", async x =>
        {
            x.Response.Start("text/plain; charset=utf-8"u8, -1);
            await x.Response.WriteAsync("déjà "); // a text
            await x.Response.WriteAsync("vu "u8); // the same in UTF-8
            await x.Response.WriteAsync("");
            byte[] mine = [.. "abc"u8];
            ValueTask written = x.Response.WriteAsync(mine);
            mine.AsSpan().Fill((byte)'?');
            await written;
            await x.Response.WriteAsync(large);
        });
        byte[] body;
        if (version == 1)
        {
            string answer = await EngineConnection.AnswerAsync(router, "GET / HTTP/1.0\r\n\r\n"); // without chunks
            body = Encoding.Latin1.GetBytes(answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
        }
        else if (version == 2)
        {
            var connection = new EngineConnection(router, isHttp2: true);
            await connection.SendAsync([.. Preface, .. Get(1, "/")]);
            body = [.. Read(connection.TakeAnswer()).Where(static f => f.Type == 0).SelectMany(static f => f.Payload)];
        }
        else
        {
            body = Http3Client.BodyOf(await (await new QuicInMemory(router).AskAsync(Http3Client.Get())).AnswerAsync());
        }

        Assert.Equal("déjà vu abc" + large, Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task A_text_that_is_longer_than_was_told_is_an_error_of_the_handler() =>
        Assert.EndsWith("\r\n\r\nabc", await EngineConnection.AnswerAsync(new Router().MapGet("/", static async x =>
        {
            x.Response.Start("text/plain"u8, 3);
            await x.Response.WriteAsync("abc");
            Assert.Throws<InvalidOperationException>(() => { _ = x.Response.WriteAsync("d"); });
        }), Get));
}
