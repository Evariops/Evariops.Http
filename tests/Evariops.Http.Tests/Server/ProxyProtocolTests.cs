using System.Net;
using System.Net.Sockets;
using System.Text;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Transport;
using static Evariops.Http.Tests.ProxyHeaderTests;

namespace Evariops.Http.Tests.Server;

/// <summary>Clients that come through a proxy which carries TCP: they are who it says, and nobody says so but the proxies that are trusted. Ours is 127.0.0.2, and stands behind another, 127.0.0.3.</summary>
public abstract class ProxyProtocolTests(HttpTransport transport)
{
    private const string Proxy = "127.0.0.2", Hello = "GET / HTTP/1.1\r\nHost: a\r\n\r\n";
    private const int Refused = 32;

    private readonly Logbook _book = new();

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>Listens to proxies, and to whoever comes by itself.</summary>
    private HttpServer Start(TlsCertificate[]? tls = null, int ofOneAddress = 100, Action<HttpServer>? also = null)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || RingTransport.IsAvailable(), "io_uring is not available here.");
        var server = new HttpServer(new HttpServerOptions
        {
            Transport = transport,
            Logger = _book,
            Cryptography = UnderTest.Cryptography,
            TrustedProxies = [IPNetwork.Parse("127.0.0.2/31")],
            Limits = new() { MaxConcurrentConnections = 100, MaxConcurrentConnectionsPerAddress = ofOneAddress },
        });
        server.MapGet("/", static exchange => exchange.Text($"[{exchange.Client} {(exchange.IsHttps ? "https" : "http")}]"));
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        server.ListenProxyProtocol(any, tls ?? []).Listen(any);
        also?.Invoke(server);
        server.Start();
        return server;
    }

    private static async Task<Socket> FromAsync(HttpServer server, string address, byte[] first, int endpoint = 0)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Bind(new IPEndPoint(IPAddress.Parse(address), 0));
        await client.ConnectAsync(server.Addresses[endpoint], Cancelled);
        if (first.Length > 0)
            await client.SendAsync(first, Cancelled);
        return client;
    }

    /// <summary>What comes at once, or nothing: the server has ended the connection.</summary>
    private static async Task<string> ReadAsync(Socket client)
    {
        var buffer = new byte[4096];
        try
        {
            return Encoding.ASCII.GetString(buffer, 0, await client.ReceiveAsync(buffer, Cancelled).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Cancelled));
        }
        catch (SocketException)
        {
            return "";
        }
    }

    private static async Task<string> AskAsync(HttpServer server, byte[] header, string fields = "", string from = Proxy)
    {
        using Socket client = await FromAsync(server, from, [.. header, .. Encoding.ASCII.GetBytes(Hello.Replace("\r\n\r\n", $"\r\n{fields}\r\n", StringComparison.Ordinal))]);
        string answer = await ReadAsync(client);
        return answer.Length == 0 ? "" : answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
    }

    private static byte[] Line(string client) => Encoding.ASCII.GetBytes($"PROXY TCP4 {IPEndPoint.Parse(client).Address} 10.0.0.9 {IPEndPoint.Parse(client).Port} 443\r\n");

    [Fact]
    public async Task A_client_is_who_the_proxy_says()
    {
        await using HttpServer server = Start();
        Assert.Equal("[198.51.100.7:56324 http]", await AskAsync(server, Line("198.51.100.7:56324")));
        Assert.Equal("[198.51.100.7:56324 http]", await AskAsync(server, Binary(0x21, 0x11, Addresses("198.51.100.7:56324"))));
        Assert.Equal("[[2001:db8::1]:56324 http]", await AskAsync(server, Binary(0x21, 0x21, Addresses("[2001:db8::1]:56324"))));
        Assert.Equal("[198.51.100.7:1 https]", await AskAsync(server, Binary(0x21, 0x11, [.. Addresses("198.51.100.7:1"), 0x20, 0, 5, 1, 0, 0, 0, 0]))); // TLS ended there
    }

    /// <summary>It comes as it may, and the requests that follow are served as any others.</summary>
    [Fact]
    public async Task What_it_says_may_come_byte_after_byte()
    {
        await using HttpServer server = Start();
        foreach (byte[] header in (byte[][])[Line("198.51.100.7:56324"), Binary(0x21, 0x11, Addresses("198.51.100.7:56324"))])
        {
            using Socket client = await FromAsync(server, Proxy, []);
            client.NoDelay = true;
            foreach (byte one in header)
            {
                await client.SendAsync((byte[])[one], Cancelled);
                await Task.Delay(1, Cancelled);
            }

            for (int i = 0; i < 3; i++)
            {
                await client.SendAsync(Encoding.ASCII.GetBytes(Hello), Cancelled);
                Assert.EndsWith("[198.51.100.7:56324 http]", await ReadAsync(client), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>The TLS of the client goes through it, and either version of HTTP within.</summary>
    [Fact]
    public async Task It_carries_the_TLS_of_its_client()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsProfile.Web), "The cryptography below has not all of the profile.");
        using var identity = new TestIdentity(TlsProfile.Web);
        await using HttpServer server = Start([identity.ToCertificate()]);
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, _) => new NetworkStream(await FromAsync(server, Proxy, Binary(0x21, 0x11, Addresses("198.51.100.7:56324"))), ownsSocket: true),
            };
            handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true; // made for this run
            using var client = new HttpClient(handler) { DefaultRequestVersion = version, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
            Assert.Equal("[198.51.100.7:56324 https]", await client.GetStringAsync("https://localhost/", Cancelled));
        }
    }

    /// <summary>Behind what it says, a client in clear begins as it would without it.</summary>
    [Fact]
    public async Task It_carries_either_version_in_clear()
    {
        await using HttpServer server = Start();
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            using var handler = new SocketsHttpHandler { ConnectCallback = async (_, _) => new NetworkStream(await FromAsync(server, Proxy, Line("198.51.100.7:56324")), ownsSocket: true) };
            using var client = new HttpClient(handler) { DefaultRequestVersion = version, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
            Assert.Equal("[198.51.100.7:56324 http]", await client.GetStringAsync("http://localhost/", Cancelled));
        }
    }

    /// <summary>A proxy that carries TCP does not see the requests: what a client says of itself there is not to be believed, whoever carried it.</summary>
    [Fact]
    public async Task A_client_cannot_say_that_it_is_another()
    {
        await using HttpServer server = Start();
        const string Lie = "X-Forwarded-For: 1.1.1.1\r\nX-Forwarded-Proto: https\r\n";
        Assert.Equal("[198.51.100.7:5 http]", await AskAsync(server, Line("198.51.100.7:5"), Lie));
        foreach (byte[] ofNobody in (byte[][])["PROXY UNKNOWN\r\n"u8.ToArray(), Binary(0x21, 0x00), Binary(0x20, 0x00)])
            Assert.Matches(@"^\[127\.0\.0\.2:\d+ http\]$", await AskAsync(server, ofNobody, Lie));
    }

    /// <summary>One of ours that speaks HTTP is before the one that carries TCP: it is believed, as it is without the other.</summary>
    [Fact]
    public async Task A_proxy_may_stand_behind_another()
    {
        await using HttpServer server = Start();
        Assert.Equal("[198.51.100.7:0 https]", await AskAsync(server, Line("127.0.0.3:5"), "X-Forwarded-For: 1.1.1.1, 198.51.100.7\r\nX-Forwarded-Proto: https\r\n"));
        Assert.Equal("[127.0.0.3:5 http]", await AskAsync(server, Line("127.0.0.3:5")));
    }

    [Fact]
    public async Task Nobody_else_comes_that_way()
    {
        await using HttpServer server = Start();
        Assert.Equal("", await AskAsync(server, Line("198.51.100.7:5"), from: "127.0.0.4"));
        Assert.Contains("none of TrustedProxies", (await _book.WaitAsync(Refused)).Message, StringComparison.Ordinal);
        using Socket other = await FromAsync(server, "127.0.0.4", Encoding.ASCII.GetBytes(Hello), endpoint: 1); // the other endpoint is for all
        Assert.Matches(@"\[127\.0\.0\.4:\d+ http\]$", await ReadAsync(other));
        using Socket same = await FromAsync(server, Proxy, [.. Line("198.51.100.7:5"), .. Encoding.ASCII.GetBytes(Hello)], endpoint: 1); // where nobody is to say so, it is no request
        Assert.StartsWith("HTTP/1.1 400 ", await ReadAsync(same), StringComparison.Ordinal);
    }

    /// <summary>It is not guessed whether a proxy says something: one that was not told to do so is closed, without a word, and the log says why.</summary>
    [Fact]
    public async Task A_proxy_that_says_nothing_is_not_served()
    {
        await using HttpServer server = Start();
        Assert.Equal("", await AskAsync(server, []));
        Logbook.Line line = await _book.WaitAsync(Refused);
        Assert.Contains("does not begin with it", line.Message, StringComparison.Ordinal);
        Assert.Contains(Proxy, line.Message, StringComparison.Ordinal);
        (await FromAsync(server, Proxy, "PROXY TC"u8.ToArray())).Dispose(); // that one has left
        (await FromAsync(server, Proxy, [])).Dispose();
        for (int i = 0; server.ConnectionCount > 0; i++)
        {
            Assert.InRange(i, 0, 1000);
            await Task.Delay(10, Cancelled);
        }

        Assert.Single(_book.Named(Refused));
        Assert.Empty(_book.Failures);
    }

    /// <summary>As HAProxy does several times a second, to know whether the server is there. By the time that one is accepted, nobody knows any more where it came from.</summary>
    [Fact]
    public async Task A_proxy_that_comes_and_goes_is_nothing_to_tell_of()
    {
        await using HttpServer server = Start();
        for (int i = 0; i < 100; i++)
        {
            Socket check = await FromAsync(server, Proxy, []);
            check.LingerState = new LingerOption(true, 0); // it is reset
            check.Dispose();
        }

        Assert.Equal("[198.51.100.7:5 http]", await AskAsync(server, Line("198.51.100.7:5"))); // all those before it were accepted
        Assert.Empty(_book.Named(Refused));
    }

    /// <summary>Those of one client are counted together, though they all come from the proxy; and those that the proxy opens for itself are not counted.</summary>
    [Fact]
    public async Task The_connections_of_a_client_are_counted()
    {
        await using HttpServer server = Start(ofOneAddress: 2);
        byte[] hello = Encoding.ASCII.GetBytes(Hello);
        Task<Socket> Ask(byte[] header) => FromAsync(server, Proxy, [.. header, .. hello]);
        using Socket first = await Ask(Line("198.51.100.7:1")), second = await Ask(Binary(0x21, 0x11, Addresses("198.51.100.7:2")));
        Assert.EndsWith("[198.51.100.7:1 http]", await ReadAsync(first), StringComparison.Ordinal);
        Assert.EndsWith("[198.51.100.7:2 http]", await ReadAsync(second), StringComparison.Ordinal);
        using (Socket third = await Ask(Line("198.51.100.7:3")))
            Assert.Equal("", await ReadAsync(third));
        Assert.Contains("198.51.100.7:3", (await _book.WaitAsync(Refused)).Message, StringComparison.Ordinal);
        using Socket other = await Ask(Line("198.51.100.8:1"));
        Assert.EndsWith("[198.51.100.8:1 http]", await ReadAsync(other), StringComparison.Ordinal);
        var own = new List<Socket>();
        for (int i = 0; i < 4; i++)
        {
            own.Add(await Ask(Binary(0x20, 0x00)));
            Assert.Contains("[127.0.0.2:", await ReadAsync(own[i]), StringComparison.Ordinal);
        }

        own.ForEach(static one => one.Dispose());
        first.Dispose();
        for (int i = 0; ; i++)
        {
            using Socket again = await Ask(Line("198.51.100.7:4")); // once its place is given back
            if ((await ReadAsync(again)).EndsWith("[198.51.100.7:4 http]", StringComparison.Ordinal))
                break;
            Assert.InRange(i, 0, 500);
            await Task.Delay(10, Cancelled);
        }
    }

    /// <summary>One from which nothing has come is not waited for.</summary>
    [Fact]
    public async Task A_server_that_stops_does_not_wait_for_a_silent_proxy()
    {
        HttpServer server = Start();
        using Socket silent = await FromAsync(server, Proxy, []);
        for (int i = 0; server.ConnectionCount == 0; i++)
        {
            Assert.InRange(i, 0, 1000);
            await Task.Delay(10, Cancelled);
        }

        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        Assert.Equal("", await ReadAsync(silent));
    }

    [Fact]
    public async Task The_log_says_where_it_is_spoken()
    {
        await using HttpServer server = Start();
        Assert.Equal(["HTTP/1.1, HTTP/2, PROXY protocol", "HTTP/1.1, HTTP/2"], _book.Lines.Where(static l => l.Of.ContainsKey("Protocols")).Select(static l => (string)l.Of["Protocols"]!));
    }

    /// <summary>HTTP/3 does not come over TCP: it is beside the endpoints that clients reach themselves, and there alone.</summary>
    [Fact]
    public async Task HTTP3_is_not_beside_it()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsProfile.Web), "The cryptography below has not all of the profile.");
        using var identity = new TestIdentity(TlsProfile.Web);
        TlsCertificate certificate = identity.ToCertificate();
        Assert.Throws<InvalidOperationException>(() => Start([certificate], also: static server => server.UseHttp3()));
        await using HttpServer server = Start([certificate], also: server => server.Listen(new IPEndPoint(IPAddress.Loopback, 0), certificate).UseHttp3());
        Assert.Equal(4, server.Addresses.Count);
        Assert.Equal(server.Addresses[2].Port, server.Addresses[3].Port);
    }

    /// <summary>A connection as a server has it, whose seconds pass as the test says.</summary>
    private sealed class InMemory(WireInMemory wire) : ByteConnection(wire.Input, default)
    {
        public string? Cause { get; private set; }

        protected override System.IO.Pipelines.IDuplexPipe Transport => wire;

        protected override IPEndPoint? Peer => null;

        public override Task EndAsync() => Task.CompletedTask;

        protected override ValueTask DropAsync() => throw new NotSupportedException();

        protected internal override void Abort(string reason)
        {
            Cause = reason;
            wire.Input.CancelPendingRead();
        }
    }

    /// <summary>A silent one has the time of a connection without a request, which it is; one that has begun to say it has that of a head.</summary>
    [Theory]
    [InlineData("", 130, false)]
    [InlineData("PROXY TCP4 198.51", 30, true)]
    public async Task What_it_says_is_not_waited_for_for_ever(string some, int seconds, bool isCut)
    {
        var wire = new WireInMemory();
        var connection = new InMemory(wire);
        Task<ProxyHeader.Answer> reading = connection.ReadProxyHeaderAsync().AsTask();
        if (some.Length > 0)
            await wire.SendAsync(Encoding.ASCII.GetBytes(some));
        for (int i = 0; i < seconds; i++)
            connection.Look();
        Assert.False(reading.IsCompleted);
        connection.Look();
        Assert.Equal(ProxyHeader.Answer.More, await reading.WaitAsync(TimeSpan.FromSeconds(10), Cancelled));
        Assert.Equal(isCut, connection.Cause is not null);
    }

    [Fact]
    public void The_proxies_are_to_be_named()
    {
        var server = new HttpServer();
        Assert.Throws<InvalidOperationException>(() => server.ListenProxyProtocol("http://127.0.0.1:0"));
        Assert.Throws<InvalidOperationException>(() => server.ListenProxyProtocol(new IPEndPoint(IPAddress.Loopback, 0)));
        var told = new HttpServer(new HttpServerOptions { TrustedProxies = [IPNetwork.Parse("10.0.0.0/8")] });
        Assert.Same(told, told.ListenProxyProtocol("http://127.0.0.1:0"));
        Assert.Throws<ArgumentException>(() => told.ListenProxyProtocol("https://127.0.0.1:0"));
    }
}

/// <summary>On io_uring.</summary>
public sealed class ProxyProtocolOnRingsTests() : ProxyProtocolTests(HttpTransport.Rings);

/// <summary>On the sockets of .NET.</summary>
public sealed class ProxyProtocolOnSocketsTests() : ProxyProtocolTests(HttpTransport.Sockets);
