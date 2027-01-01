using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Tests;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Tls;

namespace Evariops.Http.Resilience;

public sealed class CrowdsOnRings() : Crowds(HttpTransport.Rings);

public sealed class CrowdsOnSockets() : Crowds(HttpTransport.Sockets);

/// <summary>Many clients at once, most of them slow, broken or hostile: the server forgets each of them, tells of no failure, and serves the others meanwhile.</summary>
[Collection(nameof(Alone))]
public abstract class Crowds : IAsyncLifetime
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(30);
    private static readonly byte[] s_large = new byte[300_000];

    private readonly TestIdentity _identity = new();
    private readonly Logbook _failures = new();
    private readonly HttpServer _server;
    private readonly long _held = HeldBytes.Now;
    private volatile TaskCompletionSource _all = new();

    protected Crowds(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        Router router = new Router()
            .Map(Verb.Get, "/hello", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/large", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, s_large);
                return default;
            })
            .Map(Verb.Get, "/later", static async exchange =>
            {
                await Task.Delay(20);
                exchange.Response.Send("text/plain"u8, "later"u8);
            })
            .Map(Verb.Get, "/pieces", static async exchange =>
            {
                exchange.Response.Start("text/plain"u8, -1);
                for (int i = 0; i < 20; i++)
                {
                    await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[10_000]));
                    await Task.Yield();
                }
            })
            .Map(Verb.Post, "/unread", async exchange =>
            {
                await _all.Task;
                exchange.Response.Send("text/plain"u8, "enough"u8);
            })
            .Map(Verb.Post, "/length", static async exchange =>
            {
                await exchange.Request.ReadWholeAsync(1_000_000);
                byte[] body = exchange.Request.Body.ToArray();
                exchange.Response.Number(body.Length);
            });
        _server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").ListenHttp2("http://127.0.0.1:0").Listen("https://127.0.0.1:0").UseRouter(router).UseUsual(_identity.ToCertificate()).UseLogger(_failures).Configure(o => o.Transport = transport).Build();
        _server.Start();
    }

    public ValueTask InitializeAsync() => default;

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await _server.DisposeAsync();
        _identity.Dispose();
    }

    private const int Clear = 0, Http2 = 1, Tls = 2;

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private async Task<Socket> ConnectAsync(int endpoint = Clear)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        if (OperatingSystem.IsWindows())
            client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseUnicastPort, true); // else each has a port of its own among 16,000, for minutes after it is over
        await client.ConnectAsync(_server.Addresses[endpoint], Cancelled);
        return client;
    }

    /// <summary>A client like any other gets its response, soon enough.</summary>
    private async Task IsServedAsync()
    {
        using Socket client = await ConnectAsync();
        await client.SendAsync("GET /hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"u8.ToArray(), Cancelled);
        var answer = new MemoryStream();
        await using var stream = new NetworkStream(client);
        await stream.CopyToAsync(answer, Cancelled).WaitAsync(TimeSpan.FromSeconds(5), Cancelled);
        Assert.EndsWith("\r\n\r\nhello", Encoding.Latin1.GetString(answer.ToArray()));
    }

    /// <summary>Everybody left: the server has forgotten them all, and nothing went wrong.</summary>
    private async Task IsQuietAsync()
    {
        long end = Environment.TickCount64 + (long)s_guard.TotalMilliseconds;
        while (_server.ConnectionCount > 0 && Environment.TickCount64 < end)
            await Task.Delay(10, Cancelled);
        Assert.Equal(0, _server.ConnectionCount);
        Assert.Equal(_held, HeldBytes.Now); // nothing of them is counted any more
        Assert.True(_failures.Failures is [], _failures.Failures.FirstOrDefault()?.ToString());
        await IsServedAsync();
    }

    private static async Task ManyAsync(int count, int atOnce, Func<int, Task> client)
    {
        int next = -1;
        await Task.WhenAll(Enumerable.Range(0, atOnce).Select(async _ =>
        {
            for (int i = Interlocked.Increment(ref next); i < count; i = Interlocked.Increment(ref next))
                await client(i);
        })).WaitAsync(s_guard, Cancelled);
    }

    /// <summary>
    /// A client has a few seconds to read its last response, while it still sends. What it sent before is nothing to anyone by then: others that come meanwhile are served in the same memory.
    /// </summary>
    [Fact]
    public async Task What_was_sent_and_not_read_is_forgotten_with_the_last_response()
    {
        const int Clients = 256, Sent = 50_000; // each less than what makes the server receive no more
        byte[] request = [.. "POST /unread HTTP/1.1\r\nHost: a\r\nConnection: close\r\nContent-Length: 1000000\r\n\r\n"u8, .. new byte[Sent]], answer = new byte[4096];
        var clients = new List<Socket>();
        try
        {
            long before = GC.GetTotalMemory(forceFullCollection: true);
            long[] held = new long[3];
            for (int crowd = 0; crowd < held.Length; crowd++)
            {
                _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
                for (int i = 0; i < Clients; i++)
                {
                    Socket client = await ConnectAsync();
                    clients.Add(client);
                    for (int at = 0; at < request.Length;)
                        at += await client.SendAsync(request.AsMemory(at), Cancelled).AsTask().WaitAsync(s_guard, Cancelled);
                }

                await Task.Delay(100, Cancelled); // the server has received it all
                held[crowd] = GC.GetTotalMemory(forceFullCollection: true) - before;
                _all.SetResult();
                foreach (Socket client in clients[^Clients..])
                    Assert.True(await client.ReceiveAsync(answer, Cancelled).AsTask().WaitAsync(s_guard, Cancelled) > 0);
            }

            Assert.Equal(Clients * held.Length, _server.ConnectionCount); // they are all waited for
            Assert.True(held[^1] - held[0] < Clients * Sent, $"{string.Join(", ", held.Select(static h => $"{h:N0}"))} bytes"); // and not twice that
        }
        finally
        {
            foreach (Socket client in clients)
                client.Dispose();
        }

        await IsQuietAsync();
    }

    private static byte[] Requests(int endpoint, Random random)
    {
        string[] paths = ["/hello", "/large", "/later", "/pieces", "/none"];
        var all = new List<byte>();
        if (endpoint == Http2)
        {
            all.AddRange(FrameClient.Preface);
            for (int i = 0; i < 5; i++)
                all.AddRange(FrameClient.Get(2 * i + 1, paths[random.Next(paths.Length)]));
            return [.. all];
        }

        for (int i = 0; i < 3; i++)
        {
            all.AddRange(Encoding.Latin1.GetBytes(random.Next(3) switch
            {
                0 => "POST /length HTTP/1.1\r\nHost: a\r\nContent-Length: 5000\r\n\r\n" + new string('a', 5000),
                1 => "POST /length HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n400\r\n" + new string('a', 1024) + "\r\n0\r\n\r\n",
                _ => $"GET {paths[random.Next(paths.Length)]} HTTP/1.1\r\nHost: a\r\n\r\n",
            }));
        }

        return [.. all];
    }

    /// <summary>Clients that leave at any byte of what they send or receive, politely or not.</summary>
    [Theory]
    [InlineData(Clear)]
    [InlineData(Http2)]
    public async Task Clients_that_leave_at_any_moment(int endpoint)
    {
        Task crowd = ManyAsync(1500, 50, async i =>
        {
            var random = new Random(i);
            Socket client = await ConnectAsync(endpoint);
            byte[] requests = Requests(endpoint, random);
            try
            {
                await client.SendAsync(requests.AsMemory(0, random.Next(requests.Length + 1)), Cancelled);
                if (random.Next(2) == 0)
                    await client.ReceiveAsync(new byte[random.Next(1, 100_000)], Cancelled).AsTask().WaitAsync(TimeSpan.FromMilliseconds(random.Next(1, 30)), Cancelled);
            }
            catch (Exception e) when (e is SocketException or TimeoutException)
            {
                // It got nothing yet, or the server refused what was cut
            }

            if (random.Next(2) == 0)
                client.Close(0); // a reset
            else
                client.Dispose();
        });
        for (int i = 0; i < 5; i++)
            await IsServedAsync();
        await crowd;
        await IsQuietAsync();
    }

    /// <summary>Half of a request each, and nothing more: they are cut after 30 seconds, and keep nobody waiting until then.</summary>
    [Fact]
    public async Task Clients_that_never_end_their_request()
    {
        var clients = new ConcurrentBag<Socket>();
        await ManyAsync(1000, 50, async i =>
        {
            Socket client = await ConnectAsync(i % 2);
            clients.Add(client);
            await client.SendAsync(i % 2 == 0 ? "GET /hello HTTP/1.1\r\nHo"u8.ToArray() : FrameClient.Preface[..20], Cancelled);
        });
        for (int i = 0; i < 20; i++)
            await IsServedAsync();
        long end = Environment.TickCount64 + 5000;
        while (_server.ConnectionCount < 1000 && Environment.TickCount64 < end)
            await Task.Delay(5, Cancelled); // the kernel has connected them all, and the server may have some of them still to accept
        Assert.InRange(_server.ConnectionCount, 1000, 1000 + 20);
        foreach (Socket client in clients)
            client.Dispose();
        await IsQuietAsync();
    }

    /// <summary>What comes to a port of TLS is not always TLS, and a handshake is not always ended.</summary>
    [Fact]
    public async Task Handshakes_that_go_wrong()
    {
        byte[] hello = Hello();
        await ManyAsync(600, 30, async i =>
        {
            var random = new Random(i);
            using Socket client = await ConnectAsync(Tls);
            byte[] sent = (i % 4) switch
            {
                0 => "GET /hello HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(),
                1 => hello[..random.Next(1, hello.Length)],
                2 => [.. hello.Select((b, at) => at > 5 && random.Next(20) == 0 ? (byte)random.Next(256) : b)],
                _ => hello,
            };
            try
            {
                await client.SendAsync(sent, Cancelled);
                if (i % 3 == 0)
                    await client.ReceiveAsync(new byte[1000], Cancelled).AsTask().WaitAsync(TimeSpan.FromMilliseconds(20), Cancelled);
            }
            catch (Exception e) when (e is SocketException or TimeoutException)
            {
                // Refused, or it waits for the rest
            }
        });
        await IsQuietAsync();
        await IsServedOverTlsAsync();
    }

    /// <summary>What a client of the server begins with.</summary>
    private byte[] Hello()
    {
        using var client = new OpenSslClient(_identity.CertificateFile);
        client.Shake();
        return client.Take();
    }

    /// <summary>A client over TLS gets its responses, however many it asks for.</summary>
    private async Task IsServedOverTlsAsync(int requests = 1)
    {
        using var client = new HttpClient(OpenSslStream.Handler(_server.Addresses[Tls], _identity.CertificateFile, "http/1.1"));
        for (int i = 0; i < requests; i++)
        {
            Assert.Equal("hello", await client.GetStringAsync($"http://{_server.Addresses[Tls]}/hello", Cancelled));
            Assert.Equal(s_large, await client.GetByteArrayAsync($"http://{_server.Addresses[Tls]}/large", Cancelled));
        }
    }

    /// <summary>Connections over TLS that agree, ask, and leave, while others send records that are none.</summary>
    [Fact]
    public async Task Connections_over_TLS_that_go_well_and_wrong()
    {
        await ManyAsync(200, 20, async i =>
        {
            if (i % 2 == 0)
            {
                await IsServedOverTlsAsync(requests: 3);
                return;
            }

            await using OpenSslStream client = await OpenSslStream.ConnectAsync(_server.Addresses[Tls], _identity.CertificateFile, "http/1.1", Cancelled);
            await client.WriteAsync("GET /pieces HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(), Cancelled);
            await client.SpoilAsync(new Random(i), Cancelled);
            try
            {
                while (await client.ReadAsync(new byte[16 * 1024], Cancelled) > 0)
                {
                }
            }
            catch (IOException)
            {
                // It is told why
            }
        });
        await IsQuietAsync();
    }

    /// <summary>Connections of one request each, as a client without keep-alive makes them.</summary>
    [Fact]
    public async Task Connections_that_come_and_go()
    {
        await ManyAsync(3000, 50, _ => IsServedAsync());
        await IsQuietAsync();
    }

    /// <summary>The server stops while hundreds of clients ask: each response comes whole, or not at all.</summary>
    [Fact]
    public async Task A_stop_among_requests_cuts_no_response()
    {
        int whole = 0, none = 0;
        var does = new string[100]; // each of them, for who wonders what it waits for
        var begun = new TaskCompletionSource();
        Task crowd = Task.WhenAll(Enumerable.Range(0, 100).Select(async i =>
        {
            string path = (i % 3) switch { 0 => "/hello", 1 => "/later", _ => "/large" };
            int length = (i % 3) switch { 0 => 5, 1 => 5, _ => s_large.Length };
            byte[] request = Encoding.Latin1.GetBytes($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");
            var buffer = new byte[500_000];
            try
            {
                does[i] = "connects";
                using Socket client = await ConnectAsync();
                while (true)
                {
                    does[i] = $"asks for {path}";
                    await client.SendAsync(request, Cancelled);
                    int had = 0, end = -1;
                    while (end < 0 || had < end + 4 + length)
                    {
                        does[i] = $"reads {path}, and has {had} bytes";
                        int more;
                        try
                        {
                            more = await client.ReceiveAsync(buffer.AsMemory(had), Cancelled);
                        }
                        catch (SocketException) when (had == 0)
                        {
                            more = 0; // it was closed before the request came
                        }

                        if (more == 0)
                        {
                            Assert.Equal(0, had); // nothing of a response, or all of it
                            Interlocked.Increment(ref none);
                            does[i] = "";
                            return;
                        }

                        had += more;
                        end = buffer.AsSpan(0, had).IndexOf("\r\n\r\n"u8);
                    }

                    Assert.Equal(end + 4 + length, had);
                    if (Interlocked.Increment(ref whole) == 500)
                        begun.TrySetResult();
                }
            }
            catch (SocketException)
            {
                does[i] = "";
                Interlocked.Increment(ref none); // the server listens no more, or had closed
            }
        }));
        await begun.Task.WaitAsync(s_guard, Cancelled);
        await _server.StopAsync(Cancelled).WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        await Task.WhenAny(crowd, Task.Delay(s_guard, Cancelled));
        Assert.True(crowd.IsCompleted, $"{_server.ConnectionCount} connections, and these wait: {string.Join(", ", does.Where(static d => d != "").Distinct())}");
        await crowd;
        Assert.Equal(100, none);
        Assert.Equal(0, _server.ConnectionCount);
        Assert.True(_failures.Failures is [], _failures.Failures.FirstOrDefault()?.ToString());
    }

    /// <summary>Three thousand large responses that nobody takes.</summary>
    [Fact]
    public async Task Clients_that_read_slowly_keep_nobody_waiting()
    {
        var slow = new ConcurrentBag<Socket>();
        await ManyAsync(300, 50, async i =>
        {
            Socket client = await ConnectAsync(i % 2);
            client.ReceiveBufferSize = 4096;
            slow.Add(client);
            byte[] asks = i % 2 == 0 ? Encoding.Latin1.GetBytes(string.Concat(Enumerable.Repeat("GET /large HTTP/1.1\r\nHost: a\r\n\r\n", 10)))
                : [.. FrameClient.Preface, .. Enumerable.Range(0, 10).SelectMany(static n => FrameClient.Get(2 * n + 1, "/large"))];
            await client.SendAsync(asks, Cancelled); // and reads nothing
        });
        for (int i = 0; i < 20; i++)
            await IsServedAsync();
        foreach (Socket client in slow)
            client.Dispose();
        await IsQuietAsync();
    }
}
