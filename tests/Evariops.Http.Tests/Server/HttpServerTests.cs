using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Tests.Server;

public sealed class HttpServerOnRingsTests() : HttpServerTests(HttpTransport.Rings)
{
    /// <summary>
    /// The first request may come before its connection waits: it is the thread pool's then. So are those that follow one that held the ring for long, as
    /// the first does while its code is compiled: the ring takes them back a little later.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_ring_serves_the_requests_it_receives_unless_they_may_block(bool mayBlock)
    {
        await using HttpServer server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").Configure(o => o.HandlersMayBlock = mayBlock).Build()
            .MapGet("/", static exchange => exchange.Response.Send("text/plain"u8, Thread.CurrentThread.IsThreadPoolThread ? "pool"u8 : "ring"u8));
        server.Start();
        Assert.True(server.IsOnRings); // without being told: io_uring is there
        using var client = new HttpClient();
        var uri = new Uri($"http://{server.Addresses[0]}/");
        var servedBy = new List<string>();
        long end = Environment.TickCount64 + 30_000; // where many share the processors, a ring takes what was held up by others for code that is slow, and is a while without any
        while (servedBy.Count < 50 || (!mayBlock && !servedBy.Contains("ring") && Environment.TickCount64 < end))
        {
            servedBy.Add(await client.GetStringAsync(uri, TestContext.Current.CancellationToken));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.Equal(!mayBlock, servedBy.Contains("ring"));
    }
}

public sealed class HttpServerOnSocketsTests() : HttpServerTests(HttpTransport.Sockets);

/// <summary>What the server does of its connections: how many, how they end, and what a client does to them. Each test has a server of its own.</summary>
public abstract class HttpServerTests
{
    private readonly HttpTransport _transport;

    protected HttpServerTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _transport = transport;
    }

