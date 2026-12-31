using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>A handler is told that its client has left, and only of its own request, whatever the version of HTTP.</summary>
public sealed class LeavingTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<CancellationToken>> _begun = new();
    private readonly ConcurrentQueue<string> _stopped = new(), _served = new();
    private readonly Logbook _failed = new();
    private readonly TaskCompletionSource _goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Router _router;
    private readonly Observer _observer;

    public LeavingTests()
    {
        _observer = new Observer(new HttpServerOptions { Served = (exchange, _) => _served.Enqueue(Encoding.ASCII.GetString(exchange.Request.Rest)), Logger = _failed }, isTls: false);
        _router = new Router()
            // Waits for something that never comes, for as long as its client does
            .Map(Verb.Get, "/waits/{*rest}", async exchange =>
            {
                string name = Encoding.ASCII.GetString(exchange.Request.Rest);
                try
                {
                    CancellationToken left = exchange.ClientLeft;
                    Begun(name).SetResult(left);
                    await Task.Delay(Timeout.Infinite, left);
                }
                finally
                {
                    _stopped.Enqueue(name);
                }
            })
            .Map(Verb.Post, "/waits/{*rest}", async exchange =>
            {
                Begun("post").SetResult(exchange.ClientLeft);
                await Task.Delay(Timeout.Infinite, exchange.ClientLeft);
            })
            // Has something done once its client has left, which fails
            .Map(Verb.Get, "/fails-then/{*rest}", async exchange =>
            {
                _ = exchange.ClientLeft.Register(static () => throw new InvalidOperationException("on purpose")); // and is not taken back: the end of the handler might be before it
                Begun("a").SetResult(exchange.ClientLeft);
                await Task.Delay(Timeout.Infinite, exchange.ClientLeft);
            })
            // Asks once it has something to tell, and tells it
            .Map(Verb.Get, "/asks-later/{*rest}", async exchange =>
            {
                Begun("later").SetResult(default);
                await _goesOn.Task;
                _stopped.Enqueue(exchange.ClientLeft.IsCancellationRequested.ToString());
                exchange.Response.Send("text/plain"u8, "done"u8);
            })
            .Map(Verb.Get, "/quick/{*rest}", exchange =>
            {
                Begun(Encoding.ASCII.GetString(exchange.Request.Rest)).SetResult(exchange.ClientLeft);
                exchange.Response.Send("text/plain"u8, "quick"u8);
                return default;
            })
            .Map(Verb.Get, "/times-out/{*rest}", static async exchange =>
            {
                CancellationToken left = exchange.ClientLeft;
                await Task.Yield();
                throw new OperationCanceledException($"It took too long, and the client is there: {!left.IsCancellationRequested}.");
            })
            .Map(Verb.Get, "/ws/{*rest}", async exchange =>
            {
                using WebSocketLink socket = exchange.AcceptWebSocket();
                Begun("ws").SetResult(exchange.ClientLeft);
                await Task.Delay(Timeout.Infinite, exchange.ClientLeft);
            });
    }

    private TaskCompletionSource<CancellationToken> Begun(string name) => _begun.GetOrAdd(name, static _ => new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously));

    private Task<CancellationToken> BegunAsync(string name) => Begun(name).Task.WaitAsync(s_guard, Cancelled);

    private static async Task UntilAsync(Func<bool> isSo)
    {
        for (int i = 0; i < 1000 && !isSo(); i++)
            await Task.Delay(10, Cancelled);
        Assert.True(isSo());
    }

    private EngineConnection Connect(bool isHttp2 = false)
    {
        var connection = new EngineConnection(_router, isHttp2);
        connection.Clock.Observer = _observer;
        return connection;
    }

    private static string Get(string path) => $"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n";

    private static byte[] Ask(int stream, string path) => Frame(Headers, EndHeaders | EndStream, stream, [0x82, 0x86, .. Literal(":path", path), .. Literal(":authority", "a")]);

    /// <summary>How a client leaves one request: by the end of its connection, by a word about that one, or by giving up what it sends of it.</summary>
    [Theory]
    [InlineData(1, "ends the connection")]
    [InlineData(2, "ends the connection")]
    [InlineData(2, "gives it up")]
    [InlineData(3, "ends the connection")]
    [InlineData(3, "gives it up")]
    public async Task A_handler_stops_when_its_client_has_left(int version, string how)
    {
        if (version == 3)
        {
            var quic = new QuicInMemory(_router, _observer);
            QuicInMemoryStream stream = await quic.AskAsync(Http3Client.Block(Http3Client.Request("GET", "/waits/a")));
            Assert.False((await BegunAsync("a")).IsCancellationRequested);
            if (how == "gives it up")
                stream.StopReading();
            else
                quic.Leave();
        }
        else
        {
            EngineConnection connection = Connect(isHttp2: version == 2);
            await connection.SendAsync(version == 1 ? Encoding.ASCII.GetBytes(Get("/waits/a")) : [.. Preface, .. Ask(1, "/waits/a")]);
            Assert.False((await BegunAsync("a")).IsCancellationRequested);
            if (how == "gives it up")
                await connection.SendAsync(Frame(RstStream, 0, 1, [0, 0, 0, 8]));
            else
                await connection.LeaveAsync();
        }

        await UntilAsync(() => !_served.IsEmpty);
        Assert.Equal("a", Assert.Single(_stopped));
        Assert.Empty(_failed.Failures); // it did what it was asked to
        Assert.Single(_served);
    }

    /// <summary>What an application does then is its own, and so is what it throws: nobody waits for that, and it is told of all the same.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task What_fails_once_a_client_has_left_is_told_of(int version)
    {
        var client = new IPEndPoint(IPAddress.Loopback, 5);
        if (version == 3)
        {
            var quic = new QuicInMemory(_router, _observer);
            await quic.AskAsync(Http3Client.Block(Http3Client.Request("GET", "/fails-then/a")));
            await BegunAsync("a");
            quic.Leave();
        }
        else
        {
            EngineConnection connection = Connect(isHttp2: version == 2);
            connection.Client = client;
            await connection.SendAsync(version == 1 ? Encoding.ASCII.GetBytes(Get("/fails-then/a")) : [.. Preface, .. Ask(1, "/fails-then/a")]);
            await BegunAsync("a");
            await connection.LeaveAsync();
        }

        await UntilAsync(() => !_served.IsEmpty && _failed.Failures.Length > 0);
        Logbook.Line told = Assert.Single(_failed.Failures);
        Assert.Equal("on purpose", Assert.IsType<InvalidOperationException>(told.Exception).Message);
        if (version != 3) // nobody says where that one is
            Assert.Equal(client.ToString(), told.Of["Client"]);
    }

    /// <summary>What is left is one request, and not those beside it.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_other_requests_of_the_client_go_on(int version)
    {
        if (version == 3)
        {
            var quic = new QuicInMemory(_router, _observer);
            QuicInMemoryStream[] streams = [.. await Task.WhenAll(((string[])["a", "b", "c"]).Select(name => quic.AskAsync(Http3Client.Block(Http3Client.Request("GET", $"/waits/{name}")))))];
            CancellationToken[] tokens = [await BegunAsync("a"), await BegunAsync("b"), await BegunAsync("c")];
            streams[1].StopReading();
            await UntilAsync(() => _served.Count == 1);
            Assert.Equal([false, true, false], tokens.Select(static t => t.IsCancellationRequested));
            quic.Leave();
        }
        else
        {
            EngineConnection connection = Connect(isHttp2: true);
            await connection.SendAsync([.. Preface, .. Ask(1, "/waits/a"), .. Ask(3, "/waits/b"), .. Ask(5, "/waits/c")]);
            CancellationToken[] tokens = [await BegunAsync("a"), await BegunAsync("b"), await BegunAsync("c")];
            await connection.SendAsync(Frame(RstStream, 0, 3, [0, 0, 0, 8]));
            await UntilAsync(() => _served.Count == 1);
            Assert.Equal([false, true, false], tokens.Select(static t => t.IsCancellationRequested));

            // The stream of the one that has left serves another, that has not
            await connection.SendAsync(Ask(7, "/waits/d"));
            Assert.False((await BegunAsync("d")).IsCancellationRequested);
            await connection.LeaveAsync();
        }

        Assert.Equal("b", _stopped.First());
        await UntilAsync(() => _served.Count == (version == 2 ? 4 : 3));
        Assert.Empty(_failed.Failures);
    }

    /// <summary>A request whose body will never be whole.</summary>
    [Fact]
    public async Task A_client_may_give_up_what_it_sends()
    {
        var quic = new QuicInMemory(_router, _observer);
        QuicInMemoryStream stream = quic.Open();
        await stream.SendAsync([.. Http3Client.Block(Http3Client.Request("POST", "/waits/a")), .. Http3Client.Frame(Http3Client.Data, 1, 2, 3)]);
        await BegunAsync("post");
        stream.Reset();
        await UntilAsync(() => !_served.IsEmpty);
        Assert.Empty(_failed.Failures);
        quic.Leave();
    }

    /// <summary>Who asks once the client has left is told so. And who goes on all the same may: over HTTP/1.1 the client may be there to read.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_handler_may_ask_later(int version)
    {
        EngineConnection? connection = null;
        if (version == 3)
        {
            var quic = new QuicInMemory(_router, _observer);
            QuicInMemoryStream stream = await quic.AskAsync(Http3Client.Block(Http3Client.Request("GET", "/asks-later/a")));
            await BegunAsync("later");
            stream.StopReading();
        }
        else
        {
            connection = Connect(isHttp2: version == 2);
            await connection.SendAsync(version == 1 ? Encoding.ASCII.GetBytes(Get("/asks-later/a")) : [.. Preface, .. Ask(1, "/asks-later/a")]);
            await BegunAsync("later");
            if (version == 2)
                await connection.SendAsync(Frame(RstStream, 0, 1, [0, 0, 0, 8]));
            else
                await connection.LeaveAsync();
        }

        _goesOn.SetResult();
        await UntilAsync(() => !_served.IsEmpty);
        Assert.Equal("True", Assert.Single(_stopped));
        Assert.Empty(_failed.Failures);
        if (version == 1)
            Assert.EndsWith("done", await connection!.EndAsync(), StringComparison.Ordinal);
    }

    /// <summary>Once a request has its response, what becomes of its client is nothing to who asked: another request of the connection has its own.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Nothing_is_told_once_the_request_is_over(int version)
    {
        CancellationToken[] tokens;
        if (version == 3)
        {
            var quic = new QuicInMemory(_router, _observer);
            foreach (string name in (string[])["a", "b"])
                await (await quic.AskAsync(Http3Client.Block(Http3Client.Request("GET", $"/quick/{name}")))).AnswerAsync();
            tokens = [await BegunAsync("a"), await BegunAsync("b")];
            await quic.AskAsync(Http3Client.Block(Http3Client.Request("GET", "/waits/c")));
            await BegunAsync("c");
            quic.Leave();
        }
        else
        {
            EngineConnection connection = Connect(isHttp2: version == 2);
            await connection.SendAsync(version == 1 ? Encoding.ASCII.GetBytes(Get("/quick/a") + Get("/quick/b") + Get("/waits/c")) : [.. Preface, .. Ask(1, "/quick/a"), .. Ask(3, "/quick/b"), .. Ask(5, "/waits/c")]);
            tokens = [await BegunAsync("a"), await BegunAsync("b")];
            await BegunAsync("c");
            await connection.LeaveAsync();
        }

        await UntilAsync(() => _served.Count == 3);
        Assert.True((await BegunAsync("c")).IsCancellationRequested);
        Assert.All(tokens, static t => Assert.False(t.IsCancellationRequested));
    }

    /// <summary>Another delay of its own ends a handler: that is its failure, for its client waits.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_handler_cancels_itself_is_a_failure(bool isHttp2)
    {
        EngineConnection connection = Connect(isHttp2);
        await connection.SendAsync(isHttp2 ? [.. Preface, .. Ask(1, "/times-out/a")] : Encoding.ASCII.GetBytes(Get("/times-out/a")));
        await UntilAsync(() => !_served.IsEmpty);
        Assert.Contains("the client is there: True", Assert.IsType<OperationCanceledException>(Assert.Single(_failed.Failures).Exception).Message, StringComparison.Ordinal);
        await connection.LeaveAsync();
    }

    /// <summary>One that does something else than to wait for a message.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_handler_of_a_WebSocket_is_told_too(bool isHttp2)
    {
        EngineConnection connection = Connect(isHttp2);
        await connection.SendAsync(isHttp2
            ? [.. Preface, .. Frame(Headers, EndHeaders, 1, [.. Literal(":method", "CONNECT"), .. Literal(":protocol", "websocket"), 0x86, .. Literal(":path", "/ws/"), .. Literal(":authority", "a")])]
            : Encoding.ASCII.GetBytes("GET /ws/ HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"));
        CancellationToken left = await BegunAsync("ws");
        Assert.False(left.IsCancellationRequested);
        await connection.LeaveAsync();
        Assert.True(left.IsCancellationRequested);
        await connection.Served.WaitAsync(s_guard, Cancelled);
        Assert.Empty(_failed.Failures);
    }

    /// <summary>A client of HTTP/2 that is cut for being too slow is as good as gone.</summary>
    [Fact]
    public async Task Nobody_waits_for_the_response_of_a_client_that_was_cut()
    {
        EngineConnection connection = Connect(isHttp2: true);
        byte[] head = Frame(Headers, EndHeaders, 1, [0x83, 0x86, .. Literal(":path", "/waits/a"), .. Literal(":authority", "a"), .. Literal("content-length", "10")]);
        await connection.SendAsync([.. Preface, .. head]);
        CancellationToken left = await BegunAsync("post");
        await connection.SendAsync(Frame(Data, 0, 1, new byte[11])); // more than it told: the stream is reset
        Assert.True(left.IsCancellationRequested);
        await UntilAsync(() => !_served.IsEmpty);
        Assert.Empty(_failed.Failures);
        await connection.LeaveAsync();
    }
}
