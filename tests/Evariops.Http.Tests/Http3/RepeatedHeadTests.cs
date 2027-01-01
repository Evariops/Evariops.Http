using System.Text;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Http3;

/// <summary>A head that comes again with the same bytes is not read again: a handler cannot tell.</summary>
public sealed class RepeatedHeadTests
{
    private static readonly Router s_router = new Router().Map(Verb.Get, "/", TellAsync).Map(Verb.Get, "/{*rest}", TellAsync).Map(Verb.Post, "/", TellAsync);

    private static async ValueTask TellAsync(Exchange exchange)
    {
        await exchange.Request.ReadWholeAsync(1000);
        HttpRequest request = exchange.Request;
        var text = new StringBuilder($"{request.Verb} {Text(request.Path)} {Text(request.Target)} {Text(request.Query)} {Text(request.Authority)} {request.Body.Length}");
        for (int i = 0; i < request.HeaderCount; i++)
        {
            request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
            text.Append($"|{Text(name)}: {Text(value)}");
        }

        exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(text.ToString()));
    }

    private static string Text(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    private static byte[] One(string path, params (string Name, string Value)[] fields) => Block([.. Request(path: path), .. fields.Select(static f => Literal(f.Name, f.Value))]);

    /// <summary>What a handler was given, or how the stream ended.</summary>
    private static async Task<string> AskAsync(QuicInMemory connection, byte[] head, int body = 0, bool isTogether = true)
    {
        QuicInMemoryStream stream = connection.Open();
        byte[] rest = body > 0 ? Frame(Data, new byte[body]) : [];
        if (!isTogether)
            await stream.SendAsync(head);
        await stream.SendAsync(isTogether ? [.. head, .. rest] : rest, ends: true);
        await stream.Over;
        return stream.IsAnswerCut ? $"cut: {await stream.AnswerCut:x}" : Text((await stream.AnswerAsync()).Single(static f => f.Type == Data).Payload);
    }

    /// <summary>Of many heads, in any order: some are of the same place, for they begin and end the same, and some are not kept.</summary>
    [Fact]
    public async Task It_says_the_same_each_time()
    {
        (byte[] Head, string Said)[] heads =
        [
            .. Enumerable.Range(0, 6).Select(static i => (One("/path", ("x-number", $"{i}"), ("x-same", "same value")), $"Get /path /path  a 0|x-number: {i}|x-same: same value")),
            .. Enumerable.Range(0, 20).Select(static i => (One($"/{i}?q={i}"), $"Get /{i} /{i}?q={i} q={i} a 0")),
            (One("/a/./b/../%63?x=%20"), "Get /a/c /a/./b/../%63?x=%20 x=%20 a 0"),
            (One("/crumbs", ("cookie", "a=b"), ("cookie", "c=d"), ("z", "1")), "Get /crumbs /crumbs  a 0|cookie: a=b; c=d|z: 1"),
            (One("/large", [.. Enumerable.Range(0, 9).Select(static i => ($"x-{i}", new string('v', 100)))]), $"Get /large /large  a 0|{string.Join('|', Enumerable.Range(0, 9).Select(static i => $"x-{i}: {new string('v', 100)}"))}"),
        ];
        var connection = new QuicInMemory(s_router);
        var random = new Random(11);
        for (int i = 0; i < 1_000; i++)
        {
            (byte[] head, string said) = heads[random.Next(random.Next(3) == 0 ? heads.Length : 8)];
            Assert.Equal(said, await AskAsync(connection, head, isTogether: random.Next(2) == 0));
        }
    }

    /// <summary>The same head is that of a request with a body, then that of one without: the length that it tells is wrong then, each time.</summary>
    [Fact]
    public async Task It_is_wrong_when_what_comes_behind_it_is()
    {
        const string Malformed = "cut: 10e";
        byte[] head = Block([.. Request("POST"), Literal("content-length", "3")]);
        var connection = new QuicInMemory(s_router);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal("Post / /  a 3|content-length: 3", await AskAsync(connection, head, 3));
            Assert.Equal(Malformed, await AskAsync(connection, head));
            Assert.Equal(Malformed, await AskAsync(connection, head, 2));
            Assert.Equal(Malformed, await AskAsync(connection, head, 4));
        }
    }

    /// <summary>One that is none of a request is refused each time that it comes.</summary>
    [Fact]
    public async Task One_that_is_wrong_is_wrong_again()
    {
        var connection = new QuicInMemory(s_router);
        byte[][] wrong = [Block(Literal(":method", "GET"), Literal(":path", "/")), One("/", ("Upper", "1")), One("/", ("host", "other")), Block([.. Request(), Literal(":path", "/twice")])];
        for (int i = 0; i < 4; i++)
        {
            foreach (byte[] head in wrong)
                Assert.Equal("cut: 10e", await AskAsync(connection, head));
        }

        Assert.Equal("Get / /  a 0", await AskAsync(connection, Get()));
    }

    /// <summary>Streams are served by many threads: each has what its own head says.</summary>
    [Fact]
    public async Task Many_at_once_have_each_their_own()
    {
        var connection = new QuicInMemory(s_router);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(number => Task.Run(async () =>
        {
            for (int i = 0; i < 300; i++)
                Assert.Equal($"Get /{number} /{number}  a 0|x: {number}", await AskAsync(connection, One($"/{number}", ("x", $"{number}")), isTogether: i % 2 == 0));
        }, TestContext.Current.CancellationToken)));
    }

    /// <summary>Once a request is over, its stream may be that of another: nothing of it is called any more, however the request went.</summary>
    [Fact]
    public async Task A_stream_is_left_once_its_request_is_over()
    {
        var connection = new QuicInMemory(s_router);
        var streams = new List<QuicInMemoryStream>();
        foreach (byte[] head in (byte[][])[Get(), Block(Literal(":method", "GET")), One("/rest"), Block([.. Request("POST"), Literal("content-length", "3")])])
        {
            QuicInMemoryStream stream = connection.Open();
            streams.Add(stream);
            await stream.SendAsync(head, ends: true);
            await stream.Over;
        }

        for (int i = 0; i < 5000 && !streams.TrueForAll(static s => s.IsLeft); i++)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        Assert.All(streams, static s => Assert.True(s.IsLeft));
        connection.Wait(100);
        connection.Stop();
        connection.Leave();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
