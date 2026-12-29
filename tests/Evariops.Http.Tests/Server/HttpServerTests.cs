using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Evariops.Http.Tests.Server;

/// <summary>What the server does of its connections: how many, how they end, and what a client does to them. Each test has a server of its own.</summary>
public sealed class HttpServerTests
{
    private const string Hello = "GET /hello HTTP/1.1\r\nHost: a\r\n\r\n";
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/hello", static exchange =>
        {
            exchange.Respond("text/plain"u8, "hello"u8);
            return default;
        })
        .Map(Verb.Post, "/length", static async exchange =>
        {
            ReadOnlySequence<byte> body = await exchange.ReadWholeAsync(16 * 1024 * 1024);
            exchange.RespondNumber(body.Length);
        })
        .Map(Verb.Post, "/small", static async exchange =>
        {
            ReadOnlySequence<byte> body = await exchange.ReadWholeAsync(1024);
            exchange.RespondNumber(body.Length);
        })
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Respond("application/octet-stream"u8, s_large);
            return default;
        })
        .Map(Verb.Get, "/fails", static async exchange =>
        {
            exchange.Start("text/plain"u8, -1);
            await exchange.WriteAsync(new ReadOnlySequence<byte>("begun"u8.ToArray()));
            throw new NotSupportedException("on purpose");
        });

    private static readonly byte[] s_large = MakeBytes(8 * 1024 * 1024);

    private static byte[] MakeBytes(int length)
    {
        var bytes = new byte[length];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    private static HttpServer Started(Router router, HttpServerOptions? options = null)
    {
        HttpServer server = new HttpServer(router, options).Listen(new IPEndPoint(IPAddress.Loopback, 0));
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
            exchange.Respond("text/plain"u8, "done"u8);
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
        await using HttpServer server = Started(s_router, new HttpServerOptions { StopTimeout = s_guard });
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
        await using HttpServer server = Started(new Router().Map(Verb.Get, "/", static _ => new ValueTask(new TaskCompletionSource().Task)),
            new HttpServerOptions { StopTimeout = TimeSpan.FromMilliseconds(100) });
        using Socket client = await ConnectAsync(server, "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        await UntilAsync(() => server.ConnectionCount == 1);
        await server.StopAsync(Cancelled).WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        await Assert.ThrowsAnyAsync<IOException>(() => ReadToEndAsync(client));
    }

    // ---- Connections ----------------------------------------------------------------------------------------

    [Fact]
    public async Task One_connection_too_many_is_closed_and_the_next_has_its_place()
    {
        await using HttpServer server = Started(s_router, new HttpServerOptions { MaxConnections = 1 });
        using Socket first = await ConnectAsync(server, Hello);
        Assert.EndsWith("hello", await ReadOnceAsync(first));
        using (Socket second = await ConnectAsync(server))
            Assert.Empty(await ReadToEndAsync(second));
        first.Dispose();
        await UntilAsync(() => server.ConnectionCount == 0);
        await Task.Delay(50, Cancelled); // its place is given back right after
        using Socket third = await ConnectAsync(server, Hello);
        Assert.EndsWith("hello", await ReadOnceAsync(third));
    }

    [Fact]
    public async Task A_client_that_resets_its_connection_is_no_failure()
    {
        var failures = new List<Exception>();
        await using HttpServer server = Started(s_router, new HttpServerOptions { Failed = e => { lock (failures) failures.Add(e); } });
        foreach (string sent in new[] { "", "GET /hel", Hello, "POST /length HTTP/1.1\r\nHost: a\r\nContent-Length: 1000\r\n\r\nabc" })
        {
            Socket client = await ConnectAsync(server, sent);
            await UntilAsync(() => server.ConnectionCount == 1);
            client.Close(0);
            await UntilAsync(() => server.ConnectionCount == 0);
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task A_handler_that_fails_once_its_response_began_is_told_and_the_response_has_no_end()
    {
        var failure = new TaskCompletionSource<Exception>();
        await using HttpServer server = Started(s_router, new HttpServerOptions { Failed = failure.SetResult });
        using Socket client = await ConnectAsync(server, "GET /fails HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.IsType<NotSupportedException>(await failure.Task.WaitAsync(s_guard, Cancelled));
        string answer = Encoding.Latin1.GetString(await ReadToEndAsync(client));
        Assert.EndsWith("5\r\nbegun\r\n", answer); // and not the last chunk, of no byte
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
        await using HttpServer other = new HttpServer(s_router).Listen(new IPEndPoint(IPAddress.Loopback, 0)).Listen(server.Addresses[0]);
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(other.Start).SocketErrorCode);
        Assert.Empty(other.Addresses);
    }

    [Fact]
    public async Task Any_address_of_IPv6_takes_IPv4_too()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "No IPv6 here.");
        await using HttpServer server = new HttpServer(s_router).Listen(new IPEndPoint(IPAddress.IPv6Any, 0));
        server.Start();
        using var client = new HttpClient();
        Assert.Equal("hello", await client.GetStringAsync($"http://127.0.0.1:{server.Addresses[0].Port}/hello", Cancelled));
        Assert.Equal("hello", await client.GetStringAsync($"http://[::1]:{server.Addresses[0].Port}/hello", Cancelled));
    }

    [Fact]
    public async Task It_runs_until_it_is_asked_to_stop()
    {
        await using HttpServer server = new HttpServer(s_router).Listen(new IPEndPoint(IPAddress.Loopback, 0));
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
