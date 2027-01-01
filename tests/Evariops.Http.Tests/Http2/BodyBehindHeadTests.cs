using System.Text;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>When the handler of a request that has a body begins: once its body is there, or all that came is taken, whichever is first.</summary>
public sealed class BodyBehindHeadTests
{
    private int _begun;
    private readonly Router _router;
    private readonly EngineConnection _connection;

    public BodyBehindHeadTests()
    {
        _router = new Router()
            .Map(Verb.Post, "/", async exchange =>
            {
                _begun++;
                ValueTask reading = exchange.Request.ReadWholeAsync(100_000);
                bool isThere = reading.IsCompleted;
                await reading;
                exchange.Response.Send("text/plain"u8, Encoding.ASCII.GetBytes($"{exchange.Request.Body.Length} {(isThere ? "there" : "later")}"));
            })
            .Map(Verb.Get, "/", exchange =>
            {
                _begun++;
                exchange.Response.Send("text/plain"u8, "got"u8);
                return default;
            });
        _connection = new EngineConnection(_router, isHttp2: true);
    }

    private static byte[] Head(int id, string method = "POST", bool ends = false) =>
        Frame(Headers, (byte)(EndHeaders | (ends ? EndStream : 0)), id, [.. Literal(":method", method), .. Literal(":scheme", "http"), .. Literal(":path", "/"), .. Literal(":authority", "a")]);

    private static byte[] Body(int id, int length, bool ends = true) => Frame(Data, ends ? EndStream : (byte)0, id, new byte[length]);

    private async Task BeginAsync(params byte[][] frames)
    {
        await _connection.SendAsync([.. Preface, .. frames.SelectMany(static f => f)]);
    }

    /// <summary>What each request was answered since.</summary>
    private Dictionary<int, string> Answers() => Read(_connection.TakeAnswer()).Where(static f => f.Type == Data).GroupBy(static f => f.Stream)
        .ToDictionary(static g => g.Key, static g => Encoding.ASCII.GetString([.. g.SelectMany(static f => f.Payload)]));

    /// <summary>What comes together is taken before anything waits for it, in whatever order the frames lie.</summary>
    [Fact]
    public async Task A_body_that_came_with_its_head_is_not_waited_for()
    {
        await BeginAsync(Head(1), Body(1, 10), Head(3), Head(5), Body(5, 30, ends: false), Head(7, "GET", ends: true), Body(3, 20), Body(5, 5));
        Assert.Equal(new Dictionary<int, string> { [1] = "10 there", [3] = "20 there", [5] = "35 there", [7] = "got" }, Answers());
        Assert.Equal(4, _begun);
    }

    /// <summary>But nobody waits for a body to begin: the handler may have something to say before, and the client may wait for it.</summary>
    [Fact]
    public async Task A_handler_begins_though_its_body_is_not_there()
    {
        await BeginAsync(Head(1));
        Assert.Equal(1, _begun);
        await _connection.SendAsync([.. Body(1, 10, ends: false), .. Head(3), .. Body(3, 1, ends: false)]);
        Assert.Equal((2, 0), (_begun, Answers().Count));
        await _connection.SendAsync([.. Body(3, 1), .. Body(1, 10)]);
        Assert.Equal(new Dictionary<int, string> { [1] = "20 later", [3] = "2 later" }, Answers());
        Assert.Equal(2, _begun);
    }

    /// <summary>A request that is given up by then is nobody's work, and the others go on.</summary>
    [Fact]
    public async Task A_request_that_is_given_up_at_once_never_begins()
    {
        await BeginAsync(Head(1), Frame(RstStream, 0, 1, [0, 0, 0, 8]), Head(3), Head(5), Frame(RstStream, 0, 3, [0, 0, 0, 8]), Body(5, 5));
        Assert.Equal(new Dictionary<int, string> { [5] = "5 there" }, Answers());
        Assert.Equal(1, _begun);
        await _connection.SendAsync([.. Head(7), .. Body(7, 7)]);
        Assert.Equal(new Dictionary<int, string> { [7] = "7 there" }, Answers());
    }

    /// <summary>Of a head that is too large, what does not fit is not there: its request is refused, and no handler takes the rest for all of it, though what comes behind the body is short.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_head_that_is_too_large_is_refused_whatever_comes_behind_it(bool hasTrailers)
    {
        byte[] head = Frame(Headers, EndHeaders, 1, [.. Literal(":method", "POST"), .. Literal(":scheme", "http"), .. Literal(":path", "/"), .. Literal(":authority", "a"), .. Enumerable.Range(0, 10).SelectMany(static i => Literal($"x-{i}", new string('v', 100)))]);
        var connection = new EngineConnection(_router, isHttp2: true, new HttpServerLimits { MaxRequestHeadersTotalSize = 1024 });
        await connection.SendAsync([.. Preface, .. head, .. hasTrailers ? Frame(Headers, EndHeaders | EndStream, 1, Literal("x-t", "1")) : Body(1, 1)]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> answer = Read(connection.TakeAnswer());
        Assert.Equal([0x08, 3, .. "431"u8], answer.Single(static f => f is { Type: Headers, Stream: 1 }).Payload[..5]);
        Assert.Equal(0, _begun);
    }

    /// <summary>When the connection ends on what came behind, those that have not begun never do.</summary>
    [Fact]
    public async Task Nothing_is_left_of_them_when_the_connection_ends()
    {
        await BeginAsync(Head(1), Body(1, 1), Head(3), Head(5), Frame(Data, 0, 0, [1]));
        await _connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, _begun);
        Assert.Contains(Read(_connection.TakeAnswer()), static f => f.Type == GoAway);
    }

    /// <summary>A client that takes nothing of its responses has those that it asks for meanwhile wait, with their bodies.</summary>
    [Fact]
    public async Task They_come_in_their_turn()
    {
        await BeginAsync([.. Enumerable.Range(0, 100).SelectMany(static i => (byte[][])[Head((4 * i) + 1), Head((4 * i) + 3), Body((4 * i) + 3, 3), Body((4 * i) + 1, 1)])]);
        Dictionary<int, string> answers = Answers();
        Assert.Equal(200, answers.Count);
        Assert.All(answers, static a => Assert.Equal(a.Key % 4 == 1 ? "1 there" : "3 there", a.Value));
    }
}
