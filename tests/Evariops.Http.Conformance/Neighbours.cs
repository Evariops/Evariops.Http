using System.Buffers;
using System.Globalization;
using System.Text;
using Evariops.Http.Http2;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;

namespace Evariops.Http.Conformance;

/// <summary>
/// A request has nothing of those before it on its connection, nor of those beside it, though it has the memory that they had (as CVE-2020-13943, CVE-2026-77762, CVE-2026-86350 and CVE-2026-88041 have it
/// elsewhere). Requests of every kind are mixed up, right, wrong and given up: each gets the response that it gets alone.
/// </summary>
public sealed class Neighbours
{
    /// <summary>A request, and in how many pieces its body comes.</summary>
    /// <param name="Verb">Its method.</param>
    /// <param name="Target">What it asks for.</param>
    /// <param name="Fields">Those that it has beside what every one has.</param>
    /// <param name="Pieces">Of its body.</param>
    /// <param name="Trailers">What comes behind that.</param>
    /// <param name="IsGivenUp">Whether its client gives it up before its end: nobody waits for the response.</param>
    private sealed record Asked(string Verb, string Target, (string Name, string Value)[] Fields, string[] Pieces, (string Name, string Value)[] Trailers, bool IsGivenUp = false);

    private static readonly Asked[] s_kinds =
    [
        new("GET", "/tells", [], [], []),
        new("GET", "/tells?a=1", [("x-one", "1"), ("cookie", "c=1"), ("x-two", "2"), ("cookie", "d=2")], [], []),
        new("POST", "/tells", [("x-one", "other")], ["abc"], []),
        new("POST", "/tells?b", [], ["abc", "de", new string('f', 100)], [("x-sum", "294"), ("x-other", "trailer")]),
        new("POST", "/tells", [("content-length", "5")], ["ab", "cde"], []),
        new("POST", "/pieces", [], ["abc", "def"], [("x-sum", "12")]),
        new("POST", "/pieces", [], ["abc"], []),
        new("POST", "/late", [], ["abc"], []),
        new("GET", "/own?of-it", [], [], []),
        new("HEAD", "/tells", [("x-one", "head")], [], []),
        new("GET", "/fails", [("x-one", "failed")], [], []),
        new("GET", "/nowhere", [("x-one", "nowhere")], [], []),
        new("POST", "/unread", [("x-one", "unread")], ["not", "read"], [("x-sum", "unread")]),
        new("GET", "/%zz", [], [], []),
        new("POST", "/tells", [("x-one", "too many")], ["abc"], [.. Enumerable.Range(0, 101).Select(static i => ($"x-{i}", "many"))]),
        new("POST", "/little", [("x-one", "too large")], ["abcdefghijkl"], []),
        new("GET", "/tells", [("x wrong", "1")], [], []),
        new("POST", "/tells", [("content-length", "9")], ["short"], []),
        new("POST", "/tells", [("x-one", "given up")], ["abc", "never"], [("x-sum", "given up")], IsGivenUp: true),
        new("POST", "/pieces", [("x-one", "given up")], ["abc", "never"], [("x-sum", "given up")], IsGivenUp: true),
        new("POST", "/late", [("x-one", "given up")], ["abc", "never"], [], IsGivenUp: true),
        new("GET", "/waits", [("x-one", "given up")], [], [], IsGivenUp: true),
    ];

