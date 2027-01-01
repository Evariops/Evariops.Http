using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using Evariops.Http.Protocol;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>
/// What a handler was given is of its request, and of no other. Code that goes on after it, a task that nobody waited for or a list of sockets, finds that the request is over, and never the next one that is served in its
/// place: neither what that client says, nor a way to have a say in what it gets.
/// </summary>
public sealed class StaleExchangeTests
{
    /// <summary>All that there is to ask of an exchange, by the names of its members: a new one is to be tried here too.</summary>
    private static readonly (string Name, Action<Exchange> Ask)[] s_all =
    [
        ("Request", static x => _ = x.Request),
        ("Response", static x => _ = x.Response),
        ("Client", static x => _ = x.Client),
        ("IsHttps", static x => _ = x.IsHttps),
        ("ClientLeft", static x => _ = x.ClientLeft),
        ("Version", static x => _ = x.Version),
        ("AcceptWebSocket", static x => x.AcceptWebSocket()),
    ];

    private static readonly (string Name, Action<HttpRequest> Ask)[] s_ofRequests =
    [
        ("Verb", static r => _ = r.Verb),
        ("Path", static r => _ = r.Path),
        ("Target", static r => _ = r.Target),
        ("Query", static r => _ = r.Query),
        ("Authority", static r => _ = r.Authority),
        ("Rest", static r => _ = r.Rest),
        ("TryGetParameter", static r => r.TryGetParameter("id"u8, out _)),
        ("TryGetParameter", static r => r.TryGetParameter("id"u8, out int _)),
        ("TryGetQuery", static r => r.TryGetQuery("q"u8, out _)),
        ("TryGetQuery", static r => r.TryGetQuery("q"u8, out int _)),
        ("GetQueryValues", static r => r.GetQueryValues("q"u8)),
        ("IsWebSocket", static r => _ = r.IsWebSocket),
        ("TryGetHeader", static r => r.TryGetHeader("x-secret"u8, out _)),
        ("HeaderCount", static r => _ = r.HeaderCount),
        ("GetHeader", static r => r.GetHeader(0, out _, out _)),
        ("TryGetCookie", static r => r.TryGetCookie("session"u8, out _)),
        ("TryGetTrailer", static r => r.TryGetTrailer("x"u8, out _)),
        ("ContentLength", static r => _ = r.ContentLength),
        ("MaxRequestBodySize", static r => _ = r.MaxRequestBodySize),
        ("MaxRequestBodySize", static r => r.MaxRequestBodySize = 1),
        ("ReadWholeAsync", static r => _ = r.ReadWholeAsync()),
        ("ReadWholeAsync", static r => _ = r.ReadWholeAsync(1)),
        ("ReadAsync", static r => _ = r.ReadAsync()),
        ("Body", static r => _ = r.Body),
        ("CopyToAsync", static r => _ = r.CopyToAsync(Stream.Null)),
        ("ReadJsonAsync", static r => _ = r.ReadJsonAsync<User>()),
        ("ReadJsonAsync", static r => _ = r.ReadJsonAsync<User>(1)),
        ("ReadJsonArrayAsync", static r => _ = r.ReadJsonArrayAsync<User>()),
        ("ReadJsonArrayAsync", static r => _ = r.ReadJsonArrayAsync<User>(1)),
    ];

