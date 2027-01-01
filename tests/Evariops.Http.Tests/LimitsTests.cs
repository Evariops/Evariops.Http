using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>What a server may be told of its limits: the same is done of each, whatever the version of HTTP.</summary>
public sealed class LimitsTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(5);

    private static readonly Router s_router = new Router()
        .MapGet("/{*rest}", static x => x.Response.Text($"{x.Request.Target.Length} {(x.Request.TryGetHeader("x"u8, out ReadOnlySpan<byte> value) ? value.Length : 0)}"));

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>What a server answers to a request with this path, and one field that is so long.</summary>
    private static async Task<(int Status, string Body)> AskAsync(int version, HttpServerLimits limits, string path = "/", int field = 0)
    {
        string value = new('a', field);
        if (version == 3)
        {
            byte[][] fields = [.. Http3Client.Request("GET", path), .. field == 0 ? (byte[][])[] : [Http3Client.Literal("x", value)]];
            List<(long Type, byte[] Payload)> frames = await (await new QuicInMemory(s_router, limits: limits).AskAsync(Http3Client.Block(fields))).AnswerAsync();
            return (Http3Client.StatusOf(frames[0].Payload), Encoding.UTF8.GetString(Http3Client.BodyOf(frames)));
        }

        var connection = new EngineConnection(s_router, isHttp2: version == 2, limits);
        if (version == 1)
        {
            await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n{(field == 0 ? "" : $"X: {value}\r\n")}\r\n");
            string answer = await connection.EndAsync();
            return (int.Parse(answer.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
        }

        byte[] block = [0x82, 0x86, .. Long(":path", path), .. Literal(":authority", "a"), .. field == 0 ? [] : Long("x", value)];
        byte[][] pieces = [.. block.Chunk(16_000)];
        await connection.SendAsync([.. Preface, .. pieces.SelectMany((p, i) => Frame(i == 0 ? Headers : (byte)9, (byte)((i == 0 ? EndStream : 0) | (i == pieces.Length - 1 ? EndHeaders : 0)), 1, p))]);
        (byte Type, byte Flags, int Stream, byte[] Payload)[] got = [.. Read(connection.TakeAnswer()).Where(static f => f.Stream == 1)];
        byte[] head = got.First(static f => f.Type == Headers).Payload;
        return (head[0] == 0x88 ? 200 : int.Parse(Encoding.ASCII.GetString(head, 2, 3), System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8.GetString([.. got.Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]));

        static byte[] Long(string name, string value)
        {
            var bytes = new List<byte> { 0, (byte)name.Length };
            bytes.AddRange(Encoding.ASCII.GetBytes(name));
            int left = value.Length;
            if (left < 127)
            {
                bytes.Add((byte)left);
            }
            else
            {
                bytes.Add(127); // RFC 7541, 5.1
                for (left -= 127; left >= 128; left >>= 7)
                    bytes.Add((byte)(left & 0x7F | 0x80));
                bytes.Add((byte)left);
            }

            bytes.AddRange(Encoding.ASCII.GetBytes(value));
            return [.. bytes];
        }
    }

    // ---- What they are ----------------------------------------------------------------------------------------

    /// <summary>Those that have the name of one of Kestrel have its value too.</summary>
    [Fact]
    public void They_are_those_of_Kestrel_unless_told()
    {
        var limits = new HttpServerOptions().Limits;
        Assert.Equal((TimeSpan.FromSeconds(130), 32 * 1024, 8 * 1024, 30_000_000), (limits.KeepAliveTimeout, limits.MaxRequestHeadersTotalSize, limits.MaxRequestLineSize, limits.MaxRequestBodySize));
        Assert.Equal(TimeSpan.FromSeconds(30), new HttpServerOptions().ShutdownTimeout);
    }

    [Fact]
    public void One_that_makes_no_sense_is_refused()
    {
        Assert.All((int[])[0, -1], static v =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new HttpServerLimits { MaxConcurrentConnections = v });
            Assert.Throws<ArgumentOutOfRangeException>(() => new HttpServerLimits { MaxConcurrentConnectionsPerAddress = v });
            Assert.Throws<ArgumentOutOfRangeException>(() => new HttpServerLimits { MaxRequestHeadersTotalSize = v });
            Assert.Throws<ArgumentOutOfRangeException>(() => new HttpServerLimits { MaxRequestLineSize = v });
            Assert.Throws<ArgumentOutOfRangeException>(() => new HttpServerLimits { MaxTotalBufferSize = v });
            Assert.Throws<ArgumentOutOfRangeException>(() => new HttpServerLimits { KeepAliveTimeout = TimeSpan.FromSeconds(v) });
        });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new HttpServerLimits { MaxRequestBodySize = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new HttpServerLimits { MaxRequestLineSize = 65_536 });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new HttpServerLimits { MaxRequestHeadersTotalSize = 1024 * 1024 + 1 });
        Assert.Throws<ArgumentNullException>(static () => new HttpServerOptions { TrustedProxies = null! });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new HttpServerOptions { Backlog = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new HttpServerOptions { ShutdownTimeout = TimeSpan.FromSeconds(-1) });
    }

    // ---- Heads ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_head_may_be_as_large_as_is_told(int version)
    {
        Assert.Equal((200, "1 30000"), await AskAsync(version, new(), field: 30_000));
        Assert.Equal(431, (await AskAsync(version, new(), field: 40_000)).Status);
        Assert.Equal((200, "1 40000"), await AskAsync(version, new() { MaxRequestHeadersTotalSize = 50_000 }, field: 40_000));
        Assert.Equal((200, "1 1000000"), await AskAsync(version, new() { MaxRequestHeadersTotalSize = 1024 * 1024 }, field: 1_000_000));
        Assert.Equal((200, "1 700"), await AskAsync(version, new() { MaxRequestHeadersTotalSize = 1000 }, field: 700));
        Assert.Equal(431, (await AskAsync(version, new() { MaxRequestHeadersTotalSize = 1000 }, field: 1100)).Status);
        Assert.Equal((200, "1 200"), await AskAsync(version, new() { MaxRequestHeadersTotalSize = 500 }, field: 200)); // that are read at once
        Assert.Equal(431, (await AskAsync(version, new() { MaxRequestHeadersTotalSize = 500 }, field: 550)).Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_target_may_be_as_long_as_is_told(int version)
    {
        string path = "/" + new string('a', 8_999), escaped = "/" + string.Concat(Enumerable.Repeat("%61", 3_000));
        Assert.Equal(414, (await AskAsync(version, new(), path)).Status);
        Assert.Equal((200, "9000 0"), await AskAsync(version, new() { MaxRequestLineSize = 9_000 }, path));
        Assert.Equal(414, (await AskAsync(version, new() { MaxRequestLineSize = 8_999 }, path)).Status);
        Assert.Equal((200, "9001 0"), await AskAsync(version, new() { MaxRequestLineSize = 10_000 }, escaped));
        Assert.Equal(414, (await AskAsync(version, new() { MaxRequestLineSize = 100 }, "/" + new string('a', 100))).Status);
        Assert.Equal((200, "30 0"), await AskAsync(version, new() { MaxRequestLineSize = 30 }, "/" + new string('a', 29)));
        Assert.Equal(414, (await AskAsync(version, new() { MaxRequestLineSize = 30 }, "/" + new string('a', 30))).Status);
    }

    /// <summary>Where a parameter is, and how long, is told in 16 bits: the longest path has room there.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_longest_has_its_parameters(int version)
    {
        var limits = new HttpServerLimits { MaxRequestLineSize = 65_535, MaxRequestHeadersTotalSize = 100_000 };
        Router router = new Router().MapGet("/{one}/{two}", static x => x.Response.Text($"{(x.Request.TryGetParameter("one"u8, out ReadOnlySpan<byte> one) ? one.Length : 0)} {(x.Request.TryGetParameter("two"u8, out ReadOnlySpan<byte> two) ? two[^1] : 0)}"));
        string path = "/" + new string('a', 65_531) + "/bc";
        if (version == 1)
        {
            var connection = new EngineConnection(router, limits: limits);
            await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");
            Assert.EndsWith($"65531 {(int)'c'}", await connection.EndAsync());
        }
        else
        {
            Assert.Equal((200, "65535 0"), await AskAsync(version, limits, path));
        }
    }

    /// <summary>A client that asks knows how much it may say (RFC 9113, 6.5.2; RFC 9114, 7.2.4.1).</summary>
    [Fact]
    public async Task Clients_are_told_how_large_a_head_may_be()
    {
        var limits = new HttpServerLimits { MaxRequestHeadersTotalSize = 0x12345 };
        var connection = new EngineConnection(s_router, isHttp2: true, limits);
        await connection.SendAsync(Preface);
        Assert.Equal([0, 6, 0, 1, 0x23, 0x45], Read(connection.TakeAnswer()).First(static f => f.Type == Settings).Payload[12..18]);
        QuicInMemoryStream control = await new QuicInMemory(s_router, limits: limits).Control;
        Assert.Equal([0, 4, 7, 6, 0x80, 1, 0x23, 0x45, 8, 1], await control.TakeAsync());
    }

    // ---- Bodies -----------------------------------------------------------------------------------------------

    private static readonly Router s_bodies = new Router()
        .MapPost("/whole", static async x => { await x.Request.ReadWholeAsync(); x.Response.Number(x.Request.Body.Length); })
        .MapPost("/told", static async x => { await x.Request.ReadWholeAsync(500); x.Response.Number(x.Request.Body.Length); })
        .MapPost("/pieces", static async x =>
        {
            long length = 0;
            while (await x.Request.ReadAsync())
                length += x.Request.Body.Length;
            x.Response.Number(length);
        })
        .MapPost("/more/{most}", static async x =>
        {
            long? before = x.Request.MaxRequestBodySize;
            x.Request.MaxRequestBodySize = x.Request.TryGetParameter("most"u8, out long most) ? most : null;
            long length = 0;
            while (await x.Request.ReadAsync())
                length += x.Request.Body.Length;
            x.Response.Text($"{before} {x.Request.MaxRequestBodySize?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} {length}");
        })
        .MapPost("/caught", static async x =>
        {
            try
            {
                while (await x.Request.ReadAsync())
                {
                }
            }
            catch (RequestException e)
            {
                x.Response.Text($"caught {e.Status}");
            }
        })
        .MapPost("/ignored", static x => x.Response.Text("ignored"u8))
        .MapPost("/json", (Spot[] spots) => spots.Length);

    /// <summary>What a server answers to a body of so many bytes, whose length was told or not, and whether it goes on with the connection.</summary>
    private static async Task<(int Status, string Body)> SendAsync(int version, HttpServerLimits limits, string path, byte[] body, bool isLengthTold)
    {
        if (version == 3)
        {
            byte[][] fields = [.. Http3Client.Request("POST", path), Http3Client.Literal("content-type", "application/json"), .. isLengthTold ? [Http3Client.Literal("content-length", $"{body.Length}")] : (byte[][])[]];
            List<(long Type, byte[] Payload)> frames = await (await new QuicInMemory(s_bodies, limits: limits).AskAsync([Http3Client.Block(fields), .. body.Chunk(700).Select(static p => Http3Client.Frame(Http3Client.Data, p))])).AnswerAsync();
            return (Http3Client.StatusOf(frames[0].Payload), Encoding.UTF8.GetString(Http3Client.BodyOf(frames)));
        }

        var connection = new EngineConnection(s_bodies, isHttp2: version == 2, limits);
        if (version == 1)
        {
            byte[] sent = isLengthTold ? body : [.. body.Chunk(700).SelectMany(static p => (byte[])[.. Encoding.ASCII.GetBytes($"{p.Length:x}\r\n"), .. p, .. "\r\n"u8]), .. "0\r\n\r\n"u8];
            await connection.SendAsync($"POST {path} HTTP/1.1\r\nHost: a\r\nContent-Type: application/json\r\n{(isLengthTold ? $"Content-Length: {body.Length}" : "Transfer-Encoding: chunked")}\r\n\r\n");
            await connection.SendAsync(sent);
            string answer = await connection.EndAsync();
            return (int.Parse(answer.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
        }

        byte[][] pieces = [.. body.Chunk(700)];
        await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, [0x83, 0x86, .. Literal(":path", path), .. Literal(":authority", "a"), .. Literal("content-type", "application/json"), .. isLengthTold ? Literal("content-length", $"{body.Length}") : []]),
            .. pieces.SelectMany((p, i) => Frame(Data, i == pieces.Length - 1 ? EndStream : (byte)0, 1, p))]);
        (byte Type, byte Flags, int Stream, byte[] Payload)[] got = [.. Read(connection.TakeAnswer()).Where(static f => f.Stream == 1)];
        byte[] head = got.First(static f => f.Type == Headers).Payload;
        return (head[0] == 0x88 ? 200 : int.Parse(Encoding.ASCII.GetString(head, 2, 3), System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8.GetString([.. got.Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]));
    }

    public static readonly MatrixTheoryData<int, bool> Bodies = new([1, 2, 3], [true, false]);

    /// <summary>The same bound for every way to read one, as Kestrel has it.</summary>
    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task A_body_may_have_as_many_bytes_as_is_told(int version, bool isLengthTold)
    {
        var limits = new HttpServerLimits { MaxRequestBodySize = 2000 };
        const string Refused = """{"title":"Content Too Large","status":413,"detail":"The body may have 2000 bytes at the most."}""";
        byte[] fits = new byte[2000], isTooLong = new byte[2001];
        foreach (string path in (string[])["/whole", "/pieces"])
        {
            Assert.Equal((path, (200, "2000")), (path, await SendAsync(version, limits, path, fits, isLengthTold)));
            Assert.Equal((path, (413, Refused)), (path, await SendAsync(version, limits, path, isTooLong, isLengthTold)));
            Assert.Equal((path, (200, "2001")), (path, await SendAsync(version, new() { MaxRequestBodySize = null }, path, isTooLong, isLengthTold)));
        }

        Assert.Equal((200, "caught 413"), await SendAsync(version, limits, "/caught", isTooLong, isLengthTold));
        Assert.Equal((200, "ignored"), await SendAsync(version, limits, "/ignored", isTooLong, isLengthTold)); // who does not read it does not mind
        Assert.Equal((200, "500"), await SendAsync(version, new() { MaxRequestBodySize = 10 }, "/told", new byte[500], isLengthTold)); // its handler knows better
        Assert.Equal(413, (await SendAsync(version, limits, "/told", new byte[501], isLengthTold)).Status);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task A_handler_may_say_otherwise_for_its_request(int version, bool isLengthTold)
    {
        var limits = new HttpServerLimits { MaxRequestBodySize = 1000 };
        Assert.Equal((200, "1000 3000 3000"), await SendAsync(version, limits, "/more/3000", new byte[3000], isLengthTold));
        Assert.Equal(413, (await SendAsync(version, limits, "/more/2999", new byte[3000], isLengthTold)).Status);
        Assert.Equal((200, "1000 none 3000"), await SendAsync(version, limits, "/more/any", new byte[3000], isLengthTold));
        Assert.Equal(413, (await SendAsync(version, limits, "/more/0", new byte[1], isLengthTold)).Status);
    }

    /// <summary>A lambda that takes what is in the body has no other way to say how much that may be.</summary>
    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task JSON_has_the_same_bound(int version, bool isLengthTold)
    {
        byte[] body = Encoding.ASCII.GetBytes("[" + string.Join(',', Enumerable.Repeat("""{"X":1,"Y":2}""", 100)) + "]");
        Assert.Equal((200, "100"), await SendAsync(version, new() { MaxRequestBodySize = body.Length }, "/json", body, isLengthTold));
        Assert.Equal(413, (await SendAsync(version, new() { MaxRequestBodySize = body.Length - 1 }, "/json", body, isLengthTold)).Status);
    }

    /// <summary>What is said for a request is not said for the next.</summary>
    [Fact]
    public async Task Each_request_begins_with_that_of_the_server()
    {
        var connection = new EngineConnection(s_bodies, limits: new() { MaxRequestBodySize = 5 });
        const string Rest = " HTTP/1.1\r\nHost: a\r\nContent-Length: 6\r\n\r\nabcdef";
        await connection.SendAsync("POST /more/6" + Rest + "POST /ignored" + Rest + "POST /more/6" + Rest + "POST /pieces" + Rest);
        string answer = await connection.EndAsync();
        Assert.Equal(["200", "200", "200", "413"], System.Text.RegularExpressions.Regex.Matches(answer, "HTTP/1.1 (\\d+)").Select(static m => m.Groups[1].Value));
    }

    // ---- Silence ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, 10, 10)]
    [InlineData(2, 10, 10)]
    [InlineData(3, 10, 10)]
    [InlineData(1, 0.2, 1)] // a second is the least that is counted
    [InlineData(1, 300, 300)]
    [InlineData(2, 300, 300)]
    [InlineData(3, 300, 300)]
    public async Task A_connection_may_be_there_without_a_request_for_so_long(int version, double told, int seconds)
    {
        var limits = new HttpServerLimits { KeepAliveTimeout = TimeSpan.FromSeconds(told) };
        (Action<int> wait, Task served) = await BeginAsync(version, limits);
        wait(seconds);
        await Task.Delay(20, Cancelled);
        Assert.False(served.IsCompleted);
        wait(3);
        for (int i = 0; version == 3 && i < seconds + 20 && !served.IsCompleted; i++) // for its client to leave, once it is told to. What is left of the request before may take a moment too: the time begins again then
        {
            wait(1);
            if (i % 10 == 0)
                await Task.Delay(5, Cancelled);
        }

        await served.WaitAsync(s_guard, Cancelled);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Or_for_ever(int version)
    {
        (Action<int> wait, Task served) = await BeginAsync(version, new HttpServerLimits { KeepAliveTimeout = Timeout.InfiniteTimeSpan });
        wait(100_000);
        await Task.Delay(20, Cancelled);
        Assert.False(served.IsCompleted);
    }

    /// <summary>QUIC has a patience of its own, that is not to end a connection before HTTP/3 does.</summary>
    [Theory]
    [InlineData(130, 135_000)]
    [InlineData(300, 305_000)]
    [InlineData(10, 135_000)] // a client may wait for a handler, and say nothing meanwhile
    [InlineData(-0.001, int.MaxValue)]
    public void QUIC_waits_for_longer(double told, int milliseconds) =>
        Assert.Equal(milliseconds, Evariops.Http.Quic.QuicEndpoint.LimitsOf(new() { KeepAliveTimeout = TimeSpan.FromSeconds(told) }).IdleTimeout);

    /// <summary>A connection that has had a request already, and its response.</summary>
    private static async Task<(Action<int> Wait, Task Served)> BeginAsync(int version, HttpServerLimits limits)
    {
        if (version == 3)
        {
            var quic = new QuicInMemory(s_router, limits: limits);
            QuicInMemoryStream stream = await quic.AskAsync(Http3Client.Get());
            await stream.AnswerAsync();
            await stream.Over;
            return (quic.Wait, quic.Served);
        }

        var connection = new EngineConnection(s_router, isHttp2: version == 2, limits);
        await connection.SendAsync(version == 2 ? [.. Preface, .. Get(1, "/")] : "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray());
        connection.TakeAnswer();
        return (connection.Wait, connection.Served);
    }
}
