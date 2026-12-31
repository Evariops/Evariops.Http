using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>The body of a request as its handler has it: what it is, over each version, whole and piece by piece. That nobody keeps it is for the compiler: it is a span.</summary>
public sealed class BodyTests
{
    /// <summary>Posts these pieces, each by itself, and gets what is answered.</summary>
    private static async Task<string> PostAsync(int version, Router router, params string[] pieces)
    {
        if (version is 1 or 11)
        {
            bool isChunked = version == 11;
            var connection = new EngineConnection(router);
            await connection.SendAsync($"POST / HTTP/1.1\r\nHost: a\r\n{(isChunked ? "Transfer-Encoding: chunked" : $"Content-Length: {pieces.Sum(static p => p.Length)}")}\r\n\r\n");
            foreach (string piece in pieces)
                await connection.SendAsync(isChunked ? $"{piece.Length:x}\r\n{piece}\r\n" : piece);
            if (isChunked)
                await connection.SendAsync("0\r\n\r\n");
            string answer = await connection.EndAsync();
            return answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        }

        if (version == 2)
        {
            var connection = new EngineConnection(router, isHttp2: true);
            await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, [0x83, 0x86, 0x84, .. Literal(":authority", "a")])]);
            foreach (string piece in pieces)
                await connection.SendAsync(Frame(Data, 0, 1, Encoding.Latin1.GetBytes(piece)));
            await connection.SendAsync(Frame(Data, EndStream, 1, []));
            var got = new List<(byte Type, byte Flags, int Stream, byte[] Payload)>();
            for (int i = 0; i < 500 && !got.Exists(static f => f.Type == Data && (f.Flags & EndStream) != 0); i++) // a handler may take its time
            {
                got.AddRange(Read(connection.TakeAnswer()));
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }

            return Encoding.Latin1.GetString([.. got.Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]);
        }

        byte[][] frames = [Http3Client.Block(Http3Client.Request("POST")), .. pieces.Select(static p => Http3Client.Frame(Http3Client.Data, Encoding.Latin1.GetBytes(p)))];
        return Encoding.Latin1.GetString(Http3Client.BodyOf(await (await new QuicInMemory(router).AskAsync(frames)).AnswerAsync()));
    }

    /// <summary>Over HTTP/1.1 with a length, and in chunks; then the others.</summary>
    public static TheoryData<int> Versions => [1, 11, 2, 3];

    private static readonly string[] s_pieces = ["abc", new('d', 5000), "e", new('f', 9000), "g"]; // which come in as many pieces of memory

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task A_whole_body_is_in_one_piece(int version) => Assert.Equal(string.Concat(s_pieces), await PostAsync(version, new Router().MapPost("/", static async x =>
    {
        await x.Request.ReadWholeAsync();
        string first = Encoding.Latin1.GetString(x.Request.Body);
        await x.Request.ReadWholeAsync(); // it is there already
        Assert.Equal(first, Encoding.Latin1.GetString(x.Request.Body));
        x.Response.Text(x.Request.Body);
    }), s_pieces));

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Its_pieces_are_all_of_it(int version) => Assert.Equal(string.Concat(s_pieces), await PostAsync(version, new Router().MapPost("/", static async x =>
    {
        x.Response.Start("text/plain"u8, s_pieces.Sum(static p => p.Length));
        while (await x.Request.ReadAsync())
        {
            Assert.False(x.Request.Body.IsEmpty);
            await x.Response.WriteAsync(x.Request.Body);
        }

        Assert.True(x.Request.Body.IsEmpty);
        Assert.False(await x.Request.ReadAsync());
    }), s_pieces));

    /// <summary>Whoever takes it in JSON may look at its bytes too, for a signature of them.</summary>
    [Fact]
    public async Task Who_has_read_the_JSON_has_the_bytes()
    {
        const string Ada = "{\"id\":1,\"name\":\"Ada\"}";
        Router router = new Router().MapPost("/", static (User user, Exchange x) => $"{user.Name} {Encoding.UTF8.GetString(x.Request.Body)}");
        Assert.EndsWith("\r\n\r\nAda " + Ada, await EngineConnection.AnswerAsync(router, $"POST / HTTP/1.1\r\nHost: a\r\nContent-Type: application/json\r\nContent-Length: {Ada.Length}\r\n\r\n{Ada}"));
        byte[] head = Http3Client.Block([.. Http3Client.Request("POST"), Http3Client.Literal("content-type", "application/json")]);
        Assert.Equal("Ada " + Ada, Encoding.UTF8.GetString(Http3Client.BodyOf(await (await new QuicInMemory(router).AskAsync(head, Http3Client.Frame(Http3Client.Data, Encoding.UTF8.GetBytes(Ada)))).AnswerAsync())));
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task What_is_left_after_a_piece_is_read_whole(int version) => Assert.Equal("True", await PostAsync(version, new Router().MapPost("/", static async x =>
    {
        await x.Request.ReadAsync();
        string text = Encoding.Latin1.GetString(x.Request.Body);
        await x.Request.ReadWholeAsync();
        text += Encoding.Latin1.GetString(x.Request.Body);
        x.Response.Text((text == string.Concat(s_pieces)).ToString());
    }), s_pieces));

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task It_is_copied_to_a_stream(int version) => Assert.Equal(string.Concat(s_pieces), await PostAsync(version, new Router().MapPost("/", static async x =>
    {
        using var into = new MemoryStream();
        await x.Request.CopyToAsync(into, TestContext.Current.CancellationToken);
        x.Response.Text(into.ToArray());
    }), s_pieces));

    /// <summary>What a slow stream has been given is its own: the server reads on into its own memory, and not into that.</summary>
    [Theory]
    [MemberData(nameof(Versions))]
    public async Task A_slow_stream_has_what_it_was_given(int version) => Assert.Equal(string.Concat(s_pieces), await PostAsync(version, new Router().MapPost("/", static async x =>
    {
        using var into = new SlowStream();
        await x.Request.CopyToAsync(into, TestContext.Current.CancellationToken);
        x.Response.Text(into.ToArray());
    }), s_pieces));

    private sealed class SlowStream : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(1, cancellationToken);
            Write(buffer.Span);
        }
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task One_that_was_not_read_is_not_taken_for_an_empty_one(int version) => Assert.Equal("said", await PostAsync(version, new Router().MapPost("/", static x =>
    {
        Assert.Contains("ReadWholeAsync", Assert.Throws<InvalidOperationException>(() => _ = x.Request.Body).Message);
        x.Response.Text("said"u8);
    }), "abc"));

    [Fact]
    public async Task Without_one_there_is_nothing_to_wait_for() => Assert.EndsWith("\r\n\r\n0 0 False", await EngineConnection.AnswerAsync(new Router().MapGet("/", static async x =>
    {
        int before = x.Request.Body.Length;
        await x.Request.ReadWholeAsync();
        x.Response.Text($"{before} {x.Request.Body.Length} {await x.Request.ReadAsync()}");
    }), "GET / HTTP/1.1\r\nHost: a\r\n\r\n"));

    /// <summary>What was read of one request is not the body of the next.</summary>
    [Fact]
    public async Task It_is_of_its_request_alone()
    {
        var bodies = new List<string>();
        Router router = new Router().MapPost("/", async x =>
        {
            await x.Request.ReadWholeAsync();
            bodies.Add(Encoding.Latin1.GetString(x.Request.Body));
        }).MapGet("/", x => bodies.Add(Encoding.Latin1.GetString(x.Request.Body)));
        await EngineConnection.AnswerAsync(router, "POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\n\r\nabcPOST / HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nde\r\n0\r\n\r\nGET / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.Equal(["abc", "de", ""], bodies);
    }
}