    private static readonly (string Name, Action<HttpResponse> Ask)[] s_ofResponses =
    [
        ("Status", static r => _ = r.Status),
        ("Status", static r => r.Status = 500),
        ("HasStarted", static r => _ = r.HasStarted),
        ("MayBeCompressed", static r => _ = r.MayBeCompressed),
        ("MayBeCompressed", static r => r.MayBeCompressed = false),
        ("AddHeader", static r => r.AddHeader("x-stale"u8, "1"u8)),
        ("AddHeader", static r => r.AddHeader("x-stale"u8, "1")),
        ("AddHeader", static r => r.AddHeader("x-stale", "1")),
        ("AddCookie", static r => r.AddCookie("stale", "1")),
        ("DeleteCookie", static r => r.DeleteCookie("stale")),
        ("SendStatus", static r => r.SendStatus(200)),
        ("Send", static r => r.Send("a/b"u8, "stale"u8)),
        ("Send", static r => r.Send("a/b"u8, new ReadOnlySequence<byte>([1]))),
        ("SendStatic", static r => r.SendStatic("a/b"u8, new byte[] { 1 })),
        ("SendCompressed", static r => r.SendCompressed("a/b"u8, "stale"u8)),
        ("Number", static r => r.Number(1)),
        ("Text", static r => r.Text("stale"u8)),
        ("Text", static r => r.Text("stale")),
        ("Html", static r => r.Html("stale"u8)),
        ("Html", static r => r.Html("stale")),
        ("Json", static r => r.Json(new User(1, "stale"))),
        ("Json", static r => r.Json(new[] { new User(1, "stale") }.AsSpan())),
        ("Json", static r => r.Json(Enumerable.Repeat(new User(1, "stale"), 1))),
        ("Problem", static r => r.Problem(400, "stale")),
        ("SendFileAsync", static r => _ = r.SendFileAsync(new DirectoryInfo("/"), "none")),
        ("AddTrailer", static r => r.AddTrailer("x-stale"u8, "1"u8)),
        ("Start", static r => r.Start("a/b"u8, -1)),
        ("WriteAsync", static r => _ = r.WriteAsync(new ReadOnlySequence<byte>([1]))),
        ("WriteAsync", static r => _ = r.WriteAsync("stale")),
        ("WriteAsync", static r => _ = r.WriteAsync("stale"u8)),
        ("FlushAsync", static r => _ = r.FlushAsync()),
    ];

