using System.Buffers;
using System.Net;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Files;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Resilience;

/// <summary>
/// What many clients make the server hold together: each stays below the bound of a connection, and there is one for all of them (<see cref="HeldBytes"/>), that is made small here. Past it they
/// are refused, those that ask for little are served all the same, and once they have left nothing is counted any more. The tests of this class run alone.
/// </summary>
[Collection(nameof(Alone))]
public sealed class SharedMemory : IDisposable
{
    private const int Megabyte = 1024 * 1024, Clients = 200, Most = 32 * Megabyte;

    /// <summary>What each may hold uncounted, and what is made for it.</summary>
    private const int Each = 80 * 1024;

    private readonly long _most = HeldBytes.Most;
    private readonly long _before = HeldBytes.Now; // of tests that left their connections as they were

    public SharedMemory() => HeldBytes.Most = _before + Most;

    public void Dispose() => HeldBytes.Most = _most;

    private long Held => HeldBytes.Now - _before;

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/large", static exchange =>
        {
            byte[] large = Arrays.Shared.Rent(Megabyte);
            exchange.Response.Send("application/octet-stream"u8, large.AsSpan(0, Megabyte));
            Arrays.Shared.Return(large);
            return default;
        })
        .Map(Verb.Get, "/smaller", static exchange =>
        {
            exchange.Response.Send("application/octet-stream"u8, new byte[100_000]);
            return default;
        })
        .Map(Verb.Get, "/large-piece", static async exchange =>
        {
            exchange.Response.Start("application/octet-stream"u8, Megabyte);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[Megabyte]));
        })
        .Map(Verb.Post, "/whole", static async exchange => { await exchange.Request.ReadWholeAsync(2 * Megabyte); exchange.Response.Number(exchange.Request.Body.Length); })
        .Map(Verb.Post, "/pieces", static async exchange =>
        {
            long length = 0;
            while (await exchange.Request.ReadAsync())
                length += exchange.Request.Body.Length;
            exchange.Response.Number(length);
        })
        .Map(Verb.Post, "/unread", static _ => new ValueTask(new TaskCompletionSource().Task))
        .Map(Verb.Get, "/waits", static _ => new ValueTask(new TaskCompletionSource().Task))
        .Map(Verb.Get, "/ws", static async exchange =>
        {
            using WebSocketLink socket = exchange.AcceptWebSocket(new() { DangerousEnableCompression = true });
            do
            {
                while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                    socket.Write(kind, message);
            }
            while (await socket.WaitAsync());
        });

    private const string Upgrade = "GET /ws HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n";

    /// <summary>What so many clients that do the same make the server hold, and what it answers to each. Then they leave.</summary>
    private async Task<List<(EngineConnection Connection, byte[] Answer)>> CrowdAsync(bool isHttp2, Func<EngineConnection, Task> act)
    {
        long before = GC.GetTotalMemory(forceFullCollection: true);
        var all = new List<(EngineConnection Connection, byte[] Answer)>();
        for (int i = 0; i < Clients; i++)
        {
            var connection = new EngineConnection(s_router, isHttp2);
            await act(connection);
            byte[] answer = [];
            if (connection.Aborted is not null || connection.Served.IsCompleted)
            {
                answer = connection.TakeAnswer();
                connection.Forget();
            }

            all.Add((connection, answer));
        }

        long held = GC.GetTotalMemory(forceFullCollection: true) - before;
        Assert.True(held < 3 * Most + Clients * Each, $"{held:N0} bytes"); // what grows does so by doubling, in arrays of the pool
        Assert.InRange(Held, 1, Most);
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].Connection.Served.IsCompleted)
                continue;
            all[i] = (all[i].Connection, all[i].Connection.TakeAnswer());
            all[i].Connection.Forget();
        }

        foreach ((EngineConnection connection, _) in all)
            await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, Held);
        return all;
    }

    // ---- What does not come whole ------------------------------------------------------------------------------------

    /// <summary>Messages of nearly a megabyte that all but come: compressed, each could have been a gigabyte.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Messages_that_are_not_whole(bool isCut)
    {
        byte[] piece = new byte[1_000_000];
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: false, async connection =>
        {
            await connection.SendAsync(Upgrade + "Sec-WebSocket-Extensions: permessage-deflate\r\n\r\n");
            connection.TakeAnswer();
            await connection.SendWholeAsync(isCut ? [0xC2, 0xFF, 0, 0, 0, 0, 0, 0x0F, 0xFF, 0xFF, 0, 0, 0, 0] : [0x02, 0xFF, 0, 0, 0, 0, 0, 0x0F, 0x42, 0x40, 0, 0, 0, 0]);
            _ = connection.SendWholeAsync(piece); // over once somebody reads it: a server that refuses it does not
        });
        int refused = all.Count(static one => one.Answer.AsSpan().EndsWith(new byte[] { 0x88, 2, 0x03, 0xF5 })); // 1013: later
        Assert.InRange(refused, Clients - Most / 1_000_000, Clients - 10);
    }

    [Theory]
    [InlineData("Content-Length: 1000001\r\n\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\nF4241\r\n")]
    public async Task Bodies_that_are_not_whole(string how)
    {
        byte[] piece = new byte[1_000_000];
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: false, async connection =>
        {
            await connection.SendAsync("POST /whole HTTP/1.1\r\nHost: a\r\n" + how);
            _ = connection.SendWholeAsync(piece); // over once somebody reads it: a server that refuses it does not
        });
        int refused = all.Count(static one => Encoding.Latin1.GetString(one.Answer).StartsWith("HTTP/1.1 503 ", StringComparison.Ordinal));
        Assert.InRange(refused, Clients - Most / 1_000_000 - 1, Clients - 10);
    }

    [Theory]
    [InlineData("/whole")]
    [InlineData("/unread")]
    public async Task Bodies_that_are_not_whole_over_HTTP2(string path)
    {
        byte[] piece = new byte[16_384];
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: true, async connection =>
        {
            await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, [0x83, 0x86, .. Literal(":path", path), .. Literal(":authority", "a")])]);
            for (int i = 0; i < 40; i++)
                await connection.SendAsync(Frame(Data, 0, 1, piece));
        });
        int refused = all.Count(static one => Read(one.Answer).Exists(static f => f is { Type: RstStream, Stream: 1, Payload: [0, 0, 0, 11] }));
        Assert.InRange(refused, Clients - Most / (40 * 16_384) - 1, Clients - 10);
    }

    // ---- What is not taken ---------------------------------------------------------------------------------------------

    /// <summary>Those for which there is no room are not made: a connection that is cut holds what was written to it until its transport has done with it.</summary>
    [Fact]
    public async Task Responses_that_nobody_reads()
    {
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: false, static connection => connection.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\n"));
        Assert.All(all, static one => Assert.Null(one.Connection.Aborted));
        int refused = all.Count(static one => Encoding.Latin1.GetString(one.Answer) is var answer && answer.StartsWith("HTTP/1.1 503 ", StringComparison.Ordinal) && answer.Contains("\r\nConnection: close\r\n", StringComparison.Ordinal));
        Assert.InRange(refused, Clients - Most / Megabyte, Clients - 10);
    }

    /// <summary>One that has begun cannot be told so any more: it is cut, before its next piece is taken.</summary>
    [Fact]
    public async Task Responses_in_large_pieces_that_nobody_reads()
    {
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: false, static connection => connection.SendAsync("GET /large-piece HTTP/1.1\r\nHost: a\r\n\r\n"));
        int cut = all.Count(static one => one.Connection.Aborted is not null);
        Assert.InRange(cut, Clients - Most / Megabyte, Clients - 10);
        Assert.All(all, static one => Assert.True(one.Connection.Aborted is null or CutReasons.NoMemory, one.Connection.Aborted));
        Assert.All(all.Where(static one => one.Connection.Aborted is not null), static one => Assert.True(one.Answer.Length < 1024, $"{one.Answer.Length:N0} bytes"));
    }

    /// <summary>Who takes its responses leaves nothing counted, however large they are.</summary>
    [Fact]
    public async Task Responses_that_are_read()
    {
        var connection = new EngineConnection(s_router);
        for (int i = 0; i < 2 * Most / Megabyte; i++)
        {
            Task sent = connection.SendAsync("GET /large HTTP/1.1\r\nHost: a\r\n\r\n");
            byte[] answer = connection.TakeAnswer();
            Assert.StartsWith("HTTP/1.1 200 ", Encoding.Latin1.GetString(answer, 0, 20), StringComparison.Ordinal);
            await sent;
            Assert.Equal(0, Held);
        }

        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>The kernel holds something too, on both sides, of a connection that goes nowhere: it is counted for as long as that lasts, with the response.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_kernel_holds_for_a_client_that_does_not_read(bool isHttp2)
    {
        const int Length = 100_000, OfKernel = 128 * 1024;
        var connection = new EngineConnection(s_router, isHttp2);
        await connection.SendAsync(Asks("/smaller", isHttp2));
        Assert.InRange(Held, Length + OfKernel, 2 * (Length + OfKernel));
        while (connection.TakeAnswer().Length > 0)
        {
        }

        Assert.Equal(0, Held);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static byte[] Asks(string path, bool isHttp2) => isHttp2
        ? [.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 16, 0, 0]), .. Frame(WindowUpdate, 0, 0, [0, 16, 0, 0]), .. Get(1, path)]
        : Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");

    /// <summary>What the server has made leaves from the memory that it was made in: it is there, and counts, until the kernel has read it. Once there is no room for that, it is refused.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_was_made_counts_until_it_has_left(bool isHttp2)
    {
        const int Length = 200_000;
        var router = new Router().MapGet("/made", static x => x.Response.Text(new string('a', Length)));
        foreach (bool hasRoom in (bool[])[true, false])
        {
            var taker = new SlowTaker();
            var connection = new EngineConnection(router, isHttp2, output: taker);
            HeldBytes.Most = HeldBytes.Now + (hasRoom ? Most : Length);
            await connection.SendAsync(Asks("/made", isHttp2));
            if (isHttp2)
                taker.Take(); // the settings of the server, that the response waits behind
            if (hasRoom)
                Assert.InRange(Held, Length, 2 * (Length + HeldShare.OfKernel));
            byte[] all = taker.TakeAll();
            Assert.Equal(hasRoom, all.Length > Length);
            Assert.Equal(0, Held);
            await connection.LeaveAsync();
            await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Null(connection.Aborted);
        }
    }

    /// <summary>
    /// What is lent to the kernel waits for its turn, though the client reads: when that is little, nothing is counted for it. A thousand connections that are answered at once would be a thousand slow clients otherwise, and the
    /// last of them cut. Once it has waited for a second, it is the client that is waited for, and what the kernel holds for it counts.
    /// </summary>
    [Theory]
    [InlineData(20_000, false, false)]
    [InlineData(20_000, true, false)]
    [InlineData(200_000, false, true)]
    [InlineData(200_000, true, true)]
    public async Task What_waits_for_its_turn_is_not_that_of_a_slow_client(int length, bool isHttp2, bool counts)
    {
        byte[] body = new byte[length];
        var taker = new SlowTaker();
        var connection = new EngineConnection(new Router().MapGet("/", x => x.Response.SendStatic("text/plain"u8, body)), isHttp2, output: taker);
        await connection.SendAsync(Asks("/", isHttp2));
        if (isHttp2)
            taker.Take();
        Assert.True(taker.IsHeld);
        Assert.InRange(Held, counts ? HeldShare.OfKernel : 0, counts ? 2 * HeldShare.OfKernel : 0);
        connection.Wait(3);
        Assert.InRange(Held, HeldShare.OfKernel, 2 * HeldShare.OfKernel);
        taker.TakeAll();
        Assert.Equal(0, Held);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>When there is no room for that either, it is cut: so many clients that take nothing of short responses are as many as those of long ones.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_takes_nothing_of_a_short_response_is_cut_when_there_is_no_memory(bool isHttp2)
    {
        byte[] body = new byte[20_000];
        var taker = new SlowTaker();
        var connection = new EngineConnection(new Router().MapGet("/", x => x.Response.SendStatic("text/plain"u8, body)), isHttp2, output: taker);
        await connection.SendAsync(Asks("/", isHttp2));
        if (isHttp2)
            taker.Take();
        HeldBytes.Most = HeldBytes.Now + HeldShare.OfKernel - 1;
        connection.Wait(1);
        Assert.Null(connection.Aborted);
        connection.Wait(2);
        Assert.NotNull(connection.Aborted);
        taker.TakeAll();
        Assert.Equal(0, Held);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>A stream that is given up while its handler runs costs something until that is done, once, and nothing after that: whether its body was waited for before or not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_stream_costs_that_is_given_up_while_it_is_served(bool hasBody)
    {
        const int Requests = 60;
        TaskCompletionSource goesOn = new();
        int done = 0;
        var router = new Router().MapPost("/", async x =>
        {
            x.Response.Start("text/plain"u8, -1);
            long most = HeldBytes.Most;
            HeldBytes.Most = 1;
            try
            {
                await x.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[100_000]));
            }
            catch (IOException)
            {
                // There is no room for it: the stream is given up
            }
            finally
            {
                HeldBytes.Most = most;
            }

            await goesOn.Task;
            Interlocked.Increment(ref done);
        });
        var connection = new EngineConnection(router, isHttp2: true);
        await connection.SendAsync(Preface);
        for (int id = 1; id < 2 * Requests; id += 2)
        {
            await connection.SendAsync([.. Frame(Headers, (byte)(EndHeaders | (hasBody ? 0 : EndStream)), id, [0x83, 0x86, 0x84, .. Literal(":authority", "a")]), .. hasBody ? Frame(Data, EndStream, id, [1]) : []]);
            connection.TakeAnswer();
        }

        Assert.InRange(Held, Requests * 2 * 1024, Requests * 8 * 1024);
        goesOn.SetResult();
        for (int i = 0; i < 1000 && (Volatile.Read(ref done) < Requests || Held > 0); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal((Requests, 0), (done, Held));
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>The window of the client is closed: it is told that its response cannot wait for it.</summary>
    [Fact]
    public async Task Responses_that_nobody_reads_over_HTTP2()
    {
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: true, static async connection =>
        {
            await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0])]);
            for (int i = 0; i < 4; i++)
                await connection.SendAsync(Get(2 * i + 1, "/large"));
        });
        int refused = all.Sum(static one => Read(one.Answer).Count(static f => f is { Type: Headers, Flags: EndHeaders | EndStream }));
        Assert.True(refused > 2 * Clients, $"{refused}");
    }

    /// <summary>Requests that run cost something by themselves, each with its head: past the bound others are refused, and may be asked again.</summary>
    [Fact]
    public async Task Requests_that_wait()
    {
        List<(EngineConnection Connection, byte[] Answer)> all = await CrowdAsync(isHttp2: true, static async connection =>
        {
            await connection.SendAsync(Preface);
            for (int i = 0; i < 250; i++)
                await connection.SendAsync(Get(2 * i + 1, "/waits"));
        });
        int refused = all.Sum(static one => Read(one.Answer).Count(static f => f is { Type: RstStream, Payload: [0, 0, 0, 7] }));
        Assert.True(refused > 100 * Clients, $"{refused}");
    }

    /// <summary>Once there is little room left, a client that takes nothing has five seconds in the place of a minute, even when it does something else meanwhile.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_takes_nothing_has_less_time_when_memory_is_short(bool isShort)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0]), .. Get(1, "/large"), .. Frame(Headers, EndHeaders, 3, [0x83, 0x86, .. Literal(":path", "/unread"), .. Literal(":authority", "a")])]);
        connection.TakeAnswer();
        long taken = isShort ? Most - Held - Megabyte : 0;
        Assert.True(HeldBytes.TryTake(taken));
        try
        {
            for (int i = 0; i < 6; i++)
            {
                Assert.DoesNotContain(Read(connection.TakeAnswer()), static f => f.Type == RstStream);
                await connection.SendAsync(Frame(Data, 0, 3, [1]));
                connection.Wait(1);
            }

            Assert.Equal(isShort, Read(connection.TakeAnswer()).Exists(static f => f is { Type: RstStream, Stream: 1 }));
            Assert.Null(connection.Aborted);
        }
        finally
        {
            HeldBytes.Give(taken);
            connection.Forget();
        }

        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>A conversation that is silent holds nothing: it has all of its time.</summary>
    [Fact]
    public async Task A_client_that_only_says_nothing_has_its_time_when_memory_is_short()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, [0x83, 0x86, .. Literal(":path", "/pieces"), .. Literal(":authority", "a")])]);
        connection.TakeAnswer();
        long taken = Most - Held - Megabyte;
        Assert.True(HeldBytes.TryTake(taken));
        connection.Wait(50);
        HeldBytes.Give(taken);
        Assert.Null(connection.Aborted);
        await connection.SendAsync(Frame(Data, EndStream, 1, [1, 2, 3]));
        Assert.Equal("3"u8.ToArray(), Assert.Single(Read(connection.TakeAnswer()), static f => f is { Type: Data, Stream: 1 }).Payload);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>Those that hold nothing do not feel it.</summary>
    [Fact]
    public async Task Whoever_asks_for_little_is_served_meanwhile()
    {
        await CrowdAsync(isHttp2: true, static async connection =>
        {
            await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0])]);
            await connection.SendAsync([.. Get(1, "/large"), .. Get(3, "/large")]);
            Assert.EndsWith("root", await EngineConnection.AnswerAsync(s_router, "GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"));
        });
    }

    // ---- Over HTTP/3 ---------------------------------------------------------------------------------------------------

    /// <summary>The same on streams of QUIC, whose clients take a few bytes of their responses, or do not end their bodies.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requests_of_HTTP3_that_are_left_so(bool isBody)
    {
        byte[] body = [.. Http3Client.Block(Http3Client.Request("POST", "/whole")), .. Enumerable.Repeat(Http3Client.Frame(Http3Client.Data, new byte[100_000]), 8).SelectMany(static f => f)];
        var all = new List<(QuicInMemory Connection, QuicInMemoryStream Stream)>();
        for (int i = 0; i < Clients; i++)
        {
            var connection = new QuicInMemory(s_router);
            QuicInMemoryStream stream = connection.Open(window: 1000);
            all.Add((connection, stream));
            _ = stream.SendAsync(isBody ? body : Http3Client.Get("/large"));
        }

        for (int i = 0; i < 500 && Held < Most - Megabyte; i++) // the server goes on elsewhere than in what sends
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.InRange(Held, Most / 2, Most);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.InRange(Held, Most / 2, Most);
        int refused = 0;
        foreach ((_, QuicInMemoryStream stream) in all)
        {
            byte[] answer = await stream.TakeAsync().WaitAsync(TimeSpan.FromMilliseconds(refused < 20 ? 50 : 1), TestContext.Current.CancellationToken).ContinueWith(static t => t.IsCompletedSuccessfully ? t.Result : [], TaskScheduler.Default);
            if (answer.Length > 0 && Http3Client.StatusOf(Http3Client.Read(answer, isAll: false)[0].Payload) == 503)
                refused++;
        }

        Assert.InRange(refused, 20, Clients);
        foreach ((QuicInMemory connection, _) in all)
            connection.Leave();
        foreach ((QuicInMemory connection, _) in all)
            await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        for (int i = 0; i < 500 && Held > 0; i++) // each stream ends by itself
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(0, Held);
    }

    // ---- What a little makes much of -------------------------------------------------------------------------------------

    /// <summary>Messages in one go, of a few KB each and a megabyte once out of their compression, that a handler sends back: the answers leave as they are answered, and do not wait for the last message.</summary>
    [Fact]
    public async Task Messages_that_a_client_sends_together()
    {
        const int Messages = 100;
        byte[] message = new byte[1_000_000];
        for (int i = 0; i < message.Length; i++)
            message[i] = (byte)((i % 1000) * 7919 >> 5); // the same again and again, further apart than the window of the server
        byte[] frame = Compressed(message);
        Assert.True(frame.Length < 64 * 1024, $"{frame.Length}");
        var connection = new EngineConnection(s_router);
        await connection.SendAsync(Upgrade + "Sec-WebSocket-Extensions: permessage-deflate; server_max_window_bits=9\r\n\r\n");
        connection.TakeAnswer();
        byte[] all = [.. Enumerable.Repeat(frame, Messages).SelectMany(static f => f)];
        long before = GC.GetTotalMemory(forceFullCollection: true);
        _ = connection.SendWholeAsync(all); // over once their answers are read
        long held = GC.GetTotalMemory(forceFullCollection: true) - before;
        Assert.True(held < 6 * Megabyte, $"{held:N0} bytes");
        long got = 0;
        while (connection.TakeAnswer() is { Length: > 0 } answer)
            got += answer.Length;
        Assert.True(got > Messages * 200_000L && got % Messages == 0, $"{got:N0} bytes"); // every one of them, compressed again as well as so small a window lets it be
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, Held);
    }

    private static byte[] Compressed(byte[] message)
    {
        var into = new PooledBuffer();
        Assert.True(MessageDeflate.TryCompress(message, 15, into));
        byte[] length = BitConverter.GetBytes((long)into.Length);
        Array.Reverse(length);
        return [0xC2, 0xFF, .. length, 0, 0, 0, 0, .. into.Written];
    }

    /// <summary>What a ring reads of a disk comes into memory that is counted: many files that nobody has asked for lately, asked for at once, are refused once there is no more. Nothing is counted afterwards.</summary>
    [Theory]
    [InlineData("small")]
    [InlineData("large")]
    public async Task Files_that_disks_have_to_bring(string file)
    {
        Assert.SkipUnless(Here.HasRings, "io_uring is not available here.");
        DirectoryInfo directory = Directory.CreateDirectory(Path.Combine("/dev/shm", $"evariops-{Guid.NewGuid():n}")); // its file system does not say what it has in memory: a ring has to ask
        try
        {
            string path = Path.Combine(directory.FullName, file);
            await File.WriteAllBytesAsync(path, new byte[file == "small" ? 100_000 : 3 * Megabyte], TestContext.Current.CancellationToken);
            await using HttpServer server = HttpServer.CreateBuilder().ListenHttp2("http://127.0.0.1:0").Configure(static o => o.Transport = HttpTransport.Rings).Build().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(directory.FullName));
            server.Start();
            using var client = new HttpClient();
            HeldBytes.Most = HeldBytes.Now + 50_000; // less than a piece
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await StatusAsync());
            HeldBytes.Most = _before + Most;
            for (int i = 0; i < 20; i++)
                Assert.Equal(HttpStatusCode.OK, await StatusAsync());
            Assert.InRange(Held, 0, 0);

            async Task<HttpStatusCode> StatusAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Addresses[0].Port}/files/{file}") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                return response.StatusCode;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>What nobody uses is not kept for ever: the collector has it, when it has gone through everything.</summary>
    [Fact]
    public void What_is_not_used_is_given_up()
    {
        int made = 0;
        var spare = new Spare<object>(() =>
        {
            made++;
            return new object();
        }, most: 2);
        spare.Give(new object());
        spare.Give(spare.Take());
        Assert.Equal(0, made);
        Unused.Give();
        spare.Take();
        Assert.Equal(1, made);
    }
}
