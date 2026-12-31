using System.Text;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Conformance;

/// <summary>What comes behind a body has a bound, as what comes before it has (RFC 6585, 5): past it the request is refused, and no other, over each version of HTTP.</summary>
public sealed class Trailers
{
    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Post, "/whole", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1_000);
            exchange.Response.Send("text/plain"u8, "read"u8);
        })
        .Map(Verb.Post, "/pieces", static async exchange =>
        {
            while (await exchange.Request.ReadAsync())
            {
            }

            exchange.Response.Send("text/plain"u8, "read"u8);
        })
        .Map(Verb.Post, "/unread", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "not read"u8);
            return default;
        });

    /// <summary>So many trailers, each with a value of so many bytes, and whether they are taken.</summary>
    public static MatrixTheoryData<string, (int Count, int Length, bool AreTaken)> Sizes => new(["/whole", "/pieces"], [(1, 10, true), (100, 10, true), (101, 10, false), (400, 100, false), (5, 8_000, false)]);

    private static IEnumerable<(string Name, string Value)> Fields(int count, int length) => Enumerable.Range(0, count).Select(i => ($"x{i}", new string('a', length)));

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Over_HTTP1(string path, (int Count, int Length, bool AreTaken) of)
    {
        string trailers = string.Concat(Fields(of.Count, of.Length).Select(static f => $"{f.Name}: {f.Value}\r\n"));
        var connection = new EngineConnection(s_router);
        await connection.SendAsync($"POST {path} HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n{trailers}\r\n");
        Assert.StartsWith($"HTTP/1.1 {(of.AreTaken ? 200 : 431)} ", await connection.EndAsync());
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Over_HTTP2(string path, (int Count, int Length, bool AreTaken) of)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. FrameClient.Preface, .. FrameClient.Get(1, "/")]);
        connection.TakeAnswer();
        await connection.SendAsync([.. Post(3, path), .. Behind(3, of.Count, of.Length)]);
        Assert.Equal(of.AreTaken ? 200 : 431, StatusOfHttp2(connection.TakeAnswer(), 3));
        await connection.SendAsync(FrameClient.Get(5, "/"));
        Assert.Equal(200, StatusOfHttp2(connection.TakeAnswer(), 5)); // the connection goes on
        Assert.False(connection.Served.IsCompleted);
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Over_HTTP3(string path, (int Count, int Length, bool AreTaken) of)
    {
        var connection = new QuicInMemory(s_router);
        byte[] trailers = Block([.. Fields(of.Count, of.Length).Select(static f => Literal(f.Name, f.Value))]);
        QuicInMemoryStream stream = await connection.AskAsync([.. Block(Request("POST", path)), .. Frame(Data, 1), .. trailers]);
        Assert.Equal(of.AreTaken ? 200 : 431, StatusOf((await stream.AnswerAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))[0].Payload));
        Assert.Equal(200, StatusOf((await (await connection.AskAsync(Get())).AnswerAsync())[0].Payload));
        Assert.False(connection.IsClosed);
    }

    /// <summary>Whoever does not read the body has answered already, and what comes behind it changes nothing.</summary>
    [Theory]
    [InlineData(101, 10)]
    [InlineData(5, 8_000)]
    public async Task Nobody_reads_them_over_HTTP3(int count, int length)
    {
        var connection = new QuicInMemory(s_router);
        byte[] trailers = Block([.. Fields(count, length).Select(static f => Literal(f.Name, f.Value))]);
        QuicInMemoryStream stream = await connection.AskAsync([.. Block(Request("POST", "/unread")), .. Frame(Data, 1), .. trailers]);
        Assert.Equal("not read", Encoding.ASCII.GetString(BodyOf(await stream.AnswerAsync())));
        await stream.Over.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(200, StatusOf((await (await connection.AskAsync(Get())).AnswerAsync())[0].Payload));
        connection.Leave();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // and not by an error
    }

    /// <summary>The same, and the others that run meanwhile see nothing of it.</summary>
    [Fact]
    public async Task Nobody_else_is_harmed()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. FrameClient.Preface, .. Post(1, "/whole"), .. Post(3, "/unread"), .. Behind(3, 101, 10)]);
        byte[] answer = connection.TakeAnswer();
        Assert.Equal(200, StatusOfHttp2(answer, 3));
        Assert.DoesNotContain(FrameClient.Read(answer), static f => f.Type is FrameClient.GoAway or FrameClient.RstStream);
        await connection.SendAsync(FrameClient.Frame(FrameClient.Data, FrameClient.EndStream, 1, [1]));
        Assert.Equal(200, StatusOfHttp2(connection.TakeAnswer(), 1));
    }

    /// <summary>They cost the server as much as a head that is too large does: a client that goes on so is cut.</summary>
    [Fact]
    public async Task Hundreds_of_them_end_the_connection()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(FrameClient.Preface);
        connection.TakeAnswer();
        for (int i = 0; i < 150 && !connection.Served.IsCompleted; i++)
            await connection.SendAsync([.. Post(2 * i + 1, "/whole"), .. Behind(2 * i + 1, 101, 10)]);
        (byte Type, byte Flags, int Stream, byte[] Payload) end = Assert.Single(FrameClient.Read(connection.TakeAnswer()), static f => f.Type == FrameClient.GoAway);
        Assert.Equal(11, end.Payload[7]); // ENHANCE_YOUR_CALM
    }

    // ---- The client of HTTP/2 --------------------------------------------------------------------------------------

    private static byte[] Post(int stream, string path) =>
    [
        .. FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders, stream, [0x83, 0x86, .. FrameClient.Literal(":path", path), .. FrameClient.Literal(":authority", "a")]),
        .. FrameClient.Frame(FrameClient.Data, 0, stream, [1]),
    ];

    /// <summary>Trailers, in as many frames as they take.</summary>
    private static byte[] Behind(int stream, int count, int length)
    {
        const byte Continuation = 9;
        byte[][] pieces = [.. Fields(count, length).SelectMany(static f => LiteralOfAnyLength(f.Name, f.Value)).Chunk(16_000)];
        return
        [
            .. pieces.SelectMany((piece, i) => FrameClient.Frame(i == 0 ? FrameClient.Headers : Continuation,
                (byte)((i == 0 ? FrameClient.EndStream : 0) | (i == pieces.Length - 1 ? FrameClient.EndHeaders : 0)), stream, piece)),
        ];
    }

    private static byte[] LiteralOfAnyLength(string name, string value)
    {
        var length = new List<byte>();
        if (value.Length < 127)
        {
            length.Add((byte)value.Length);
        }
        else
        {
            length.Add(127);
            int rest = value.Length - 127;
            for (; rest >= 128; rest >>= 7)
                length.Add((byte)(rest | 128));
            length.Add((byte)rest);
        }

        return [0, (byte)name.Length, .. Encoding.ASCII.GetBytes(name), .. length, .. Encoding.ASCII.GetBytes(value)];
    }

    /// <summary>Of the response of a stream, or 0: it has none.</summary>
    private static int StatusOfHttp2(byte[] answer, int stream)
    {
        byte[]? head = FrameClient.Read(answer).Where(f => f.Type == FrameClient.Headers && f.Stream == stream).Select(static f => f.Payload).FirstOrDefault();
        return head is null ? 0 : head[0] == 0x88 ? 200 : int.Parse(head.AsSpan(2, 3), System.Globalization.CultureInfo.InvariantCulture); // a name of the table, and three digits
    }
}
