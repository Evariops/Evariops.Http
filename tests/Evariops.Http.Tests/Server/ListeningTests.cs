using System.Net;
using System.Net.Sockets;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Server;

public sealed class ListeningOnRingsTests() : ListeningTests(HttpTransport.Rings);

public sealed class ListeningOnSocketsTests() : ListeningTests(HttpTransport.Sockets);

/// <summary>Where a server listens, by the URLs that it is given, and that it tells its clients where HTTP/3 is.</summary>
public abstract class ListeningTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    private readonly HttpServerOptions _options;

    protected ListeningTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _options = new HttpServerOptions { Transport = transport, Cryptography = UnderTest.Cryptography };
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private HttpServer NewServer() => new HttpServer(_options).MapGet("/hello", static exchange => exchange.Response.Text("hello"u8));

    /// <summary>A port that was free a moment ago, of TCP and of UDP. It is none of those that the system gives, which the other tests get at any moment.</summary>
    private static int FreePort()
    {
        while (true)
        {
            var address = new IPEndPoint(IPAddress.IPv6Any, Random.Shared.Next(15_000, 32_000));
            using Socket tcp = new(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true }, udp = new(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
            try
            {
                tcp.Bind(address);
                udp.Bind(address);
                return address.Port;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
            }
        }
    }

    private static async Task AssertHelloAsync(string at, Version? version = null)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{at}/hello") { Version = version ?? HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using HttpResponseMessage response = await client.SendAsync(request, Cancelled);
        Assert.Equal("hello", await response.Content.ReadAsStringAsync(Cancelled));
    }

    // ---- URLs -----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("http://127.0.0.1:8080", false, "127.0.0.1:8080")]
    [InlineData("http://127.0.0.1", false, "127.0.0.1:80")]
    [InlineData("HTTPS://10.0.0.1/", true, "10.0.0.1:443")]
    [InlineData("http://[::1]:8080/", false, "[::1]:8080")]
    [InlineData("http://[::1]", false, "[::1]:80")]
    [InlineData("http://0.0.0.0:0", false, "0.0.0.0:0")]
    [InlineData("http://[::]:65535", false, "[::]:65535")]
    [InlineData("http://*:8080", false, "[::]:8080")]
    [InlineData("https://+", true, "[::]:443")]
    [InlineData("http://localhost:8080", false, "127.0.0.1:8080 [::1]:8080")]
    [InlineData("https://LocalHost", true, "127.0.0.1:443 [::1]:443")]
    public void A_URL_says_where_to_listen(string url, bool isHttps, string addresses)
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "There is no IPv6 here.");
        ListenUrl where = ListenUrl.Parse(url);
        Assert.Equal(isHttps, where.IsHttps);
        Assert.Equal(addresses, string.Join(' ', where.Addresses));
    }

    /// <summary>A name that is not of this machine is refused, where others would listen everywhere without a word; so is a number alone, that .NET takes for an address.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("localhost:8080")]
    [InlineData("ftp://localhost")]
    [InlineData("http://")]
    [InlineData("http://:8080")]
    [InlineData("http://8080")]
    [InlineData("http://127.1:8080")]
    [InlineData("http://example.org:8080")]
    [InlineData("http://localhost:")]
    [InlineData("http://localhost:0")]
    [InlineData("http://localhost:65536")]
    [InlineData("http://localhost:-1")]
    [InlineData("http://localhost: 80")]
    [InlineData("http://localhost:http")]
    [InlineData("http://localhost:8080/api")]
    [InlineData("http://localhost:8080?a")]
    [InlineData("http://user@localhost:8080")]
    [InlineData("http://::1")]
    [InlineData("http://fe80::1:80")]
    [InlineData("http://[127.0.0.1]:80")]
    [InlineData("http://[::1:80")]
    public void One_that_does_not_is_refused(string url)
    {
        using var identity = new TestIdentity();
        Assert.Throws<ArgumentException>(() => NewServer().Listen(url));
        Assert.Throws<ArgumentException>(() => NewServer().Listen(url, identity.Exchanges, identity.Server));
        Assert.Throws<ArgumentException>(() => NewServer().ListenHttp2(url));
    }

    [Fact]
    public void Certificates_are_for_https_and_for_it_alone()
    {
        using var identity = new TestIdentity();
        Assert.Contains("TlsKeyExchanges.X25519MLKem768", Assert.Throws<ArgumentException>(() => NewServer().Listen("https://localhost:8443")).Message, StringComparison.Ordinal); // which says what to write
        Assert.Throws<ArgumentException>(() => NewServer().Listen("https://localhost:8443", identity.Exchanges));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewServer().Listen("https://localhost:8443", 0, identity.Server));
        Assert.Throws<ArgumentException>(() => NewServer().Listen("http://localhost:8080", identity.Exchanges, identity.Server));
        Assert.Throws<ArgumentException>(() => NewServer().ListenHttp2("https://localhost:8443"));
        Assert.Throws<ArgumentNullException>(() => NewServer().Listen((string)null!));
    }

    [Fact]
    public async Task Localhost_is_both_its_addresses()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "There is no IPv6 here.");
        int port = FreePort();
        await using HttpServer server = NewServer().Listen($"http://localhost:{port}");
        server.Start();
        Assert.Equal([new IPEndPoint(IPAddress.Loopback, port), new IPEndPoint(IPAddress.IPv6Loopback, port)], server.Addresses);
        Assert.Throws<InvalidOperationException>(() => server.MapGet("/late", static exchange => exchange.Response.Text("late"u8)));
        await AssertHelloAsync($"127.0.0.1:{port}");
        await AssertHelloAsync($"[::1]:{port}");
    }

    [Fact]
    public async Task All_the_addresses_are_of_both_kinds()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "There is no IPv6 here.");
        await using HttpServer server = NewServer().Listen("http://*:0").ListenHttp2("http://*:0");
        server.Start();
        await AssertHelloAsync($"127.0.0.1:{server.Addresses[0].Port}");
        await AssertHelloAsync($"[::1]:{server.Addresses[0].Port}");
        await AssertHelloAsync($"127.0.0.1:{server.Addresses[1].Port}", HttpVersion.Version20);
    }

    /// <summary>One that was asked for by its number is: only the second of <c>localhost</c> is done without, where IPv6 is off.</summary>
    [Fact]
    public async Task An_address_that_the_machine_has_not_is_a_failure()
    {
        await using HttpServer server = NewServer().Listen("http://192.0.2.1:8080"); // of documentation: nobody has it
        Assert.Equal(SocketError.AddressNotAvailable, Assert.Throws<SocketException>(server.Start).SocketErrorCode);
        Assert.Empty(server.Addresses);
    }

    /// <summary>The whole of the simplest program.</summary>
    [Fact]
    public async Task A_server_runs_at_a_URL()
    {
        int port = FreePort();
        var app = new HttpServer();
        app.MapGet("/hello", static x => x.Response.Text("hello"u8));
        Task running = app.RunAsync($"http://localhost:{port}");
        await AssertHelloAsync($"localhost:{port}");
        Assert.False(running.IsCompleted);
        await app.StopAsync(Cancelled);
        Assert.Throws<InvalidOperationException>(() => { app.Listen("http://localhost:8080"); });
        await Assert.ThrowsAsync<ArgumentException>(() => new HttpServer().RunAsync("https://localhost:8443"));
    }

    // ---- HTTP/3 beside the others -------------------------------------------------------------------------------

    /// <summary>What the first two responses of a connection say of where HTTP/3 is.</summary>
    private static async Task<(string? First, string? Second)> AltSvcAsync(IPEndPoint address, TestIdentity identity, string protocol, string path = "/hello")
    {
        using var client = new HttpClient(OpenSslStream.Handler(address, identity.CertificateFile, protocol));
        return (await OneAsync(), await OneAsync());

        async Task<string?> OneAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost" + path) { Version = protocol == "h2" ? HttpVersion.Version20 : HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await client.SendAsync(request, Cancelled);
            return response.Headers.TryGetValues("alt-svc", out IEnumerable<string>? values) ? Assert.Single(values) : null;
        }
    }

    private static async Task AssertHelloOverQuicAsync(IPEndPoint address, TestIdentity identity)
    {
        await using OpenSslQuic client = await OpenSslQuic.ConnectAsync(address, identity.CertificateFile);
        OpenSslQuic.Stream control = await client.OpenAsync(isBidirectional: false);
        await control.WriteAsync((byte[])[0, .. Frame(Settings)]);
        using OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Block(Request("GET", "/hello")), ends: true);
        Assert.Equal("hello"u8.ToArray(), BodyOf(Read(await stream.ReadAllAsync())));
    }

    /// <summary>Once for each connection, whatever its first response is: a client remembers it.</summary>
    [Theory]
    [InlineData("http/1.1", "/hello")]
    [InlineData("h2", "/hello")]
    [InlineData("http/1.1", "/nowhere")]
    [InlineData("h2", "/nowhere")]
    [InlineData("http/1.1", "/pieces")]
    [InlineData("h2", "/pieces")]
    public async Task Clients_over_TLS_are_told_where_HTTP3_is(string protocol, string path)
    {
        using var identity = new TestIdentity();
        await using HttpServer server = NewServer().UseHttp3().Listen("https://127.0.0.1:0", identity.Exchanges, identity.Server).Listen("http://127.0.0.1:0")
            .MapGet("/pieces", static async exchange =>
            {
                exchange.Response.Start("text/plain"u8, -1);
                await exchange.Response.WriteAsync("piece"u8);
            });
        server.Start();
        Assert.Equal(3, server.Addresses.Count); // that of HTTP/3 comes behind those that were added
        Assert.Equal(server.Addresses[0], server.Addresses[2]);
        Assert.Equal(($"h3=\":{server.Addresses[2].Port}\"", null), await AltSvcAsync(server.Addresses[0], identity, protocol, path));
        await AssertHelloOverQuicAsync(server.Addresses[2], identity);

        using var inClear = new HttpClient();
        using HttpResponseMessage response = await inClear.GetAsync(new Uri($"http://{server.Addresses[1]}/hello"), Cancelled);
        Assert.False(response.Headers.Contains("alt-svc"));
    }

    [Fact]
    public async Task They_are_told_the_port_that_they_reach_it_by()
    {
        using var identity = new TestIdentity();
        await using HttpServer server = NewServer().Listen("https://127.0.0.1:0", identity.Exchanges, identity.Server).UseHttp3(announcedPort: 443);
        server.Start();
        Assert.Equal(("h3=\":443\"", null), await AltSvcAsync(server.Addresses[0], identity, "h2"));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.UseHttp3(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.UseHttp3(65536));
        Assert.Throws<InvalidOperationException>(() => server.UseHttp3());
    }

    [Fact]
    public async Task Localhost_has_HTTP3_at_both_its_addresses()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "There is no IPv6 here.");
        using var identity = new TestIdentity();
        int port = FreePort();
        await using HttpServer server = NewServer().Listen($"https://localhost:{port}", identity.Exchanges, identity.Server).UseHttp3();
        server.Start();
        Assert.Equal(4, server.Addresses.Count);
        await AssertHelloOverQuicAsync(new IPEndPoint(IPAddress.Loopback, port), identity);
        await AssertHelloOverQuicAsync(new IPEndPoint(IPAddress.IPv6Loopback, port), identity);
    }

    /// <summary>The system chooses a port that is free for TCP. Another program may have it for UDP: that is no reason not to start.</summary>
    [Fact]
    public async Task A_port_that_is_taken_for_UDP_is_changed_for_another()
    {
        using var identity = new TestIdentity();
        var asked = new List<int>();
        await using HttpServer server = NewServer().Listen("https://127.0.0.1:0", identity.Exchanges, identity.Server).UseHttp3((address, offer, context) =>
        {
            asked.Add(address.Port);
            return asked.Count < 3 ? throw new SocketException((int)SocketError.AddressAlreadyInUse) : new Http.Quic.QuicEndpoint(address, offer, context);
        }, null);
        server.Start();
        Assert.True(asked.Count >= 3); // another program may have the third for true
        Assert.Equal([asked[^1], asked[^1]], server.Addresses.Select(static a => a.Port));
        await AssertHelloOverQuicAsync(server.Addresses[1], identity);
    }

    /// <summary>One that was asked for by its number is a failure, and nothing is listened to then.</summary>
    [Fact]
    public async Task A_port_that_was_asked_for_is_not_changed()
    {
        using var identity = new TestIdentity();
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var taken = (IPEndPoint)other.LocalEndPoint!;
        await using HttpServer server = NewServer().Listen($"https://{taken}", identity.Exchanges, identity.Server).UseHttp3();
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(server.Start).SocketErrorCode);
        Assert.Empty(server.Addresses);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var late = new CancellationTokenSource(s_guard);
        await Assert.ThrowsAsync<SocketException>(async () => await client.ConnectAsync(taken, late.Token));
    }

    [Fact]
    public async Task HTTP3_goes_beside_TLS_and_is_listened_to_once()
    {
        using var identity = new TestIdentity();
        await using HttpServer inClear = NewServer().Listen("http://127.0.0.1:0").UseHttp3();
        Assert.Throws<InvalidOperationException>(inClear.Start);
        await using HttpServer twice = NewServer().Listen("https://127.0.0.1:0", identity.Exchanges, identity.Server).ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), identity.Exchanges, identity.Server).UseHttp3();
        Assert.Throws<InvalidOperationException>(twice.Start);
    }

    /// <summary>However an endpoint of TLS is added, and HTTP/3 beside it, its connections have the algorithms that the server was told.</summary>
    [Fact]
    public async Task All_of_TLS_is_by_the_cryptography_of_the_server()
    {
        using var identity = new TestIdentity();
        TlsCryptography awsLc = UnderTest.AwsLc;
        TlsCryptography? beside = null;
        await using HttpServer server = new HttpServer(new HttpServerOptions { Transport = _options.Transport, Cryptography = awsLc }).MapGet("/hello", static exchange => exchange.Response.Text("hello"u8))
            .Listen("https://127.0.0.1:0", identity.Exchanges, identity.Server)
            .UseHttp3((address, offer, context) =>
            {
                beside = offer.Cryptography;
                return new Http.Quic.QuicEndpoint(address, offer, context);
            }, announcedPort: null);
        server.Start();
        Assert.Same(awsLc, beside);
        Assert.False(identity.Server.Identity.IsSignedBy(awsLc));
        using var client = new HttpClient(OpenSslStream.Handler(server.Addresses[0], identity.CertificateFile, "h2")) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        Assert.Equal("hello", await client.GetStringAsync("http://localhost/hello", TestContext.Current.CancellationToken));
        Assert.True(identity.Server.Identity.IsSignedBy(awsLc));
        Assert.False(identity.Server.Identity.IsSignedBy(TlsCryptography.OfSystem));
    }
}
