using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Server;

public sealed class Http3OnRingsTests() : Http3Tests(HttpTransport.Rings);

public sealed class Http3OnSocketsTests() : Http3Tests(HttpTransport.Sockets);

public sealed class Http3ByAwsLcTests() : Http3Tests(HttpTransport.Automatic, isAwsLc: true);

/// <summary>HTTP/3 over the network, from a port to a handler and back, asked by the QUIC of OpenSSL.</summary>
public abstract class Http3Tests : IAsyncDisposable
{
    private readonly HttpTransport _transport;
    private readonly TlsCryptography _cryptography;
    private static readonly byte[] s_large = [.. Enumerable.Range(0, 5_000_000).Select(static i => (byte)(i * 31 >> 3))];

    private readonly TaskCompletionSource _began = new(TaskCreationOptions.RunContinuationsAsynchronously), _goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TestIdentity _cnsa = new(), _web = new(TlsSignature.EcdsaP384);
    private readonly List<OpenSslQuic> _clients = [];
    private readonly Router _router;
    private HttpServer _server;

    protected Http3Tests(HttpTransport transport, bool isAwsLc = false)
    {
        _cryptography = isAwsLc ? UnderTest.AwsLc : UnderTest.Cryptography;
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _transport = transport;
        _router = new Router()
            .Map(Verb.Get, "/hello", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/large", static exchange =>
            {
                exchange.Response.SendStatic("application/octet-stream"u8, s_large);
                return default;
            })
            .Map(Verb.Get, "/waits", async exchange =>
            {
                _began.TrySetResult();
                await _goesOn.Task;
                exchange.Response.SendStatic("application/octet-stream"u8, s_large);
            })
            .Map(Verb.Get, "/endless", async exchange =>
            {
                try
                {
                    exchange.Response.Start("text/plain"u8, -1);
                    while (true)
                        await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(s_large.AsMemory(0, 10_000)));
                }
                catch (Exception e)
                {
                    _failed.TrySetResult(e);
                    throw;
                }
            })
            .Map(Verb.Post, "/whole", static async exchange =>
            {
                await exchange.Request.ReadWholeAsync(10_000_000);
                byte[] body = exchange.Request.Body.ToArray();
                exchange.Response.Send("application/octet-stream"u8, body);
            })
            .Map(Verb.Post, "/ignores", static exchange =>
            {
                exchange.Response.Status = 403;
                exchange.Response.Send("text/plain"u8, "no thanks"u8);
                return default;
            })
            .Map(Verb.Post, "/test.Echo/{*rest}", Echo)
            .Map(Verb.Get, "/ws", static async exchange =>
            {
                using WebSocketLink socket = exchange.AcceptWebSocket();
                do
                {
                    while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                        socket.Write(kind, message);
                }
                while (await socket.WaitAsync());
            });
        _server = NewServer();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (OpenSslQuic client in _clients)
            await client.DisposeAsync();
        await _server.DisposeAsync();
        _cnsa.Dispose();
        _web.Dispose();
    }

    /// <summary>What it gets goes back, as it comes; and what a client of gRPC wants behind it.</summary>
    private static async ValueTask Echo(Exchange exchange)
    {
        exchange.Response.Start("application/grpc"u8, -1);
        await exchange.Response.FlushAsync();
        while (await exchange.Request.ReadAsync())
            await exchange.Response.WriteAsync(exchange.Request.Body);
        exchange.Response.AddTrailer("grpc-status"u8, "0"u8);
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>The certificates that can be had here: that of browsers needs .NET 11, or AWS-LC.</summary>
    private TlsCertificate[] Certificates => _cryptography.Supports(TlsSignature.EcdsaP384) ? [_cnsa.ToCertificate(), _web.ToCertificate()] : [_cnsa.ToCertificate()];

    private HttpServer NewServer(int mostConnections = int.MaxValue, int? ofOneAddress = null) =>
        new(_router, new HttpServerOptions { Transport = _transport, Limits = new() { MaxConcurrentConnections = mostConnections, MaxConcurrentConnectionsPerAddress = ofOneAddress }, Cryptography = _cryptography });

    private void Start(int mostConnections = int.MaxValue, int? ofOneAddress = null)
    {
        _server = NewServer(mostConnections, ofOneAddress).ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), Certificates.Usual(), Certificates);
        _server.Start();
        Assert.True(_transport == HttpTransport.Automatic || _server.IsOnRings == (_transport == HttpTransport.Rings));
    }

    /// <summary>A client as browsers are, or of CNSA 2.0, that says of itself what it has to.</summary>
    private async Task<OpenSslQuic> ConnectAsync(bool isCnsa = true, IPEndPoint? address = null)
    {
        Assert.SkipUnless(isCnsa || _cryptography.Supports(TlsSignature.EcdsaP384), "The cryptography below has not all of this.");
        OpenSslQuic client = await OpenSslQuic.ConnectAsync(address ?? _server.Addresses[0], isCnsa ? _cnsa.CertificateFile : _web.CertificateFile, isCnsa ? "MLKEM1024" : "X25519MLKEM768");
        lock (_clients)
            _clients.Add(client);
        OpenSslQuic.Stream control = await client.OpenAsync(isBidirectional: false);
        await control.WriteAsync((byte[])[0, .. Frame(Settings)]);
        return client;
    }

    /// <summary>Asks, and gives the whole response.</summary>
    private static async Task<(int Status, byte[] Body)> AskAsync(OpenSslQuic client, string path, byte[]? body = null)
    {
        using OpenSslQuic.Stream stream = await client.OpenAsync();
        Task<byte[]> answer = stream.ReadAllAsync();
        try
        {
            await stream.WriteAsync(Block(Request(body is null ? "GET" : "POST", path)), ends: body is null);
            if (body is not null)
                await stream.WriteAsync(Frame(Data, body), ends: true);
        }
        catch (IOException)
        {
            // The server wants no more of it, and says why
        }

        List<(long Type, byte[] Payload)> frames = Read(await answer);
        return (StatusOf(frames[0].Payload), BodyOf(frames));
    }

    private static async Task AssertHelloAsync(OpenSslQuic client)
    {
        (int status, byte[] body) = await AskAsync(client, "/hello");
        Assert.Equal((200, "hello"), (status, System.Text.Encoding.ASCII.GetString(body)));
    }

    private static void AssertIsLarge(byte[] body) => Assert.True(s_large.AsSpan().SequenceEqual(body));

    // ---- Requests ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requests_are_served_over_one_connection(bool isCnsa)
    {
        Start();
        OpenSslQuic client = await ConnectAsync(isCnsa);
        for (int i = 0; i < 20; i++)
            await AssertHelloAsync(client);
        Assert.Equal(404, (await AskAsync(client, "/nowhere")).Status);
        Assert.Equal(1, _server.ConnectionCount);
    }

    /// <summary>One that has nothing post-quantum, for a server that was told to take it.</summary>
    [Fact]
    public async Task An_older_client_is_served_where_it_may_be()
    {
        Assert.SkipUnless(_cryptography.Supports(TlsSignature.Rsa), "The cryptography below has not all of this.");
        using var identity = new TestIdentity(TlsSignature.Rsa);
        _server = NewServer().ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), identity.Exchanges, identity.ToCertificate());
        _server.Start();
        foreach (string groups in (string[])["X25519", "X25519MLKEM768"])
        {
            OpenSslQuic client = await OpenSslQuic.ConnectAsync(_server.Addresses[0], identity.CertificateFile, groups);
            lock (_clients)
                _clients.Add(client);
            OpenSslQuic.Stream control = await client.OpenAsync(isBidirectional: false);
            await control.WriteAsync((byte[])[0, .. Frame(Settings)]);
            await AssertHelloAsync(client);
        }
    }

    [Fact]
    public async Task Large_bodies_go_both_ways()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        AssertIsLarge((await AskAsync(client, "/large")).Body);
        AssertIsLarge((await AskAsync(client, "/whole", s_large)).Body);
    }

    /// <summary>More than a connection has streams: each that ends makes room for another.</summary>
    [Fact]
    public async Task Many_requests_are_served_at_once()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        await Task.WhenAll(Enumerable.Range(0, 2000).Select(_ => AssertHelloAsync(client)));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(async _ => await AssertHelloAsync(await ConnectAsync())));
        Assert.Equal(41, _server.ConnectionCount);
    }

    [Fact]
    public async Task A_client_whose_body_is_refused_reads_why()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        (int status, byte[] body) = await AskAsync(client, "/ignores", s_large);
        Assert.Equal(403, status);
        Assert.Equal("no thanks"u8.ToArray(), body);
        await AssertHelloAsync(client);
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task A_client_that_wants_no_more_of_a_response_ends_its_request_alone()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        using (OpenSslQuic.Stream stream = await client.OpenAsync())
        {
            await stream.WriteAsync(Get("/endless"), ends: true);
            for (int count = 0; count < 100_000;)
                count += await stream.ReadAsync(new byte[10_000]);
        }

        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled));
        await AssertHelloAsync(client);
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task A_client_that_leaves_ends_its_requests_and_its_connection()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Get("/endless"), ends: true);
        Assert.NotEqual(0, await stream.ReadAsync(new byte[10_000]));
        Assert.Equal(1, _server.ConnectionCount);
        client.Close(0x100);
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled));
        for (int i = 0; i < 500 && _server.ConnectionCount > 0; i++)
            await Task.Delay(10, Cancelled);
        Assert.Equal(0, _server.ConnectionCount);
    }

    /// <summary>One port for all the versions, that of UDP beside that of TCP, for clients of IPv4 and of IPv6.</summary>
    [Fact]
    public async Task Every_version_is_served_on_one_port()
    {
        IPEndPoint address;
        for (int attempt = 1; ; attempt++)
        {
            await using (HttpServer first = NewServer().Listen(new IPEndPoint(IPAddress.IPv6Any, 0), Certificates.Usual(), Certificates))
            {
                first.Start();
                address = new IPEndPoint(IPAddress.IPv6Any, first.Addresses[0].Port); // which is free once it has stopped
            }

            _server = NewServer().Listen(address, Certificates.Usual(), Certificates).ListenHttp3(address, Certificates.Usual(), Certificates);
            try
            {
                _server.Start();
                break;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 10)
            {
                await _server.DisposeAsync(); // somebody else has that port, of UDP or of TCP by now
            }
        }

        foreach (IPAddress host in (IPAddress[])[IPAddress.Loopback, IPAddress.IPv6Loopback])
        {
            var there = new IPEndPoint(host, address.Port);
            foreach (string protocol in (string[])["http/1.1", "h2"])
            {
                using var client = new HttpClient(OpenSslStream.Handler(there, _cnsa.CertificateFile, protocol));
                var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/hello") { Version = protocol == "h2" ? HttpVersion.Version20 : HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using HttpResponseMessage response = await client.SendAsync(request, Cancelled);
                Assert.Equal((request.Version, "hello"), (response.Version, await response.Content.ReadAsStringAsync(Cancelled)));
            }

            await AssertHelloAsync(await ConnectAsync(address: there));
        }
    }

    /// <summary>Both ends speak in turns, and the server says at the end how it went: that is what gRPC is made of.</summary>
    [Fact]
    public async Task Both_ends_speak_in_turns()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        using OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Block([.. Request("POST", "/test.Echo/Both"), Literal("content-type", "application/grpc"), Literal("te", "trailers")]));
        var got = new List<byte>();
        var piece = new byte[1000];
        for (int i = 0; i < 50; i++)
        {
            await stream.WriteAsync(Frame(Data, 0, 0, 0, 0, 1, (byte)i));
            while (BodyOf(Read([.. got])).Length < 6 * (i + 1))
                got.AddRange(piece[..await stream.ReadAsync(piece)]);
            Assert.Equal([0, 0, 0, 0, 1, (byte)i], BodyOf(Read([.. got]))[^6..]);
        }

        await stream.WriteAsync(default, ends: true);
        got.AddRange(await stream.ReadAllAsync());
        List<(long Type, byte[] Payload)> frames = Read([.. got]);
        Assert.Equal([Headers, Headers], frames.Where(static f => f.Type != Data).Select(static f => f.Type));
        Assert.True(frames[^1].Payload.AsSpan().IndexOf("grpc-status"u8) >= 0);
    }

    // ---- Who may connect --------------------------------------------------------------------------------------------------

    /// <summary>X25519 alone is not taken, unless the endpoint names it.</summary>
    [Theory]
    [InlineData("X25519", "h3")]
    [InlineData("P-384", "h3")]
    [InlineData("MLKEM1024", "h2")]
    public async Task A_client_of_no_profile_is_refused(string groups, string protocol)
    {
        Start();
        await Assert.ThrowsAsync<IOException>(() => OpenSslQuic.ConnectAsync(_server.Addresses[0], _cnsa.CertificateFile, groups, protocol));
        await AssertHelloAsync(await ConnectAsync());
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(100, 2)] // those of its address
    public async Task One_connection_too_many_is_refused(int most, int? ofOneAddress)
    {
        Start(most, ofOneAddress);
        OpenSslQuic first = await ConnectAsync();
        await AssertHelloAsync(first);
        await AssertHelloAsync(await ConnectAsync());
        OpenSslQuic third = await OpenSslQuic.ConnectAsync(_server.Addresses[0], _cnsa.CertificateFile);
        Assert.Equal(0x107, await third.ClosedAsync());
        await third.DisposeAsync();
        first.Close(0x100);
        for (int i = 0; i < 500 && _server.ConnectionCount > 1; i++)
            await Task.Delay(10, Cancelled);
        await AssertHelloAsync(await ConnectAsync());
    }

    /// <summary>All the ports of an endpoint share its address, and nobody else does: he would have a part of its clients.</summary>
    [Fact]
    public async Task A_port_is_of_one_endpoint()
    {
        Start();
        await using HttpServer second = NewServer().ListenHttp3(_server.Addresses[0], Certificates.Usual(), Certificates);
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(second.Start).SocketErrorCode);
        Assert.Empty(second.Addresses);
        await AssertHelloAsync(await ConnectAsync());
    }

    [Fact]
    public void An_endpoint_has_certificates_that_clients_may_get()
    {
        const TlsKeyExchanges Any = TlsKeyExchanges.MLKem1024;
        Assert.Throws<ArgumentException>(() => _server.ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), Any));
        Assert.Throws<ArgumentOutOfRangeException>(() => _server.ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), 0, _cnsa.ToCertificate()));
        Assert.Throws<ArgumentException>(() => _server.ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), Any, _cnsa.ToCertificate(), _cnsa.ToCertificate()));
        Assert.Throws<ArgumentNullException>(() => _server.ListenHttp3(null!, Any, _cnsa.ToCertificate()));
        _server.ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), Any, _cnsa.ToCertificate(offersHttp2: true), _web.ToCertificate(offersHttp2: false)); // which is not said here
    }

    // ---- Stopping --------------------------------------------------------------------------------------------------

    /// <summary>What the server says of the connection, up to where it says that it goes away.</summary>
    private static async Task GoAwayAsync(OpenSslQuic client)
    {
        OpenSslQuic.Stream control = await client.AcceptAsync();
        var got = new List<byte>();
        var piece = new byte[1000];
        while (got.Count == 0 || Read([.. got.Skip(1)]).All(static f => f.Type != GoAway))
            got.AddRange(piece[..await control.ReadAsync(piece)]);
    }

    /// <summary>To its last byte, however large: the connection does not end on what still leaves.</summary>
    [Fact]
    public async Task A_request_that_runs_is_answered_before_the_server_stops()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        Task<(int Status, byte[] Body)> answer = AskAsync(client, "/waits");
        await _began.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        Task stopped = _server.StopAsync(Cancelled);
        await GoAwayAsync(client);
        Assert.False(stopped.IsCompleted);

        // Nobody else comes in, and is told so at once
        Assert.Contains("(2)", (await Assert.ThrowsAsync<IOException>(() => OpenSslQuic.ConnectAsync(_server.Addresses[0], _cnsa.CertificateFile))).Message);
        _goesOn.SetResult();
        AssertIsLarge((await answer).Body);
        client.Close(0x100);
        await stopped.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
    }

    [Fact]
    public async Task A_connection_that_waits_does_not_hold_the_server()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        await AssertHelloAsync(client);
        IPEndPoint address = _server.Addresses[0];
        Task stopped = _server.StopAsync(Cancelled);
        await GoAwayAsync(client);
        client.Close(0x100);
        await stopped.WaitAsync(TimeSpan.FromSeconds(5), Cancelled);
        Assert.Equal(0, _server.ConnectionCount);
        using var socket = new Socket(SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(address); // the port is free
    }

    /// <summary>What still runs when nobody waits any more is cut, and its client is told.</summary>
    [Fact]
    public async Task A_server_that_is_disposed_cuts_what_runs()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Get("/endless"), ends: true);
        Assert.NotEqual(0, await stream.ReadAsync(new byte[1000]));
        await _server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancelled);
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancelled));
        Assert.Equal(0x102, await client.ClosedAsync());
    }

    // ---- WebSockets ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_WebSocket_is_told_that_the_server_stops()
    {
        Start();
        OpenSslQuic client = await ConnectAsync();
        OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Block(Literal(":method", "CONNECT"), Literal(":protocol", "websocket"), Literal(":scheme", "https"), Literal(":authority", "a"), Literal(":path", "/ws"), Literal("sec-websocket-version", "13")));
        var got = new List<byte>();
        async Task<byte[]> BodyAsync(int length) // the bodies that came up to now, once there are so many bytes
        {
            var piece = new byte[4096];
            while (BodyOf(Read([.. got])).Length < length)
            {
                int count = await stream.ReadAsync(piece);
                Assert.NotEqual(0, count);
                got.AddRange(piece[..count]);
            }

            return BodyOf(Read([.. got]));
        }

        for (int i = 1; i <= 20; i++)
        {
            await stream.WriteAsync(Frame(Data, 0x81, 0x85, 0, 0, 0, 0, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o'));
            Assert.Equal([0x81, 5, .. "hello"u8], (await BodyAsync(7 * i))[^7..]);
        }

        Task stopped = _server.StopAsync(Cancelled);
        Assert.Equal([0x88, 2, 0x03, 0xE9], (await BodyAsync(144))[^4..]);
        client.Close(0x100); // as a client does that was told that the server goes away
        await stopped.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
    }
}