    private const string Hello = "GET /hello HTTP/1.1\r\nHost: a\r\n\r\n";
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/hello", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "hello"u8);
            return default;
        })
        .Map(Verb.Post, "/length", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(16 * 1024 * 1024);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Number(body.Length);
        })
        .Map(Verb.Post, "/small", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1024);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Number(body.Length);
        })
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Response.Send("application/octet-stream"u8, s_large);
            return default;
        })
        .Map(Verb.Get, "/fails", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, -1);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("begun"u8.ToArray()));
            throw new NotSupportedException("on purpose");
        });

    private static readonly byte[] s_large = MakeBytes(8 * 1024 * 1024);

    private static byte[] MakeBytes(int length)
    {
        var bytes = new byte[length];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    private HttpServerBuilder NewBuilder(Router router) => HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").UseRouter(router).Configure(o => o.Transport = _transport);

    private HttpServer Started(Router router, Action<HttpServerOptions>? told = null, Logbook? log = null)
    {
        HttpServerBuilder builder = NewBuilder(router).Configure(told ?? (static _ => { }));
        HttpServer server = (log is null ? builder : builder.UseLogger(log)).Build();
        server.Start();
        return server;
    }

    private static async Task<Socket> ConnectAsync(HttpServer server, string send = "")
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        if (send.Length > 0)
            await client.SendAsync(Encoding.Latin1.GetBytes(send), Cancelled);
        return client;
    }

    /// <summary>What comes until the server ends the connection.</summary>
    private static async Task<byte[]> ReadToEndAsync(Socket client)
    {
        await using var stream = new NetworkStream(client);
        var all = new MemoryStream();
        await stream.CopyToAsync(all, Cancelled).WaitAsync(s_guard, Cancelled);
        return all.ToArray();
    }

    private static async Task<string> ReadOnceAsync(Socket client)
    {
        var buffer = new byte[4096];
        int length = await client.ReceiveAsync(buffer, Cancelled).AsTask().WaitAsync(s_guard, Cancelled);
        return Encoding.Latin1.GetString(buffer, 0, length);
    }

    private static async Task UntilAsync(Func<bool> isSo)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Cancelled);
        late.CancelAfter(s_guard);
        while (!isSo())
            await Task.Delay(10, late.Token);
    }

    // ---- Stopping -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_that_runs_is_answered_before_the_server_stops()
    {
        TaskCompletionSource begun = new(), mayEnd = new();
        await using HttpServer server = Started(new Router().Map(Verb.Get, "/", async exchange =>
        {
            begun.SetResult();
            await mayEnd.Task;
            exchange.Response.Send("text/plain"u8, "done"u8);
        }));
        using Socket client = await ConnectAsync(server, "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        await begun.Task.WaitAsync(s_guard, Cancelled);
        Task stopping = server.StopAsync(Cancelled);
        await Task.Delay(100, Cancelled);
        Assert.False(stopping.IsCompleted);
        mayEnd.SetResult();
        string answer = Encoding.Latin1.GetString(await ReadToEndAsync(client));
        Assert.Contains("Connection: close\r\n", answer);
        Assert.EndsWith("\r\n\r\ndone", answer);
        await stopping.WaitAsync(s_guard, Cancelled);
        Assert.Equal(0, server.ConnectionCount);
    }

    [Fact]
    public async Task A_connection_that_waits_does_not_hold_the_server()
    {
        await using HttpServer server = Started(s_router, static o => o.ShutdownTimeout = s_guard);
        using Socket client = await ConnectAsync(server, Hello);
        Assert.EndsWith("hello", await ReadOnceAsync(client));
        Task stopping = server.StopAsync(Cancelled);
        Assert.Empty(await ReadToEndAsync(client)); // ended, and not reset
        client.Dispose();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        await Assert.ThrowsAsync<SocketException>(() => ConnectAsync(server));
    }

    [Fact]
    public async Task What_does_not_end_in_time_is_cut()
    {
        var begun = new TaskCompletionSource();
        await using HttpServer server = Started(new Router().Map(Verb.Get, "/", _ =>
        {
            begun.SetResult();
            return new ValueTask(new TaskCompletionSource().Task);
        }),
            static o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(100));
        using Socket client = await ConnectAsync(server, "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        await begun.Task.WaitAsync(s_guard, Cancelled); // before that, the connection waits for a request, and just ends
        await server.StopAsync(Cancelled).WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        await Assert.ThrowsAnyAsync<IOException>(() => ReadToEndAsync(client));
    }

    /// <summary>It is told to stop by some threads while another starts it: it does stop, however far that one was, and then it listens no more. Nobody has it start again.</summary>
    [Fact]
    public async Task A_server_that_starts_may_be_told_to_stop()
    {
        int served = 0;
        for (int i = 0; i < 40; i++)
        {
            string name = Guid.NewGuid().ToString("N");
            await using HttpServer server = NewBuilder(new Router().Map(Verb.Get, "/hello", exchange => exchange.Response.Text(name))).Build();
            using var all = new Barrier(4);
            Task<bool> starting = Task.Run(() =>
            {
                all.SignalAndWait(s_guard);
                try
                {
                    server.Start();
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false; // it was told before
                }
            }, Cancelled);
            Task[] stopping = [.. Enumerable.Range(0, 3).Select(stopper => Task.Run(() =>
            {
                all.SignalAndWait(s_guard);
                Thread.SpinWait(i * stopper * 1000);
                return server.StopAsync(Cancelled);
            }, Cancelled))];
            served += await starting.WaitAsync(s_guard, Cancelled) ? 1 : 0;
            await Task.WhenAll(stopping).WaitAsync(s_guard, Cancelled);
            Assert.Throws<InvalidOperationException>(server.Start);
            if (server.Addresses.Count > 0)
                Assert.DoesNotContain(name, await AnswerAsync(server), StringComparison.Ordinal);
        }

        TestContext.Current.SendDiagnosticMessage($"{served} of 40 had started");

        static async Task<string> AnswerAsync(HttpServer server) // of another process, which may have the port by now
        {
            try
            {
                using Socket client = await ConnectAsync(server, Hello);
                return await ReadOnceAsync(client);
            }
            catch (SocketException)
            {
                return "";
            }
        }
    }

    /// <summary>It would hold the server for as long as it may take to stop.</summary>
    [Fact]
    public async Task An_open_WebSocket_is_told_that_the_server_stops()
    {
        await using HttpServer server = Started(new Router().Map(Verb.Get, "/", static async exchange =>
        {
            using WebSocketLink socket = exchange.AcceptWebSocket();
            do
            {
                while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                    socket.Write(kind, message);
            }
            while (await socket.WaitAsync());
        }));
        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://{server.Addresses[0]}/"), Cancelled);
        Task stopping = server.StopAsync(Cancelled);
        WebSocketReceiveResult last = await client.ReceiveAsync(new byte[16], Cancelled).WaitAsync(s_guard, Cancelled);
        Assert.Equal((WebSocketMessageType.Close, WebSocketCloseStatus.EndpointUnavailable), (last.MessageType, last.CloseStatus!.Value));
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Cancelled);
        await stopping.WaitAsync(TimeSpan.FromSeconds(8), Cancelled);
    }

    // ---- Connections ----------------------------------------------------------------------------------------

    [Fact]
    public async Task One_connection_too_many_is_closed_and_the_next_has_its_place()
    {
        await using HttpServer server = Started(s_router, static o => o.Limits.MaxConcurrentConnections = 1);
        using Socket first = await ConnectAsync(server, Hello);
        Assert.EndsWith("hello", await ReadOnceAsync(first));
        using (Socket second = await ConnectAsync(server))
            Assert.Empty(await ReadToEndAsync(second));
        first.Dispose();
        await UntilAsync(() => server.ConnectionCount == 0);
        using Socket third = await ServedAsync(server);
    }

    /// <summary>An address that has all that it may leaves places to the others, and has one again once a connection of its own has ended.</summary>
    [Fact]
    public async Task One_address_does_not_take_all_the_places()
    {
        await using HttpServer server = Started(s_router, static o => (o.Limits.MaxConcurrentConnections, o.Limits.MaxConcurrentConnectionsPerAddress) = (10, 2));
        using Socket first = await FromAsync(server, "127.0.0.1"), second = await FromAsync(server, "127.0.0.1");
        Assert.EndsWith("hello", await ReadOnceAsync(first));
        Assert.EndsWith("hello", await ReadOnceAsync(second));
        using (Socket third = await FromAsync(server, "127.0.0.1"))
            await IsRefusedAsync(third);
        using Socket other = await FromAsync(server, "127.0.0.2");
        Assert.EndsWith("hello", await ReadOnceAsync(other));
        first.Dispose();
        await UntilAsync(() => server.ConnectionCount == 2);
        using Socket again = await ServedAsync(server);
    }

    /// <summary>Unless it is told otherwise, a quarter of them is for the others.</summary>
    [Theory]
    [InlineData(null, 6)]
    [InlineData(8, 8)]
    [InlineData(100, 8)]
    public async Task One_address_has_three_quarters_of_the_places_unless_told_otherwise(int? told, int most)
    {
        await using HttpServer server = Started(s_router, o => (o.Limits.MaxConcurrentConnections, o.Limits.MaxConcurrentConnectionsPerAddress) = (8, told));
        var clients = new List<Socket>();
        try
        {
            for (int i = 0; i < most; i++)
            {
                clients.Add(await FromAsync(server, "127.0.0.1"));
                Assert.EndsWith("hello", await ReadOnceAsync(clients[i]));
            }

            clients.Add(await FromAsync(server, "127.0.0.1"));
            await IsRefusedAsync(clients[^1]);
        }
        finally
        {
            foreach (Socket client in clients)
                client.Dispose();
        }
    }

    /// <summary>A proxy has the connections of all its clients, and says whom each request is of.</summary>
    [Fact]
    public async Task A_proxy_that_is_trusted_has_as_many_as_there_are()
    {
        var clients = new ConcurrentQueue<string>();
        await using HttpServer server = Started(s_router, o =>
        {
            (o.Limits.MaxConcurrentConnections, o.Limits.MaxConcurrentConnectionsPerAddress) = (10, 1);
            o.TrustedProxies = [IPNetwork.Parse("127.0.0.2/32")];
            o.Served = (exchange, _) => clients.Enqueue(exchange.Client!.ToString());
        });
        var all = new List<Socket>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                all.Add(await FromAsync(server, "127.0.0.2", Hello.Replace("\r\n\r\n", $"\r\nX-Forwarded-For: 198.51.100.{i}\r\n\r\n", StringComparison.Ordinal)));
                Assert.EndsWith("hello", await ReadOnceAsync(all[i]));
            }

            Assert.Equal(["198.51.100.0:0", "198.51.100.1:0", "198.51.100.2:0"], clients);
            using Socket alone = await FromAsync(server, "127.0.0.1"), another = await FromAsync(server, "127.0.0.1");
            await IsRefusedAsync(another);
        }
        finally
        {
            all.ForEach(static s => s.Dispose());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void An_address_may_have_one_at_the_least(int most) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => HttpServer.CreateBuilder().Configure(o => o.Limits.MaxConcurrentConnectionsPerAddress = most));

    /// <summary>It is closed, or reset when what it asked had come by then: it hears nothing either way.</summary>
    private static async Task IsRefusedAsync(Socket client)
    {
        try
        {
            Assert.Equal(0, await client.ReceiveAsync(new byte[1], Cancelled).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancelled));
        }
        catch (SocketException e)
        {
            Assert.True(e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted, $"{e.SocketErrorCode}"); // as Windows says it, when something was sent
        }
    }

    /// <summary>One that has the place of another, which is given back a little after that one is not counted any more.</summary>
    private static async Task<Socket> ServedAsync(HttpServer server)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Cancelled);
        late.CancelAfter(s_guard);
        while (true)
        {
            Socket client = await FromAsync(server, "127.0.0.1");
            try
            {
                if ((await ReadOnceAsync(client)).EndsWith("hello", StringComparison.Ordinal))
                    return client;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
            }

            client.Dispose();
            await Task.Delay(5, late.Token);
        }
    }

    /// <summary>A client that asks for a word at once, from an address of this machine.</summary>
    private static async Task<Socket> FromAsync(HttpServer server, string address, string request = Hello)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        client.Bind(new IPEndPoint(IPAddress.Parse(address), 0));
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        try
        {
            await client.SendAsync(Encoding.ASCII.GetBytes(request), Cancelled);
        }
        catch (SocketException)
        {
            // It is refused already
        }

        return client;
    }

    /// <summary>Those that are open, those that are refused, and those that are cut, are counted; and each request knows where its client is.</summary>
    [Fact]
    public async Task Connections_are_counted_and_their_clients_known()
    {
        long open = 0, refused = 0;
        string port = "";
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument is { Meter.Name: "Evariops.Http", Name: "evariops.http.refused_connections" })
                listener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) => _ = tags[0] is { Key: "reason", Value: "address" } ? Interlocked.Add(ref refused, count) : Interlocked.Add(ref open, count));
        listener.Start();
        await using HttpServer server = Started(s_router, o =>
        {
            (o.Limits.MaxConcurrentConnections, o.Limits.MaxConcurrentConnectionsPerAddress) = (10, 1);
            o.Served = (exchange, _) => port = exchange.Client!.ToString();
        });
        using Socket first = await ConnectAsync(server, Hello);
        Assert.EndsWith("hello", await ReadOnceAsync(first));
        Assert.Equal(first.LocalEndPoint!.ToString(), port);
        using Socket second = await ConnectAsync(server);
        await IsRefusedAsync(second);
        await UntilAsync(() => Interlocked.Read(ref refused) >= 1);
    }

    /// <summary>What is written to a client that does not read waits in few places: the kernel would take some megabytes of it, for each.</summary>
    [Fact]
    public async Task Little_is_written_to_a_client_that_does_not_read()
    {
        long written = 0;
        await using HttpServer server = Started(new Router().Map(Verb.Get, "/endless", async exchange =>
        {
            exchange.Response.Start("text/plain"u8, -1);
            while (true)
            {
                await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[16 * 1024]));
                Interlocked.Add(ref written, 16 * 1024);
            }
        }));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await client.SendAsync("GET /endless HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(), Cancelled);
        await UntilAsync(() => Interlocked.Read(ref written) > 0);
        for (long before = -1; before != Interlocked.Read(ref written);)
        {
            before = Interlocked.Read(ref written);
            await Task.Delay(200, Cancelled);
        }

        Assert.InRange(written, 16 * 1024, 768 * 1024);
    }

    /// <summary>A process that has little memory has few connections, unless it is told otherwise.</summary>
    [Fact]
    public void The_connections_have_a_bound_by_the_memory_that_there_is() =>
        Assert.Equal(Math.Max(1024, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (512 * 1024)), new HttpServerOptions().Limits.MaxConcurrentConnections);

    [Fact]
    public async Task A_client_that_resets_its_connection_is_no_failure()
    {
        var told = new Logbook();
        await using HttpServer server = Started(s_router, log: told);
        foreach (string sent in new[] { "", "GET /hel", Hello, "POST /length HTTP/1.1\r\nHost: a\r\nContent-Length: 1000\r\n\r\nabc" })
        {
            Socket client = await ConnectAsync(server, sent);
            await UntilAsync(() => server.ConnectionCount == 1);
            client.Close(0);
            await UntilAsync(() => server.ConnectionCount == 0);
        }

        Assert.Empty(told.Failures);
    }

    [Fact]
    public async Task A_handler_that_fails_once_its_response_began_is_told_and_the_response_has_no_end()
    {
        var lines = new Logbook();
        await using HttpServer server = Started(s_router, log: lines);
        using Socket client = await ConnectAsync(server, "GET /fails HTTP/1.1\r\nHost: a\r\n\r\n");
        Logbook.Line told = await lines.WaitAsync(10);
        Assert.IsType<NotSupportedException>(told.Exception);
        Assert.Equal(("GET", "/fails", client.LocalEndPoint!.ToString()), (told.Of["Method"], told.Of["Path"], told.Of["Client"]));
        Assert.Contains("had begun", told.Message, StringComparison.Ordinal);
        string answer = Encoding.Latin1.GetString(await ReadToEndAsync(client));
        Assert.EndsWith("5\r\nbegun\r\n", answer); // and not the last chunk, of no byte
    }

    /// <summary>Each handler blocks until the other request has come: on one thread that serves both, neither would end.</summary>
    [Fact]
    public async Task Handlers_that_may_block_do_not_keep_the_others_waiting()
    {
        const int Requests = 4;
        using var all = new CountdownEvent(Requests);
        await using HttpServer server = Started(new Router().Map(Verb.Get, "/", exchange =>
        {
            all.Signal();
            exchange.Response.SendStatus(all.Wait(s_guard) ? 200 : 503);
            return default;
        }), static o => o.HandlersMayBlock = true);
        string[] answers = await Task.WhenAll(Enumerable.Range(0, Requests).Select(async _ =>
        {
            using Socket client = await ConnectAsync(server, "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
            return await ReadOnceAsync(client);
        }));
        Assert.All(answers, static a => Assert.StartsWith("HTTP/1.1 200 ", a));
    }

    [Fact]
    public async Task Many_connections_are_served_at_once()
    {
        const int Connections = 200, Requests = 20;
        await using HttpServer server = Started(s_router);
        await Task.WhenAll(Enumerable.Range(0, Connections).Select(async _ =>
        {
            using Socket client = await ConnectAsync(server);
            for (int i = 0; i < Requests; i++)
            {
                await client.SendAsync(Encoding.Latin1.GetBytes(Hello), Cancelled);
                Assert.EndsWith("\r\n\r\nhello", await ReadOnceAsync(client));
            }
        }));
        await UntilAsync(() => server.ConnectionCount == 0);
    }

    // ---- Bodies ---------------------------------------------------------------------------------------------

    /// <summary>More than the server holds of a connection before it stops receiving: it goes on once the handler has seen what came.</summary>
    [Fact]
    public async Task A_body_larger_than_the_bounds_comes_whole()
    {
        await using HttpServer server = Started(s_router);
        using Socket client = await ConnectAsync(server, $"POST /length HTTP/1.1\r\nHost: a\r\nContent-Length: {s_large.Length}\r\n\r\n");
        await client.SendAsync(s_large, Cancelled).AsTask().WaitAsync(s_guard, Cancelled);
        Assert.EndsWith($"\r\n\r\n{s_large.Length}", await ReadOnceAsync(client));
    }

    [Fact]
    public async Task A_client_that_is_slow_to_read_gets_every_byte()
    {
        await using HttpServer server = Started(s_router);
        using Socket client = await ConnectAsync(server, "GET /large HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        await Task.Delay(200, Cancelled); // the server has filled all that lies between them, and waits
        byte[] all = await ReadToEndAsync(client);
        Assert.True(all.AsSpan(all.AsSpan().IndexOf("\r\n\r\n"u8) + 4).SequenceEqual(s_large));
    }

    /// <summary>The client sends all of it before it reads: a connection closed on what it still sends would be reset, and the answer lost.</summary>
    [Fact]
    public async Task A_client_whose_body_is_refused_reads_why()
    {
        await using HttpServer server = Started(s_router);
        using Socket client = await ConnectAsync(server, $"POST /small HTTP/1.1\r\nHost: a\r\nContent-Length: {s_large.Length}\r\n\r\n");
        await client.SendAsync(s_large, Cancelled).AsTask().WaitAsync(s_guard, Cancelled);
        Assert.StartsWith("HTTP/1.1 413 ", Encoding.Latin1.GetString(await ReadToEndAsync(client)));
    }

    // ---- Listening ------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_address_that_is_taken_is_told_at_once()
    {
        await using HttpServer server = Started(s_router);
        await using HttpServer other = NewBuilder(s_router).Listen($"http://{server.Addresses[0]}").Build();
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(other.Start).SocketErrorCode);
        Assert.Empty(other.Addresses);
    }

    [Fact]
    public async Task Any_address_of_IPv6_takes_IPv4_too()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "No IPv6 here.");
        await using HttpServer server = HttpServer.CreateBuilder().Listen("http://*:0").UseRouter(s_router).Configure(o => o.Transport = _transport).Build();
        server.Start();
        using var client = new HttpClient();
        Assert.Equal("hello", await client.GetStringAsync($"http://127.0.0.1:{server.Addresses[0].Port}/hello", Cancelled));
        Assert.Equal("hello", await client.GetStringAsync($"http://[::1]:{server.Addresses[0].Port}/hello", Cancelled));
    }

    [Fact]
    public async Task It_runs_until_it_is_asked_to_stop()
    {
        await using HttpServer server = NewBuilder(s_router).Build();
        using var stop = new CancellationTokenSource();
        Task running = server.RunAsync(stop.Token);
        using Socket client = await ConnectAsync(server, Hello);
        Assert.EndsWith("hello", await ReadOnceAsync(client));
        client.Dispose();
        Assert.False(running.IsCompleted);
        stop.Cancel();
        await running.WaitAsync(s_guard, Cancelled);
    }
}
