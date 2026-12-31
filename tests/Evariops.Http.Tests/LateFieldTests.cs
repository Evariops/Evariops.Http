using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>What a handler says of a response that has left is too late for it, and is of no other: behind a proxy, the next one on the connection may be somebody else's.</summary>
public sealed class LateFieldTests
{
    private static readonly Router s_router = new Router()
        .MapGet("/late", static x =>
        {
            x.Response.Text("late"u8);
            AddTooLate(x);
        })
        .MapGet("/started", static async x =>
        {
            x.Response.Start("text/plain"u8, 4);
            AddTooLate(x);
            await x.Response.WriteAsync("late"u8);
        })
        .MapGet("/twice", static x => // the second one says how it is coded before it is found to be too much
        {
            x.Response.Text("late"u8);
            Assert.Throws<InvalidOperationException>(() => x.Response.Json(new User(1, new string('a', 1000))));
        })
        .MapGet("/next", static x => x.Response.Text("next"u8));

    private static void AddTooLate(Exchange x)
    {
        Assert.Throws<InvalidOperationException>(() => x.Response.AddHeader("x-late"u8, "1"u8));
        Assert.Throws<InvalidOperationException>(() => x.Response.AddHeader("x-late", "1"));
        Assert.Throws<InvalidOperationException>(() => x.Response.AddCookie("late", "1"));
        Assert.Throws<InvalidOperationException>(() => x.Response.DeleteCookie("late"));
        Assert.Throws<InvalidOperationException>(() => x.Response.Status = 500);
        Assert.Throws<InvalidOperationException>(() => x.Response.MayBeCompressed = false);
        Assert.Equal(200, x.Response.Status); // what the client has, and what the log of the server says
    }

    [Theory]
    [InlineData("/late")]
    [InlineData("/started")]
    [InlineData("/twice")]
    public async Task It_does_not_go_with_the_next_response(string path)
    {
        string answers = await EngineConnection.AnswerAsync(s_router, $"GET {path} HTTP/1.1\r\nHost: a\r\nAccept-Encoding: br\r\n\r\nGET /next HTTP/1.1\r\nHost: a\r\n\r\n");
        AssertClean(answers);
        Assert.EndsWith("next", answers);
        Assert.Contains("\r\n\r\nlate", answers);

        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Get(1, path), .. Get(3, "/next")]);
        AssertClean(Encoding.Latin1.GetString(connection.TakeAnswer()));

        var quic = new QuicInMemory(s_router);
        await (await quic.AskAsync(Http3Client.Get(path))).AnswerAsync();
        AssertClean(string.Concat((await (await quic.AskAsync(Http3Client.Get("/next"))).AnswerAsync()).Select(static f => Encoding.Latin1.GetString(f.Payload))));
    }

    private static void AssertClean(string answers) => Assert.All((string[])["x-late", "set-cookie", "content-encoding", "vary"], one => Assert.DoesNotContain(one, answers));
}