    /// <summary>Each public member, a property that can be set being two.</summary>
    private static string[] MembersOf([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type type) =>
        [.. type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(static m => m.IsSpecialName ? m.Name[4..] : m.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public void Every_member_is_tried()
    {
        Assert.Equal(MembersOf(typeof(Exchange)), s_all.Select(static a => a.Name).Order(StringComparer.Ordinal));
        Assert.Equal(MembersOf(typeof(HttpRequest)), s_ofRequests.Select(static a => a.Name).Order(StringComparer.Ordinal));
        Assert.Equal(MembersOf(typeof(HttpResponse)), s_ofResponses.Select(static a => a.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>What the handler of a request has kept, and what the next one asks of it while it is served in its place.</summary>
    private sealed class Kept
    {
        public Exchange Exchange;
        public HttpRequest Request;
        public HttpResponse Response;
        public int Tried;

        public void Keep(Exchange exchange) => (Exchange, Request, Response) = (exchange, exchange.Request, exchange.Response);

        public void Try()
        {
            foreach ((string name, Action<Exchange> ask) in s_all)
                Assert.True(Throws(() => ask(Exchange)), name);
            foreach ((string name, Action<HttpRequest> ask) in s_ofRequests)
                Assert.True(Throws(() => ask(Request)), name);
            foreach ((string name, Action<HttpResponse> ask) in s_ofResponses)
                Assert.True(Throws(() => ask(Response)), name);
            Tried++;
        }

        /// <summary>A client may have its response before the server is done with the handler.</summary>
        public async Task OverAsync()
        {
            for (int i = 0; i < 500 && !Throws(() => _ = Exchange.Version); i++)
                await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        private static bool Throws(Action ask)
        {
            try
            {
                ask();
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task What_a_handler_has_kept_is_of_no_other_request(int version)
    {
        var kept = new Kept();
        Router router = new Router()
            .MapGet("/keeps", x =>
            {
                kept.Keep(x);
                x.Response.Text("keeps"u8);
            })
            .MapGet("/keeps/later", async x =>
            {
                await Task.Yield();
                kept.Keep(x);
                x.Response.Text("keeps"u8);
            })
            .MapGet("/next", async x =>
            {
                kept.Try();
                x.Response.Start("text/plain"u8, -1);
                kept.Try();
                await x.Response.WriteAsync("next");
                kept.Try();
            });
        foreach (string path in (string[])["/keeps", "/keeps/later"])
        {
            kept.Tried = 0;
            if (version == 1)
            {
                string answers = await EngineConnection.AnswerAsync(router, $"GET {path} HTTP/1.1\r\nHost: a\r\n\r\nGET /next HTTP/1.1\r\nHost: a\r\nX-Secret: 1\r\n\r\n");
                Assert.EndsWith("4\r\nnext\r\n0\r\n\r\n", answers);
                Assert.DoesNotContain("stale", answers, StringComparison.OrdinalIgnoreCase);
            }
            else if (version == 2)
            {
                var connection = new EngineConnection(router, isHttp2: true);
                await connection.SendAsync([.. Preface, .. Get(1, path)]);
                var frames = new List<(byte Type, byte Flags, int Stream, byte[] Payload)>();
                for (int i = 0; i < 500 && !frames.Exists(static f => f is { Stream: 1, Type: Data }); i++)
                {
                    frames.AddRange(Read(connection.TakeAnswer()));
                    await Task.Delay(5, TestContext.Current.CancellationToken);
                }

                await kept.OverAsync();
                await connection.SendAsync(Get(3, "/next"));
                Assert.Equal("next", Encoding.Latin1.GetString([.. Read(connection.TakeAnswer()).Where(static f => f is { Stream: 3, Type: Data }).SelectMany(static f => f.Payload)]));
            }
            else
            {
                var quic = new QuicInMemory(router);
                await (await quic.AskAsync(Http3Client.Get(path))).AnswerAsync();
                await kept.OverAsync();
                Assert.Equal("next", Encoding.Latin1.GetString(Http3Client.BodyOf(await (await quic.AskAsync(Http3Client.Get("/next"))).AnswerAsync())));
            }

            Assert.Equal(3, kept.Tried);
            kept.Try(); // nor once nothing is served
        }
    }

    /// <summary>What is told of each request once it is over is told no more than that.</summary>
    [Fact]
    public async Task Nor_is_what_was_told_of_it()
    {
        var kept = new Kept();
        var connection = new EngineConnection(new Router().MapGet("/", static x => x.Response.Text("a"u8)));
        int status = 0;
        connection.Clock.Observer = new Hosting.Observer(new HttpServerOptions
        {
            Logger = null,
            Served = (x, _) =>
            {
                status = x.Response.Status;
                kept.Keep(x);
            },
        }, isTls: false);
        await connection.SendAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.Equal(200, status);
        kept.Try();
        await connection.EndAsync();
    }

    /// <summary>A handler that gave up waiting for a body: who still waits is told that it is over, and does not get that of the next request. That one is served by another object, for he goes on with this one.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task What_still_waits_for_a_body_does_not_get_the_next_one(int version)
    {
        Task<bool>? waiting = null;
        ExchangeCore? left = null, next = null;
        Router router = new Router()
            .MapPost("/gives/up", x =>
            {
                left = x.Core;
                waiting = x.Request.ReadAsync().AsTask();
                Assert.False(waiting.IsCompleted);
                x.Response.Text("gone"u8);
            })
            .MapPost("/next", async x =>
            {
                next = x.Core;
                await x.Request.ReadWholeAsync();
                x.Response.Text(x.Request.Body);
            });
        if (version == 2)
        {
            var connection = new EngineConnection(router, isHttp2: true);
            byte[] Post(string path) => [0x83, 0x86, .. Literal(":path", path), .. Literal(":authority", "a")];
            await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, Post("/gives/up"))]);
            await connection.SendAsync(Frame(Data, EndStream, 1, []));
            await connection.SendAsync([.. Frame(Headers, EndHeaders, 3, Post("/next")), .. Frame(Data, EndStream, 3, [.. "secret"u8])]);
            Assert.Equal("gonesecret", Encoding.Latin1.GetString([.. Read(connection.TakeAnswer()).Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]));
        }
        else
        {
            var quic = new QuicInMemory(router);
            QuicInMemoryStream first = quic.Open();
            await first.SendAsync(Http3Client.Block(Http3Client.Request("POST", "/gives/up")));
            await first.AnswerAsync();
            Assert.Equal("secret", Encoding.Latin1.GetString(Http3Client.BodyOf(await (await quic.AskAsync(Http3Client.Block(Http3Client.Request("POST", "/next")), Http3Client.Frame(Http3Client.Data, [.. "secret"u8]))).AnswerAsync())));
        }

        await Assert.ThrowsAnyAsync<IOException>(() => waiting!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.NotNull(next);
        Assert.NotSame(left, next);
    }

    /// <summary>
    /// A handler that runs where its connection is served, as on a ring, and has another thread write its response. That one finds somebody there, and leaves it: whoever is there knows that the handler is done, and is not to
    /// end the request before. It would have no response, and the next one would get it.
    /// </summary>
    [Fact]
    public void What_another_thread_has_written_is_of_its_request()
    {
        int served = 0;
        var quic = new QuicInMemory(new Router().MapGet("/{n}", x =>
        {
            var other = new Thread(() => x.Response.Text(x.Request.Path));
            other.Start();
            Assert.True(other.Join(TimeSpan.FromSeconds(20)));
            served++;
        }));
        var asked = new List<QuicInMemoryStream>();
        Assert.True(SpinWait.SpinUntil(() => quic.Lane.TryEnter(out _), TimeSpan.FromSeconds(20))); // for ever: each request is served by this thread
        using Lane.Guests guests = quic.Lane.LetHandlersIn();
        for (int i = 1; i <= 3; i++)
        {
            QuicInMemoryStream stream = quic.Open();
            Assert.True(stream.SendAsync(Http3Client.Get($"/{i}"), ends: true).IsCompleted);
            asked.Add(stream);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                quic.Lane.DoLeft();
                return stream.Over.IsCompleted;
            }, TimeSpan.FromSeconds(20)));
            Assert.Equal(i, served);
        }

        for (int i = 1; i <= 3; i++)
        {
            Task<List<(long Type, byte[] Payload)>> answer = asked[i - 1].AnswerAsync();
            Assert.True(SpinWait.SpinUntil(() => answer.IsCompleted, TimeSpan.FromSeconds(20)));
            Assert.Equal($"/{i}", Encoding.Latin1.GetString(Http3Client.BodyOf(Done(answer))));
        }

        static T Done<T>(Task<T> task) => task.IsCompletedSuccessfully ? task.GetAwaiter().GetResult() : throw task.Exception!;
    }

    /// <summary>What the server itself does for a handler that does not wait for it: a file that is sent piece by piece, a body that is read from JSON. It goes on with its own request, or with none.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task What_the_server_goes_on_with_is_of_no_other_request_either(int version)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(directory, "file"), [.. Enumerable.Repeat((byte)'f', 500_000)], TestContext.Current.CancellationToken);
            Task? sending = null;
            Task<User?>? reading = null;
            Router router = new Router()
                .MapPost("/sends", x =>
                {
                    sending = x.Response.SendFileAsync(new DirectoryInfo(directory), "file").AsTask();
                    Assert.False(sending.IsCompleted);
                })
                .MapPost("/reads", x =>
                {
                    reading = x.Request.ReadJsonAsync<User>().AsTask();
                    Assert.False(reading.IsCompleted);
                    x.Response.Text("gone"u8);
                })
                .MapPost("/next", static async x =>
                {
                    await x.Request.ReadWholeAsync();
                    x.Response.Text(x.Request.Body);
                });
            byte[] secret = [.. "{\"id\":7,\"name\":\"secret\"}"u8];
            if (version == 2)
            {
                var connection = new EngineConnection(router, isHttp2: true);
                byte[] Post(string path) => [0x83, 0x86, .. Literal(":path", path), .. Literal(":authority", "a")];
                await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders | EndStream, 1, Post("/sends"))]);
                await connection.SendAsync([.. Frame(Headers, EndHeaders, 3, Post("/reads")), .. Frame(Data, 0, 3, [.. "{"u8])]);
                await connection.SendAsync([.. Frame(Headers, EndHeaders, 5, Post("/next")), .. Frame(Data, EndStream, 5, secret)]);
                Assert.Equal(secret, Read(connection.TakeAnswer()).Where(static f => f is { Stream: 5, Type: Data }).SelectMany(static f => f.Payload).ToArray());
            }
            else
            {
                var quic = new QuicInMemory(router);
                QuicInMemoryStream first = quic.Open(window: 1000);
                await first.SendAsync(Http3Client.Block(Http3Client.Request("POST", "/sends")), ends: true);
                await first.AnswerCut;
                QuicInMemoryStream second = quic.Open();
                await second.SendAsync([.. Http3Client.Block(Http3Client.Request("POST", "/reads")), .. Http3Client.Frame(Http3Client.Data, [.. "{"u8])]);
                await second.AnswerAsync();
                Assert.Equal(secret, Http3Client.BodyOf(await (await quic.AskAsync(Http3Client.Block(Http3Client.Request("POST", "/next")), Http3Client.Frame(Http3Client.Data, secret))).AnswerAsync()));
            }

            await Assert.ThrowsAnyAsync<Exception>(() => sending!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await Assert.ThrowsAnyAsync<Exception>(() => reading!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Over HTTP/1.1 that read has the connection: it ends first, what is left of the body is dropped, and the next request is served.</summary>
    [Theory]
    [InlineData("Content-Length: 10\r\n\r\nabc", "defghij")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\n5\r\nab", "cde\r\n5\r\nfghij\r\n0\r\n\r\n")]
    public async Task Over_a_connection_of_HTTP_1_what_still_waits_is_told_so(string begun, string rest)
    {
        Task? waiting = null;
        var connection = new EngineConnection(new Router()
            .MapPost("/gives/up", x =>
            {
                waiting = x.Request.ReadWholeAsync().AsTask();
                x.Response.Text("gone"u8);
            })
            .MapGet("/next", static x => x.Response.Text("next"u8)));
        await connection.SendAsync("POST /gives/up HTTP/1.1\r\nHost: a\r\n" + begun);
        await Assert.ThrowsAnyAsync<IOException>(() => waiting!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await connection.SendAsync(rest + "GET /next HTTP/1.1\r\nHost: a\r\n\r\n");
        string answer = await connection.EndAsync();
        Assert.Contains("\r\n\r\ngoneHTTP/1.1 200 OK\r\n", answer);
        Assert.EndsWith("\r\n\r\nnext", answer);
    }

    /// <summary>What still comes of it has to come at the speed of any body.</summary>
    [Fact]
    public async Task What_is_dropped_is_not_waited_for_for_ever()
    {
        var connection = new EngineConnection(new Router().MapPost("/", static x => x.Response.Text("no"u8)));
        await connection.SendAsync("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 1000000\r\n\r\nabc");
        connection.Wait(5);
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        Assert.Equal(Hosting.CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>A list of sockets to tell something to, one of which is over: its stream is that of another request by now.</summary>
    [Fact]
    public async Task A_socket_that_is_over_writes_to_nobody()
    {
        WebSocketLink? old = null;
        Router router = new Router()
            .MapGet("/ws", x =>
            {
                old = x.AcceptWebSocket();
                old.Write(MessageKind.Text, "hello"u8);
            })
            .MapGet("/next", async x =>
            {
                x.Response.Start("text/plain"u8, -1);
                await x.Response.WriteAsync("ne"u8);
                old!.Write(MessageKind.Text, "stale"u8);
                Assert.False(await old.WaitAsync());
                old.Dispose();
                await x.Response.WriteAsync("xt"u8);
            });
        var connection = new EngineConnection(router, isHttp2: true);
        byte[] connect = [.. Literal(":method", "CONNECT"), .. Literal(":protocol", "websocket"), 0x86, .. Literal(":path", "/ws"), .. Literal(":authority", "a")];
        await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, connect), .. Frame(Data, EndStream, 1, [])]);
        Assert.NotNull(old);
        connection.TakeAnswer();
        await connection.SendAsync(Get(3, "/next"));
        Assert.Equal("next", Encoding.Latin1.GetString([.. Read(connection.TakeAnswer()).Where(static f => f is { Stream: 3, Type: Data }).SelectMany(static f => f.Payload)]));
    }
}
