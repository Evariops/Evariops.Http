using System.Text;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>A head that comes again with the same bytes is not read again: a handler cannot tell, and the same bytes say something else once the table has changed.</summary>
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

    /// <summary>A field that the table keeps.</summary>
    private static byte[] Kept(string name, string value) => [0x40, .. Literal(name, value).AsSpan(1)];

    private sealed class Client
    {
        private readonly EngineConnection _connection = new(s_router, isHttp2: true);
        private int _next = 1;

        public async Task<string> AskAsync(byte[] block, int body = 0, bool tellsEnd = true)
        {
            int id = _next;
            _next += 2;
            byte[] head = Frame(Headers, (byte)(EndHeaders | (body == 0 && tellsEnd ? EndStream : 0)), id, block);
            await _connection.SendAsync([.. id == 1 ? (byte[])[.. Preface, .. Frame(WindowUpdate, 0, 0, [0x3F, 0, 0, 0])] : [], .. head, .. body > 0 || !tellsEnd ? Frame(Data, EndStream, id, new byte[body]) : []]);
            List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = Read(_connection.TakeAnswer());
            return got.Any(static f => f.Type == GoAway) ? "gone" : got.Any(f => f.Type == RstStream && f.Stream == id) ? "refused" : Text(got.Single(f => f.Type == Data && f.Stream == id).Payload);
        }
    }

    /// <summary>Of many heads, in any order: some are of the same place, for they begin and end the same, and some are not kept.</summary>
    [Fact]
    public async Task It_says_the_same_each_time()
    {
        (byte[] Block, string Said)[] heads =
        [
            .. Enumerable.Range(0, 6).Select(static i => (One("/path", ("x-number", $"{i}"), ("x-same", "same value")), $"Get /path /path  a 0|x-number: {i}|x-same: same value")),
            .. Enumerable.Range(0, 20).Select(static i => (One($"/{i}?q={i}"), $"Get /{i} /{i}?q={i} q={i} a 0")),
            (One("/a/./b/../%63?x=%20"), "Get /a/c /a/./b/../%63?x=%20 x=%20 a 0"),
            (One("/crumbs", ("cookie", "a=b"), ("cookie", "c=d"), ("z", "1")), "Get /crumbs /crumbs  a 0|cookie: a=b; c=d|z: 1"),
            (One("/cookie", ("cookie", "a=b; c=d")), "Get /cookie /cookie  a 0|cookie: a=b; c=d"),
            (One("/large", [.. Enumerable.Range(0, 9).Select(static i => ($"x-{i}", new string('v', 100)))]), $"Get /large /large  a 0|{string.Join('|', Enumerable.Range(0, 9).Select(static i => $"x-{i}: {new string('v', 100)}"))}"),
        ];
        var client = new Client();
        var random = new Random(11);
        for (int i = 0; i < 2_000; i++)
        {
            (byte[] block, string said) = heads[random.Next(random.Next(3) == 0 ? heads.Length : 8)];
            Assert.Equal(said, await client.AskAsync(block));
        }

        static byte[] One(string path, params (string Name, string Value)[] fields) => [0x82, 0x86, .. Literal(":path", path), .. Literal(":authority", "a"), .. fields.SelectMany(static f => Literal(f.Name, f.Value))];
    }

    /// <summary>The last field of it is by its number: that of the newest in the table.</summary>
    [Fact]
    public async Task It_says_what_the_table_holds_now()
    {
        byte[] block = [0x82, 0x86, 0x84, 0xBE];
        var client = new Client();
        foreach (string value in (string[])["1", "2", "1"])
        {
            Assert.Equal($"Get / /   0|x: {value}", await client.AskAsync([0x82, 0x86, 0x84, .. Kept("x", value)]));
            for (int i = 0; i < 4; i++)
                Assert.Equal($"Get / /   0|x: {value}", await client.AskAsync(block));
        }

        Assert.Equal("Get / /   0", await client.AskAsync([0x20, 0x82, 0x86, 0x84])); // the client has dropped all of it
        Assert.Equal("gone", await client.AskAsync(block));
    }

    /// <summary>The same head is that of a request with a body, then that of one without: the length that it tells is wrong then.</summary>
    [Fact]
    public async Task It_is_wrong_when_what_comes_behind_it_is()
    {
        byte[] block = [0x83, 0x86, 0x84, .. Literal("content-length", "3")];
        var client = new Client();
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal("Post / /   3|content-length: 3", await client.AskAsync(block, 3));
            Assert.Equal("refused", await client.AskAsync(block));
            Assert.Equal("refused", await client.AskAsync(block, 2));
            Assert.Equal("refused", await client.AskAsync(block, 4));
        }
    }

    /// <summary>What a handler is given is its own: a path that is longer, or a body, leaves nothing for the next one.</summary>
    [Fact]
    public async Task It_is_that_of_no_other_client()
    {
        Client first = new(), second = new();
        byte[] block = [0x82, 0x86, 0x84, 0xBE];
        await first.AskAsync([0x82, 0x86, 0x84, .. Kept("x", "of the first")]);
        await second.AskAsync([0x82, 0x86, 0x84, .. Kept("x", "of the second")]);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal("Get / /   0|x: of the first", await first.AskAsync(block));
            Assert.Equal("Get / /   0|x: of the second", await second.AskAsync(block));
        }
    }
}