    // ---- The server ------------------------------------------------------------------------------------------------

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/tells", static exchange =>
        {
            Tell(exchange, default);
            return default;
        })
        .Map(Verb.Post, "/tells", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1_000);
            Tell(exchange, exchange.Request.Body);
        })
        .Map(Verb.Post, "/little", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(10);
            Tell(exchange, exchange.Request.Body);
        })
        .Map(Verb.Post, "/late", static async exchange =>
        {
            exchange.Response.Status = 203;
            exchange.Response.AddHeader("x-late"u8, "yes"u8); // which waits for a response that may never be
            await exchange.Request.ReadWholeAsync(1_000);
            Tell(exchange, exchange.Request.Body);
        })
        .Map(Verb.Post, "/unread", static exchange =>
        {
            Tell(exchange, default, withTrailers: false); // which may have come by then, or not
            return default;
        })
        .Map(Verb.Post, "/pieces", static async exchange =>
        {
            exchange.Response.AddHeader("x-pieces"u8, "yes"u8);
            exchange.Response.Start("text/plain"u8, -1);
            while (await exchange.Request.ReadAsync())
                await exchange.Response.WriteAsync(exchange.Request.Body);
            if (exchange.Request.TryGetTrailer("x-sum"u8, out ReadOnlySpan<byte> sum))
                exchange.Response.AddTrailer("x-sum"u8, sum);
        })
        .Map(Verb.Get, "/own", static exchange =>
        {
            exchange.Response.Status = 201;
            exchange.Response.AddHeader("x-own"u8, exchange.Request.Query);
            exchange.Response.Send("text/own"u8, "own"u8);
            return default;
        })
        .Map(Verb.Get, "/fails", static exchange =>
        {
            exchange.Response.Status = 202;
            exchange.Response.AddHeader("x-failed"u8, "yes"u8);
            throw new InvalidOperationException("It is meant to.");
        })
        .Map(Verb.Get, "/waits", static _ => new ValueTask(new TaskCompletionSource().Task));

    /// <summary>All that a handler sees of a request.</summary>
    private static void Tell(Exchange exchange, ReadOnlySpan<byte> body, bool withTrailers = true)
    {
        var text = new StringBuilder($"{exchange.Request.Verb} {Encoding.Latin1.GetString(exchange.Request.Path)}?{Encoding.Latin1.GetString(exchange.Request.Query)}@{Encoding.Latin1.GetString(exchange.Request.Authority)}");
        for (int i = 0; i < exchange.Request.HeaderCount; i++)
        {
            exchange.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
            text.Append(CultureInfo.InvariantCulture, $"[{Encoding.Latin1.GetString(name)}={Encoding.Latin1.GetString(value)}]");
        }

        text.Append(CultureInfo.InvariantCulture, $"({Encoding.Latin1.GetString(body)})");
        foreach (string name in withTrailers ? (string[])["x-sum", "x-other", "x-1"] : [])
            text.Append(exchange.Request.TryGetTrailer(Encoding.ASCII.GetBytes(name), out ReadOnlySpan<byte> value) ? $"<{name}={Encoding.Latin1.GetString(value)}>" : "");
        exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(text.ToString()));
    }

    // ---- What is wanted ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task Over_HTTP1(int seed) => EachGetsItsOwnAsync(seed, OverHttp1Async, static kind => !kind.IsGivenUp);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task Over_HTTP2(int seed) => EachGetsItsOwnAsync(seed, OverHttp2Async, static _ => true);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public Task Over_HTTP3(int seed) => EachGetsItsOwnAsync(seed, OverHttp3Async, static _ => true);

    /// <param name="seed">Which requests, in which order.</param>
    /// <param name="ask">Asks all of them over one connection, and gives the response of each: null, there is none.</param>
    /// <param name="has">Whether that version has such a request.</param>
    private static async Task EachGetsItsOwnAsync(int seed, Func<Asked[], Random, Task<string?[]>> ask, Func<Asked, bool> has)
    {
        var random = new Random(seed);
        var alone = new Dictionary<Asked, string>();
        foreach (Asked kind in s_kinds.Where(has))
            alone.Add(kind, (await ask([kind], random))[0] ?? "");
        Assert.Contains("Post /tells?b@a", alone[s_kinds[3]], StringComparison.Ordinal); // they do tell something
        Assert.Contains("<x-sum=294><x-other=trailer>", alone[s_kinds[3]], StringComparison.Ordinal);
        Assert.InRange(alone.Values.Distinct().Count(), 12, s_kinds.Length);

        Asked[] kinds = [.. alone.Keys.Where(kind => ask != OverHttp1Async || !EndsConnection(alone[kind]))]; // over HTTP/1.1, what is wrong ends the connection
        for (int round = 0; round < 10; round++)
        {
            Asked[] asked = [.. Enumerable.Range(0, 60).Select(_ => kinds[random.Next(kinds.Length)])];
            string?[] answers = await ask(asked, random);
            for (int i = 0; i < asked.Length; i++)
                Assert.True(alone[asked[i]] == (answers[i] ?? ""), $"{asked[i].Verb} {asked[i].Target}, behind {(i == 0 ? "nothing" : asked[i - 1].Target)}: {answers[i]}, and alone: {alone[asked[i]]}");
        }
    }

    private static bool EndsConnection(string answer) => answer.Contains("connection=close", StringComparison.OrdinalIgnoreCase);

    /// <summary>A response as text, without the time.</summary>
    private static string Tell(string status, IEnumerable<(string Name, string Value)> fields, string body, IEnumerable<(string Name, string Value)> trailers) =>
        $"{status} {string.Join(';', fields.Where(static f => !f.Name.Equals("date", StringComparison.OrdinalIgnoreCase)).Select(static f => $"{f.Name}={f.Value}"))} {body} {string.Join(';', trailers.Select(static f => $"{f.Name}={f.Value}"))}";

    // ---- HTTP/1.1 ------------------------------------------------------------------------------------------------------

    /// <summary>One behind the other, in pieces that have nothing to do with where they begin.</summary>
    private static async Task<string?[]> OverHttp1Async(Asked[] asked, Random random)
    {
        var connection = new EngineConnection(s_router);
        string sent = string.Concat(asked.Select(static one => OfHttp1(one)));
        for (int at = 0; at < sent.Length && !connection.Served.IsCompleted;)
        {
            int length = Math.Min(sent.Length - at, random.Next(1, random.Next(2) == 0 ? 20 : 2_000));
            await connection.SendAsync(sent.Substring(at, length));
            at += length;
        }

        string answer = await connection.EndAsync();
        var answers = new string?[asked.Length];
        for (int i = 0, at = 0; i < asked.Length && at < answer.Length; i++)
            answers[i] = ReadHttp1(answer, ref at, asked[i].Verb == "HEAD");
        return answers;
    }

    private static string OfHttp1(Asked one)
    {
        bool isChunked = one.Pieces.Length > 0 && one.Fields.All(static f => f.Name != "content-length");
        var text = new StringBuilder($"{one.Verb} {one.Target} HTTP/1.1\r\nHost: a\r\n");
        foreach ((string name, string value) in one.Fields)
            text.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
        text.Append(isChunked ? "Transfer-Encoding: chunked\r\n\r\n" : "\r\n");
        foreach (string piece in one.Pieces)
            text.Append(isChunked ? $"{piece.Length:x}\r\n{piece}\r\n" : piece);
        if (isChunked)
            text.Append("0\r\n").AppendJoin("", one.Trailers.Select(static f => $"{f.Name}: {f.Value}\r\n")).Append("\r\n");
        return text.ToString();
    }

    private static string ReadHttp1(string answer, ref int at, bool isHead)
    {
        string Line(ref int from)
        {
            int end = answer.IndexOf("\r\n", from, StringComparison.Ordinal);
            string line = answer[from..end];
            from = end + 2;
            return line;
        }

        List<(string Name, string Value)> Fields(ref int from)
        {
            var fields = new List<(string, string)>();
            for (string line; (line = Line(ref from)).Length > 0;)
                fields.Add((line[..line.IndexOf(':')], line[(line.IndexOf(':') + 2)..]));
            return fields;
        }

        string status = Line(ref at)["HTTP/1.1 ".Length..][..3];
        List<(string Name, string Value)> head = Fields(ref at), trailers = [];
        string? Of(string name) => head.Where(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(static f => f.Value).SingleOrDefault();
        var body = new StringBuilder();
        if (!isHead && Of("transfer-encoding") is not null)
        {
            for (int size; (size = int.Parse(Line(ref at), NumberStyles.HexNumber, CultureInfo.InvariantCulture)) > 0; at += size + 2)
                body.Append(answer, at, size);
            trailers = Fields(ref at);
        }
        else if (!isHead && Of("content-length") is { } length)
        {
            body.Append(answer, at, int.Parse(length, CultureInfo.InvariantCulture));
            at += body.Length;
        }

        return Tell(status, head, body.ToString(), trailers);
    }

    // ---- HTTP/2 and HTTP/3 -----------------------------------------------------------------------------------------------

    /// <summary>A request that is under way: which one, and what is still to be sent of it.</summary>
    private sealed record UnderWay(int Index, int Id, Queue<byte[]> Rest);

    /// <summary>Up to eight at a time, a frame of any of them after a frame of any other.</summary>
    /// <param name="count">How many there are.</param>
    /// <param name="random">What comes next.</param>
    /// <param name="begin">Begins one: those that begin later have higher numbers.</param>
    /// <param name="send">Sends a frame, which is the last of its stream or not.</param>
    private static async Task MixAsync(int count, Random random, Func<int, UnderWay> begin, Func<UnderWay, byte[], bool, Task> send)
    {
        var underWay = new List<UnderWay>();
        for (int begun = 0; begun < count || underWay.Count > 0;)
        {
            bool begins = begun < count && (underWay.Count == 0 || (underWay.Count < 8 && random.Next(3) == 0));
            if (begins)
                underWay.Add(begin(begun++));
            UnderWay one = underWay[begins ? ^1 : random.Next(underWay.Count)]; // a client begins its streams in their order
            if (one.Rest.TryDequeue(out byte[]? frame))
                await send(one, frame, one.Rest.Count == 0);
            if (one.Rest.Count == 0)
                underWay.Remove(one);
        }
    }

    private static async Task<string?[]> OverHttp2Async(Asked[] asked, Random random)
    {
        const byte Zero = 0;
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.WindowUpdate, 0, 0, [0x10, 0, 0, 0])]);
        await MixAsync(asked.Length, random, i => new UnderWay(i, 2 * i + 1, new Queue<byte[]>(Frames(asked[i], 2 * i + 1))), (_, frame, _) => connection.SendAsync(frame));

        var decoder = new HpackDecoder(); // of all the responses, in their order: they share a table
        var heads = new Dictionary<int, List<(string Name, string Value)>>();
        var trailers = new Dictionary<int, List<(string Name, string Value)>>();
        var bodies = new Dictionary<int, StringBuilder>();
        var over = new HashSet<int>();
        int wanted = asked.Count(static one => !one.IsGivenUp);
        for (int i = 0; i < 5_000 && over.Count < wanted; i++)
        {
            foreach ((byte type, byte flags, int stream, byte[] payload) in FrameClient.Read(connection.TakeAnswer()))
            {
                Assert.NotEqual(FrameClient.GoAway, type);
                if (stream == 0)
                    continue;
                if (type == FrameClient.Headers)
                    (heads.ContainsKey(stream) ? trailers : heads).Add(stream, Fields.Of(sink => decoder.Decode(payload, sink)));
                else if (type == FrameClient.Data)
                    (bodies.TryGetValue(stream, out StringBuilder? body) ? body : bodies[stream] = new StringBuilder()).Append(Encoding.Latin1.GetString(payload));
                if (!asked[stream / 2].IsGivenUp && (type == FrameClient.RstStream || (type is FrameClient.Headers or FrameClient.Data && (flags & FrameClient.EndStream) != 0)))
                    over.Add(stream);
                if (type == FrameClient.RstStream)
                    bodies[stream] = new StringBuilder("reset ").AppendJoin(' ', payload);
            }

            if (over.Count < wanted)
                await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        return
        [
            .. asked.Select((one, i) => one.IsGivenUp ? null : Tell(heads.TryGetValue(2 * i + 1, out var head) ? head[0].Value : "none", heads.GetValueOrDefault(2 * i + 1, []).Skip(1),
                bodies.GetValueOrDefault(2 * i + 1)?.ToString() ?? "", trailers.GetValueOrDefault(2 * i + 1, []))),
        ];

        static IEnumerable<byte[]> Frames(Asked one, int id)
        {
            byte ends = one.Pieces.Length == 0 && !one.IsGivenUp ? FrameClient.EndStream : Zero;
            yield return FrameClient.Frame(FrameClient.Headers, (byte)(FrameClient.EndHeaders | ends), id, [.. Head(one, "http").SelectMany(static f => FrameClient.Literal(f.Name, f.Value))]);
            for (int i = 0; i < one.Pieces.Length && !(one.IsGivenUp && i > 0); i++)
                yield return FrameClient.Frame(FrameClient.Data, i == one.Pieces.Length - 1 && one.Trailers.Length == 0 ? FrameClient.EndStream : Zero, id, Encoding.Latin1.GetBytes(one.Pieces[i]));
            if (one.IsGivenUp)
                yield return FrameClient.Frame(FrameClient.RstStream, 0, id, [0, 0, 0, 8]);
            else if (one.Trailers.Length > 0)
                yield return FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders | FrameClient.EndStream, id, [.. one.Trailers.SelectMany(static f => FrameClient.Literal(f.Name, f.Value))]);
        }
    }

    private static async Task<string?[]> OverHttp3Async(Asked[] asked, Random random)
    {
        var connection = new QuicInMemory(s_router);
        var streams = new QuicInMemoryStream[asked.Length];
        await MixAsync(asked.Length, random, i =>
        {
            streams[i] = connection.Open();
            return new UnderWay(i, i, new Queue<byte[]>(Frames(asked[i])));
        }, async (one, frame, isLast) =>
        {
            await streams[one.Index].SendAsync(frame, ends: isLast && !asked[one.Index].IsGivenUp);
            if (isLast && asked[one.Index].IsGivenUp)
                streams[one.Index].Reset();
        });

        var answers = new string?[asked.Length];
        for (int i = 0; i < asked.Length; i++)
        {
            if (asked[i].IsGivenUp)
                continue;
            try
            {
                List<(long Type, byte[] Payload)> frames = await streams[i].AnswerAsync();
                List<(string Name, string Value)>[] blocks = [.. frames.Where(static f => f.Type == Http3Client.Headers).Select(static f => Fields.Of(sink => QpackDecoder.Decode(f.Payload, sink)))];
                answers[i] = Tell(blocks[0][0].Value, blocks[0].Skip(1), Encoding.Latin1.GetString(Http3Client.BodyOf(frames)), blocks.Skip(1).SelectMany(static b => b));
            }
            catch (IOException)
            {
                answers[i] = $"none reset {await streams[i].AnswerCut:x}";
            }
        }

        Assert.False(connection.IsClosed);
        return answers;

        static IEnumerable<byte[]> Frames(Asked one)
        {
            yield return Http3Client.Block([.. Head(one, "https").Select(static f => Http3Client.Literal(f.Name, f.Value))]);
            for (int i = 0; i < one.Pieces.Length && !(one.IsGivenUp && i > 0); i++)
                yield return Http3Client.Frame(Http3Client.Data, Encoding.Latin1.GetBytes(one.Pieces[i]));
            if (one.Trailers.Length > 0 && !one.IsGivenUp)
                yield return Http3Client.Block([.. one.Trailers.Select(static f => Http3Client.Literal(f.Name, f.Value))]);
        }
    }

    private static IEnumerable<(string Name, string Value)> Head(Asked one, string scheme) =>
        [(":method", one.Verb), (":scheme", scheme), (":path", one.Target), (":authority", "a"), .. one.Fields];

    /// <summary>The fields of a block, as text.</summary>
    private sealed class Fields : IFieldSink
    {
        private readonly List<(string Name, string Value)> _all = [];

        public Head Head { get; } = new();

        public static List<(string Name, string Value)> Of(Action<IFieldSink> decode)
        {
            var fields = new Fields();
            decode(fields);
            return fields._all;
        }

        public bool Counts(int length) => true;

        public void Add(FieldKind kind, int name, int nameLength, int value, int valueLength, bool isValueValid) =>
            _all.Add((Encoding.Latin1.GetString(Head.Bytes, name, nameLength), Encoding.Latin1.GetString(Head.Bytes, value, valueLength)));
    }
}
