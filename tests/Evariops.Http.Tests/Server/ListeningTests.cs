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

    private readonly HttpTransport _transport;

    protected ListeningTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _transport = transport;
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private HttpServerBuilder NewBuilder() => HttpServer.CreateBuilder().UseCryptography(UnderTest.Cryptography).Configure(o => o.Transport = _transport);

    private static HttpServer Build(HttpServerBuilder builder) => builder.Build().MapGet("/hello", static exchange => exchange.Response.Text("hello"u8));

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
        Assert.Throws<ArgumentException>(() => NewBuilder().Listen(url));
        Assert.Throws<ArgumentException>(() => NewBuilder().Listen("http://127.0.0.1:0", url));
        Assert.Throws<ArgumentException>(() => NewBuilder().ListenHttp2(url));
        Assert.Throws<ArgumentException>(() => NewBuilder().ListenProxyProtocol(url));
    }

    /// <summary>What nobody could see at one line alone is said once they are all there, whatever their order: what it is about, and what to write.</summary>
    [Fact]
    public void What_does_not_go_together_is_said_as_it_is_built()
    {
        using var identity = new TestIdentity();
        AssertRefused("'https://localhost:8443' takes a certificate: UseCertificate(\"site.crt\", \"site.key\")", b => b.Listen("http://localhost:8080", "https://localhost:8443"));
        AssertRefused("'https://localhost:8443' takes a certificate", b => b.Listen("https://localhost:8443").UseHttp3().UseCertificate());
        AssertRefused("There is a certificate, and no address of https://", b => b.UseCertificate(identity.Server).Listen("http://localhost:8080"));
        AssertRefused("There is a certificate, and no address of https://", b => b.UseCertificate(identity.Server));
        AssertRefused("HTTP/3 goes beside an address of https://", b => b.UseHttp3().Listen("http://localhost:8080"));
        AssertRefused("HTTP/3 goes beside an address of https://", b => b.UseHttp3().ListenProxyProtocol("https://localhost:8443").UseCertificate(identity.Server));
        AssertRefused("'https://localhost:8444' is one of its own, by ListenHttp3", b => b.ListenHttp3("https://localhost:8444").Listen("https://localhost:8443").UseCertificate(identity.Server).UseHttp3());
        AssertRefused("'http://localhost:8080' is for proxies", b => b.ListenProxyProtocol("http://localhost:8080"));
        Assert.Throws<ArgumentException>(() => NewBuilder().ListenHttp2("https://localhost:8443"));
        Assert.Throws<ArgumentNullException>(() => NewBuilder().Listen(null!));
        Assert.Throws<ArgumentNullException>(() => NewBuilder().Listen("http://localhost:8080", null!));
        Assert.Throws<ArgumentNullException>(() => NewBuilder().Configure(null!));
        Assert.Throws<ArgumentNullException>(() => NewBuilder().UseRouter(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBuilder().UseKeyExchanges(0)); // none, and one that there is not
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBuilder().UseKeyExchanges((TlsKeyExchanges)8 | TlsKeyExchanges.MLKem1024));

        void AssertRefused(string why, Func<HttpServerBuilder, HttpServerBuilder> tells) => Assert.Contains(why, Assert.Throws<InvalidOperationException>(() => tells(NewBuilder()).Build()).Message, StringComparison.Ordinal);
    }

    /// <summary>A server is what it was told by then: what is said later would be known to nobody, and is an error wherever it is said.</summary>
    [Fact]
    public void Nothing_is_changed_once_it_is_built()
    {
        HttpServerOptions? kept = null;
        HttpServerBuilder builder = NewBuilder().Configure(o => kept = o);
        kept!.LogsRequests = true; // it is not built yet
        builder.Build();
        foreach (Action change in (Action[])[() => kept.LogsRequests = false, () => kept.Backlog = 1, () => kept.Transport = default, () => kept.TrustedProxies = [], () => kept.Limits.MaxRequestBodySize = 1, () => kept.Limits.MaxConcurrentConnections = 1,
            () => builder.Listen("http://localhost:8080"), () => builder.Configure(static _ => { }), () => builder.UseLogger(null), () => builder.UseHttp3(), () => builder.Build()])
            Assert.Throws<InvalidOperationException>(change);
        Assert.Throws<InvalidOperationException>(static () => HttpServerLimits.Default.MaxRequestBodySize = 1); // which are those of all that are told nothing
    }

    /// <summary>The routes may be shared: two servers have them then, and each its own addresses, its own certificates and its own settings.</summary>
    [Fact]
    public async Task Two_servers_may_have_the_same_routes()
    {
        Router router = new Router().MapGet("/hello", static x => x.Response.Text("hello"u8));
        await using HttpServer one = NewBuilder().Listen("http://127.0.0.1:0").UseRouter(router).Build(), other = NewBuilder().Listen("http://127.0.0.1:0").UseRouter(router).Build();
        one.Start();
        other.Start();
        await AssertHelloAsync($"127.0.0.1:{one.Addresses[0].Port}");
        await AssertHelloAsync($"127.0.0.1:{other.Addresses[0].Port}");
    }

    [Fact]
    public async Task Localhost_is_both_its_addresses()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "There is no IPv6 here.");
        int port = FreePort();
        await using HttpServer server = Build(NewBuilder().Listen($"http://localhost:{port}"));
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
        await using HttpServer server = Build(NewBuilder().Listen("http://*:0").ListenHttp2("http://*:0"));
        server.Start();
        await AssertHelloAsync($"127.0.0.1:{server.Addresses[0].Port}");
        await AssertHelloAsync($"[::1]:{server.Addresses[0].Port}");
        await AssertHelloAsync($"127.0.0.1:{server.Addresses[1].Port}", HttpVersion.Version20);
    }

    /// <summary>One that was asked for by its number is: only the second of <c>localhost</c> is done without, where IPv6 is off.</summary>
    [Fact]
    public async Task An_address_that_the_machine_has_not_is_a_failure()
    {
        await using HttpServer server = Build(NewBuilder().Listen("http://192.0.2.1:8080")); // of documentation: nobody has it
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
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync("http://localhost:8080"));
        Assert.Contains("UseCertificate", (await Assert.ThrowsAsync<ArgumentException>(static () => new HttpServer().RunAsync("https://localhost:8443"))).Message, StringComparison.Ordinal);
        Assert.Contains("RunAsync(\"http://localhost:8080\")", Assert.Throws<InvalidOperationException>(static () => new HttpServer().Start()).Message, StringComparison.Ordinal);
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
        await using HttpServer server = Build(NewBuilder().UseHttp3().Listen("https://127.0.0.1:0", "http://127.0.0.1:0").UseUsual(identity.Server))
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
        await using HttpServer server = Build(NewBuilder().Listen("https://127.0.0.1:0").UseUsual(identity.Server).UseHttp3(announcedPort: 443));
        server.Start();
        Assert.Equal(("h3=\":443\"", null), await AltSvcAsync(server.Addresses[0], identity, "h2"));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBuilder().UseHttp3(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewBuilder().UseHttp3(65536));
    }

    [Fact]
    public async Task Localhost_has_HTTP3_at_both_its_addresses()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "There is no IPv6 here.");
        using var identity = new TestIdentity();
        int port = FreePort();
        await using HttpServer server = Build(NewBuilder().Listen($"https://localhost:{port}").UseUsual(identity.Server).UseHttp3());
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
        await using HttpServer server = Build(NewBuilder().Listen("https://127.0.0.1:0").UseUsual(identity.Server).UseHttp3((address, offer, context) =>
        {
            asked.Add(address.Port);
            return asked.Count < 3 ? throw new SocketException((int)SocketError.AddressAlreadyInUse) : new Http.Quic.QuicEndpoint(address, offer, context);
        }, null));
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
        await using HttpServer server = Build(NewBuilder().Listen($"https://{taken}").UseUsual(identity.Server).UseHttp3());
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(server.Start).SocketErrorCode);
        Assert.Empty(server.Addresses);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var late = new CancellationTokenSource(s_guard);
        await Assert.ThrowsAsync<SocketException>(async () => await client.ConnectAsync(taken, late.Token));
    }

    /// <summary>Whatever an address is for, and HTTP/3 beside it, its connections have the algorithms that the server was told.</summary>
    [Fact]
    public async Task All_of_TLS_is_by_the_cryptography_of_the_server()
    {
        using var identity = new TestIdentity();
        TlsCryptography awsLc = UnderTest.AwsLc;
        TlsCryptography? beside = null;
        await using HttpServer server = Build(NewBuilder().Listen("https://127.0.0.1:0").UseUsual(identity.Server).UseAwsLc()
            .UseHttp3((address, offer, context) =>
            {
                beside = offer.Cryptography;
                return new Http.Quic.QuicEndpoint(address, offer, context);
            }, announcedPort: null));
        server.Start();
        Assert.Same(awsLc, beside);
        Assert.False(identity.Server.Identity.IsSignedBy(awsLc));
        using var client = new HttpClient(OpenSslStream.Handler(server.Addresses[0], identity.CertificateFile, "h2")) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        Assert.Equal("hello", await client.GetStringAsync("http://localhost/hello", TestContext.Current.CancellationToken));
        Assert.True(identity.Server.Identity.IsSignedBy(awsLc));
        Assert.False(identity.Server.Identity.IsSignedBy(TlsCryptography.OfSystem));
    }
}
