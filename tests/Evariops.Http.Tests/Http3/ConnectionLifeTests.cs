using System.Buffers;
using System.Text;
using Evariops.Http.Hosting;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Http3;

/// <summary>How a connection of HTTP/3 ends, and what a client that is slow, or leaves, costs it.</summary>
public sealed class ConnectionLifeTests
{
    private const int None = 0x100, InternalError = 0x102, ExcessiveLoad = 0x107, Rejected = 0x10B, Cancelled = 0x10C;

    private readonly TaskCompletionSource _began = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly QuicInMemory _connection;
    private int _served;

    public ConnectionLifeTests() => _connection = new QuicInMemory(new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/waits", async exchange =>
        {
            await _goesOn.Task;
            exchange.Response.Send("text/plain"u8, "at last"u8);
        })
        .Map(Verb.Get, "/large", exchange =>
        {
            Interlocked.Increment(ref _served);
            exchange.Response.Send("text/plain"u8, new byte[400_000]);
            return default;
        })
        .Map(Verb.Get, "/endless", async exchange =>
        {
            try
            {
                exchange.Response.Start("text/plain"u8, -1);
                while (true)
                    await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[10_000]));
            }
            catch (Exception e)
            {
                _failed.TrySetResult(e);
                throw;
            }
        })
        .Map(Verb.Post, "/", async exchange =>
        {
            try
            {
                await exchange.Request.ReadWholeAsync(1_000_000);
                exchange.Response.Number(exchange.Request.Body.Length);
            }
            catch (Exception e)
            {
                _failed.TrySetResult(e);
                throw;
            }
        })
        .Map(Verb.Post, "/stream", static async exchange =>
        {
            long length = 0;
            while (await exchange.Request.ReadAsync())
                length += exchange.Request.Body.Length;
            exchange.Response.Number(length);
        })
        .Map(Verb.Get, "/ws", async exchange =>
        {
            if (exchange.Request.Query.SequenceEqual("later"u8))
            {
                _began.SetResult();
                await _goesOn.Task;
            }

            using WebSocketLink socket = exchange.AcceptWebSocket();
            do
            {
                while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                    socket.Write(kind, message);
            }
            while (await socket.WaitAsync());
        }));

    /// <summary>Seconds pass until that is so: what the engine does meanwhile runs elsewhere.</summary>
    private async Task WaitUntilAsync(Func<bool> isSo, int seconds = 1)
    {
        for (int i = 0; i < 300 && !isSo(); i++)
        {
            _connection.Wait(seconds);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(isSo());
    }

    private static async Task<string> TextOf(QuicInMemoryStream stream) => Encoding.ASCII.GetString(BodyOf(await stream.AnswerAsync()));

    // ---- Its end ----------------------------------------------------------------------------------------------

    /// <summary>What serves the connection may go on by another thread than the one that is to, as its first requests may: it comes back before it serves the next one, or it would stay there for as long as there are more.</summary>
    [Fact]
    public async Task What_serves_comes_back_to_where_it_is_to_be()
    {
        QuicInMemory? connection = null;
        var router = new Router().Map(Verb.Get, "/", exchange =>
        {
            exchange.Response.Send("text/plain"u8, connection!.IsElsewhere ? "elsewhere"u8 : "here"u8);
            return default;
        });
        connection = new QuicInMemory(router);
        for (int i = 0; i < 6; i++)
        {
            connection.IsElsewhere = i % 3 == 0;
            QuicInMemoryStream stream = await connection.AskAsync(Get());
            Assert.Equal("here"u8.ToArray(), (await stream.AnswerAsync()).Single(static f => f.Type == Data).Payload);
            Assert.Equal(i / 3 + 1, connection.ComesBack);
        }
    }

    /// <summary>5.2: the client is told from where on its requests are not served, those are refused, and the others are answered.</summary>
    [Fact]
    public async Task Requests_that_run_are_answered_when_the_server_stops()
    {
        QuicInMemoryStream runs = await _connection.AskAsync(Get("/waits"));
        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
        QuicInMemoryStream control = await _connection.Control;
        Assert.Equal([0, 4, 7, 6, 0x80, 0, 0x80, 0, 8, 1], await control.TakeAsync());
        _connection.Stop();
        _connection.Wait(1);
        Assert.Equal(Frame(GoAway, Number(8)), await control.TakeAsync());

        QuicInMemoryStream late = await _connection.AskAsync(Get());
        Assert.Equal((Rejected, Rejected), (await late.ReadRefused, await late.AnswerCut));
        Assert.False(_connection.IsClosed);
        _goesOn.SetResult();
        Assert.Equal("at last", await TextOf(runs));

        // It is the client's to close: the end of its response would be lost otherwise. One that does not is not waited for long
        _connection.Wait(3);
        Assert.False(_connection.IsClosed);
        await WaitUntilAsync(() => _connection.IsClosed);
        Assert.Equal(None, await _connection.Closed);
        await _connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_connection_that_asks_nothing_ends_after_130_seconds()
    {
        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
        QuicInMemoryStream control = await _connection.Control;
        await control.TakeAsync();
        Task<byte[]> told = control.TakeAsync();
        int seconds = 0;
        for (; seconds < 1000 && !told.IsCompleted; seconds++)
        {
            _connection.Wait(1);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.InRange(seconds, 130, 999);
        Assert.Equal(Frame(GoAway, Number(4)), await told);
        await WaitUntilAsync(() => _connection.IsClosed);
        Assert.Equal(None, await _connection.Closed);
    }

    [Fact]
    public async Task A_connection_whose_client_left_is_over()
    {
        QuicInMemoryStream stream = _connection.Open(window: 1000);
        await stream.SendAsync(Get("/endless"), ends: true);
        await stream.TakeAsync();
        _connection.Leave();
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await _connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>What fails is the server itself, wherever that is: it is told of, once, and its client does not wait for what will not come.</summary>
    [Theory]
    [InlineData("reads a request")]
    [InlineData("writes a response")]
    [InlineData("ends a stream")]
    [InlineData("reads the settings")]
    [InlineData("says its own")]
    public async Task A_server_that_fails_says_so_and_ends_the_connection(string when)
    {
        var book = new Logbook();
        var fault = new InvalidOperationException("on purpose");
        Exception? At(string there) => when == there ? fault : null;
        var connection = new QuicInMemory(new Router().Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        }), new Observer(new HttpServerOptions { Logger = book }, isTls: true), failsToTell: At("says its own"));
        await connection.Open(isRequest: false, failsToRead: At("reads the settings")).SendAsync([0, .. Frame(Settings)]);
        QuicInMemoryStream request = connection.Open(failsToRead: At("reads a request"), failsToWrite: At("writes a response"), failsToEnd: At("ends a stream"));
        await request.SendAsync(Get(), ends: true);
        Assert.Equal(InternalError, await connection.Closed);
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await request.Over;
        Assert.Same(fault, Assert.Single(book.Failures).Exception);
    }

    // ---- Slow clients: each loses its stream, and the others go on ----------------------------------------------

    [Fact]
    public async Task A_head_that_does_not_end_loses_its_stream_after_30_seconds()
    {
        QuicInMemoryStream slow = _connection.Open();
        await slow.SendAsync(Get()[..5]);
        _connection.Wait(29);
        Assert.False(slow.IsReadRefused);
        await WaitUntilAsync(() => slow.IsReadRefused);
        Assert.Equal((Cancelled, Cancelled), (await slow.ReadRefused, await slow.AnswerCut));
        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
    }

    [Fact]
    public async Task A_body_that_comes_byte_after_byte_loses_its_stream()
    {
        QuicInMemoryStream slow = _connection.Open();
        await slow.SendAsync([.. Block(Request("POST")), .. Number(Data), .. Number(1000)]);
        for (int i = 0; i < 100 && !slow.IsReadRefused; i++)
        {
            await slow.SendAsync([1]);
            await Task.Delay(10, TestContext.Current.CancellationToken);
            _connection.Wait(1);
        }

        Assert.Equal(Cancelled, await slow.ReadRefused);
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
    }

    /// <summary>The same when it is read piece by piece, if its length was told: that is no conversation.</summary>
    [Fact]
    public async Task A_body_of_a_known_length_that_comes_byte_after_byte_loses_its_stream()
    {
        QuicInMemoryStream slow = _connection.Open();
        await slow.SendAsync([.. Block([.. Request("POST", "/stream"), Literal("content-length", "1000")]), .. Number(Data), .. Number(1000)]);
        for (int i = 0; i < 100 && !slow.IsReadRefused; i++)
        {
            await slow.SendAsync([1]);
            await Task.Delay(10, TestContext.Current.CancellationToken);
            _connection.Wait(1);
        }

        Assert.Equal(Cancelled, await slow.ReadRefused);
    }

    /// <summary>One that is read piece by piece may pause, as those of gRPC do, for less than a minute.</summary>
    [Fact]
    public async Task A_body_that_is_streamed_may_pause()
    {
        QuicInMemoryStream stream = _connection.Open();
        await stream.SendAsync(Block(Request("POST", "/stream")));
        for (int i = 0; i < 5; i++)
        {
            await stream.SendAsync(Frame(Data, 1, 2, 3));
            await stream.TakenAsync();
            _connection.Wait(50);
        }

        await stream.SendAsync([], ends: true);
        Assert.Equal("15", await TextOf(stream));

        QuicInMemoryStream silent = _connection.Open();
        await silent.SendAsync(Block(Request("POST", "/stream")));
        await WaitUntilAsync(() => silent.IsReadRefused);
    }

    [Fact]
    public async Task A_client_that_takes_no_byte_of_its_response_loses_its_stream()
    {
        QuicInMemoryStream stream = _connection.Open(window: 1000);
        await stream.SendAsync(Get("/endless"), ends: true);
        await stream.Full;
        _connection.Wait(50);
        Assert.False(_failed.Task.IsCompleted);
        await WaitUntilAsync(() => _failed.Task.IsCompleted);
        Assert.IsAssignableFrom<IOException>(await _failed.Task);
        Assert.Equal(Cancelled, await stream.AnswerCut);
        Assert.False(_connection.IsClosed);
    }

    /// <summary>It asks for large responses and reads none: they are not all made, and are once it reads.</summary>
    [Fact]
    public async Task Requests_wait_until_the_client_takes_its_responses()
    {
        var streams = new List<QuicInMemoryStream>();
        for (int i = 0; i < 50; i++)
        {
            streams.Add(_connection.Open(window: 1000));
            await streams[i].SendAsync(Get("/large"), ends: true);
            for (int wait = 0; wait < 200 && Volatile.Read(ref _served) == i; wait++)
                await Task.Delay(1, TestContext.Current.CancellationToken); // one after the other, up to the first that waits: those that begin at the same moment do not know of each other
        }

        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.InRange(Volatile.Read(ref _served), 3, 10);
        List<(long Type, byte[] Payload)>[] answers = await Task.WhenAll(streams.Select(static s => s.AnswerAsync()));
        Assert.All(answers, static a => Assert.Equal(400_000, BodyOf(a).Length));
        Assert.Equal(50, _served);
    }

    // ---- Clients that change their mind --------------------------------------------------------------------------

    [Fact]
    public async Task A_client_that_reads_no_more_ends_its_request_alone()
    {
        QuicInMemoryStream stream = _connection.Open(window: 1000);
        await stream.SendAsync(Get("/endless"), ends: true);
        await stream.TakeAsync();
        stream.StopReading();
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
    }

    [Fact]
    public async Task A_client_that_gives_up_its_body_ends_its_request_alone()
    {
        QuicInMemoryStream stream = _connection.Open();
        await stream.SendAsync([.. Block(Request("POST")), .. Number(Data), .. Number(1000), 1]);
        await stream.TakenAsync();
        stream.Reset();
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(Cancelled, await stream.AnswerCut);
        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
    }

    [Fact]
    public async Task Thousands_of_requests_that_are_none_end_the_connection()
    {
        for (int i = 0; i < 2000 && !_connection.IsClosed; i++)
            _connection.Open().Reset();
        Assert.Equal(ExcessiveLoad, await _connection.Closed);
    }

    /// <summary>Each asks for work, and is given up at once: over HTTP/2, that was an attack (CVE-2023-44487).</summary>
    [Fact]
    public async Task Thousands_of_requests_given_up_end_the_connection()
    {
        for (int i = 0; i < 2000 && !_connection.IsClosed; i++)
        {
            QuicInMemoryStream stream = _connection.Open(window: 1000);
            await stream.SendAsync(Get("/endless"), ends: true);
            stream.StopReading();
        }

        Assert.Equal(ExcessiveLoad, await _connection.Closed);
    }

    /// <summary>One that gives up now and then, for as long as its connection lasts, is no attack.</summary>
    [Fact]
    public async Task A_request_given_up_now_and_then_is_forgotten()
    {
        for (int i = 0; i < 1500; i++)
        {
            QuicInMemoryStream stream = _connection.Open(window: 1000);
            await stream.SendAsync(Get("/endless"), ends: true);
            stream.StopReading();
            await stream.Over;
            if (i % 5 == 0)
                _connection.Wait(1);
        }

        Assert.Equal("root", await TextOf(await _connection.AskAsync(Get())));
    }

    // ---- WebSockets (RFC 9220) ------------------------------------------------------------------------------------

    private static readonly byte[] s_hello = [0x81, 0x85, 0, 0, 0, 0, .. "hello"u8];

    private static byte[] Connect(string path = "/ws") =>
        Block(Literal(":method", "CONNECT"), Literal(":protocol", "websocket"), Literal(":scheme", "https"), Literal(":authority", "a"), Literal(":path", path), Literal("sec-websocket-version", "13"));

    [Fact]
    public async Task A_WebSocket_runs_in_a_stream_and_ends_when_the_server_stops()
    {
        QuicInMemoryStream stream = _connection.Open();
        await stream.SendAsync(Connect());
        Assert.Equal(200, StatusOf(Assert.Single(Read(await stream.TakeAsync())).Payload));
        for (int i = 0; i < 3; i++)
        {
            await stream.SendAsync(Frame(Data, s_hello));
            Assert.Equal([0x81, 5, .. "hello"u8], BodyOf(Read(await stream.TakeAsync())));
        }

        for (int i = 0; i < 6; i++) // it may say nothing for as long as it likes, but has to be there
        {
            await stream.TakenAsync();
            _connection.Wait(30);
            Assert.Equal([0x89, 0], BodyOf(Read(await stream.TakeAsync())));
            await stream.SendAsync(Frame(Data, 0x8A, 0x80, 0, 0, 0, 0));
        }

        await stream.TakenAsync();
        _connection.Stop();
        _connection.Wait(1);
        Assert.Equal([0x88, 2, 0x03, 0xE9], BodyOf(await stream.AnswerAsync()));
        await stream.SendAsync([], ends: true);
        await WaitUntilAsync(() => _connection.IsClosed);
        Assert.Equal(None, await _connection.Closed);
    }

    /// <summary>One that has vanished is not waited for, and what was going on when it was asked goes on otherwise.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_WebSocket_that_does_not_answer_ends(bool hasVanished)
    {
        QuicInMemoryStream stream = _connection.Open();
        await stream.SendAsync(Connect());
        await stream.TakeAsync();
        byte[] message = Frame(Data, s_hello);
        if (!hasVanished)
            await stream.SendAsync(message[..5]);
        await stream.TakenAsync();
        _connection.Wait(30);
        Assert.Equal([0x89, 0], BodyOf(Read(await stream.TakeAsync())));
        if (hasVanished)
        {
            await stream.TakenAsync();
            _connection.Wait(30);
            Assert.Equal(0x10C, await stream.AnswerCut); // the request is cancelled
            return;
        }

        await stream.SendAsync(message[5..]);
        Assert.Equal([0x81, 5, .. "hello"u8], BodyOf(Read(await stream.TakeAsync())));
    }

    [Fact]
    public async Task One_that_is_accepted_after_the_server_began_to_stop_is_closed_too()
    {
        QuicInMemoryStream stream = _connection.Open();
        await stream.SendAsync(Connect("/ws?later"));
        await _began.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        _connection.Stop();
        _connection.Wait(2);
        _goesOn.SetResult();
        Task<List<(long Type, byte[] Payload)>> answer = stream.AnswerAsync();
        await WaitUntilAsync(() => answer.IsCompleted);
        Assert.Equal([0x88, 2, 0x03, 0xE9], BodyOf(await answer));
    }

    /// <summary>A page that knows nothing of WebSockets does not say that one is open.</summary>
    [Fact]
    public async Task A_path_without_one_does_not_open_it()
    {
        QuicInMemoryStream stream = _connection.Open();
        await stream.SendAsync(Connect("/"));
        Assert.Equal(400, StatusOf((await stream.AnswerAsync())[0].Payload));
    }
}
