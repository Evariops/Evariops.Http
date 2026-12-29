using System.Buffers;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using Grpc.Core;
using Grpc.Net.Client;
using static Evariops.Http.Tests.Http3.Http3Client;
using TlsContext = Evariops.Http.Tls.TlsContext; // .NET 11 has one too

namespace Evariops.Http.Tests.Server;

/// <summary>HTTP/3 over a true QUIC, asked by .NET's own client. They need libmsquic, and are skipped where it is not installed.</summary>
public sealed class Http3Tests : IAsyncDisposable
{
    private static readonly byte[] s_large = [.. Enumerable.Range(0, 5_000_000).Select(static i => (byte)(i * 31 >> 3))];

    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http3-").FullName;
    private readonly TaskCompletionSource _began = new(TaskCreationOptions.RunContinuationsAsynchronously), _goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TlsContext _tls;
    private readonly HttpServer _server;

    public Http3Tests()
    {
        string certificate = Path.Combine(_directory, "server.crt"), key = Path.Combine(_directory, "server.key");
        using (var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var request = new CertificateRequest("CN=localhost", pair, HashAlgorithmName.SHA256);
            using X509Certificate2 signed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllText(certificate, signed.ExportCertificatePem());
            File.WriteAllText(key, pair.ExportPkcs8PrivateKeyPem());
        }

        _tls = new TlsContext(certificate, key, offersHttp2: true);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        _server = new HttpServer(new Router()
            .Map(Verb.Get, "/hello", static exchange =>
            {
                exchange.Respond("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/large", static exchange =>
            {
                exchange.RespondWith("application/octet-stream"u8, s_large);
                return default;
            })
            .Map(Verb.Get, "/waits", async exchange =>
            {
                _began.TrySetResult();
                await _goesOn.Task;
                exchange.RespondWith("application/octet-stream"u8, s_large);
            })
            .Map(Verb.Get, "/endless", async exchange =>
            {
                try
                {
                    exchange.Start("text/plain"u8, -1);
                    while (true)
                        await exchange.WriteAsync(new ReadOnlySequence<byte>(s_large.AsMemory(0, 10_000)));
                }
                catch (Exception e)
                {
                    _failed.TrySetResult(e);
                    throw;
                }
            })
            .Map(Verb.Post, "/whole", static async exchange =>
            {
                ReadOnlySequence<byte> body = await exchange.ReadWholeAsync(10_000_000);
                exchange.Respond("application/octet-stream"u8, body);
            })
            .Map(Verb.Post, "/ignores", static exchange =>
            {
                exchange.Status = 403;
                exchange.Respond("text/plain"u8, "no thanks"u8);
                return default;
            })
            .Map(Verb.Post, "/test.Echo/", Echo)
            .Map(Verb.Get, "/ws", static async exchange =>
            {
                using WebSocketLink? socket = exchange.AcceptWebSocket();
                do
                {
                    while (socket!.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                        socket.Write(kind, message);
                }
                while (await socket.WaitAsync());
            })).Listen(any, _tls).ListenHttp3(any, _tls);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>What it gets goes back, as it comes; and what a client of gRPC wants behind it.</summary>
    private static async ValueTask Echo(Exchange exchange)
    {
        exchange.Start("application/grpc"u8, -1);
        await exchange.FlushAsync();
        while (await exchange.ReadAsync() is { IsEmpty: false } piece)
            await exchange.WriteAsync(piece);
        exchange.AddTrailer("grpc-status"u8, "0"u8);
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>Starts the server, where it can.</summary>
    private string Start()
    {
        Assert.SkipUnless(HttpServer.IsHttp3Supported, "libmsquic is not installed here.");
        _server.Start();
        return $"https://127.0.0.1:{_server.Addresses[1].Port}";
    }

    private static HttpClient Client()
    {
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true; // made for this run
        return new HttpClient(handler) { DefaultRequestVersion = HttpVersion.Version30, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact, Timeout = TimeSpan.FromSeconds(20) };
    }

    private static void AssertIsLarge(byte[] body) => Assert.True(s_large.AsSpan().SequenceEqual(body));

    /// <summary>A client that does what the test wants, and nothing of its own.</summary>
    private async Task<QuicConnection> ConnectAsync() => await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
    {
        RemoteEndPoint = _server.Addresses[1],
        DefaultCloseErrorCode = 0x100,
        DefaultStreamErrorCode = 0x10C,
        MaxInboundUnidirectionalStreams = 3,
        ClientAuthenticationOptions = new SslClientAuthenticationOptions { ApplicationProtocols = [SslApplicationProtocol.Http3], RemoteCertificateValidationCallback = static (_, _, _, _) => true },
    }, Cancelled);

    // ---- Requests ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_is_served()
    {
        string origin = Start();
        using HttpClient client = Client();
        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage response = await client.GetAsync($"{origin}/hello", Cancelled);
            Assert.Equal((HttpVersion.Version30, HttpStatusCode.OK), (response.Version, response.StatusCode));
            Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal(5, response.Content.Headers.ContentLength);
            Assert.InRange(response.Headers.Date!.Value, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.Equal("hello", await response.Content.ReadAsStringAsync(Cancelled));
        }

        using HttpResponseMessage none = await client.GetAsync($"{origin}/nowhere", Cancelled);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        using HttpResponseMessage head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{origin}/large") { Version = HttpVersion.Version30, VersionPolicy = HttpVersionPolicy.RequestVersionExact }, Cancelled);
        Assert.Equal(s_large.Length, head.Content.Headers.ContentLength);
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task Large_bodies_go_both_ways()
    {
        string origin = Start();
        using HttpClient client = Client();
        AssertIsLarge(await client.GetByteArrayAsync($"{origin}/large", Cancelled));
        using HttpResponseMessage response = await client.PostAsync($"{origin}/whole", new ByteArrayContent(s_large), Cancelled);
        AssertIsLarge(await response.Content.ReadAsByteArrayAsync(Cancelled));
    }

    /// <summary>More than a connection has streams: each that ends makes room for another.</summary>
    [Fact]
    public async Task Many_requests_are_served_at_once()
    {
        string origin = Start();
        using HttpClient client = Client();
        string[] answers = await Task.WhenAll(Enumerable.Range(0, 2000).Select(_ => client.GetStringAsync($"{origin}/hello", Cancelled)));
        Assert.All(answers, static a => Assert.Equal("hello", a));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(async _ =>
        {
            using HttpClient another = Client();
            Assert.Equal("hello", await another.GetStringAsync($"{origin}/hello", Cancelled));
        }));
    }

    [Fact]
    public async Task A_client_whose_body_is_refused_reads_why()
    {
        string origin = Start();
        using HttpClient client = Client();
        using HttpResponseMessage response = await client.PostAsync($"{origin}/ignores", new ByteArrayContent(s_large), Cancelled);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("no thanks", await response.Content.ReadAsStringAsync(Cancelled));
        Assert.Equal("hello", await client.GetStringAsync($"{origin}/hello", Cancelled)); // over the same connection
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task A_client_that_wants_no_more_of_a_response_ends_its_request_alone()
    {
        string origin = Start();
        using HttpClient client = Client();
        using (HttpResponseMessage response = await client.GetAsync($"{origin}/endless", HttpCompletionOption.ResponseHeadersRead, Cancelled))
            await (await response.Content.ReadAsStreamAsync(Cancelled)).ReadExactlyAsync(new byte[100_000], Cancelled);
        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled));
        Assert.Equal("hello", await client.GetStringAsync($"{origin}/hello", Cancelled));
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task A_client_that_leaves_ends_its_requests_and_its_connection()
    {
        Start();
        await using (QuicConnection connection = await ConnectAsync())
        {
            await using QuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, Cancelled);
            await stream.WriteAsync(Get("/endless"), completeWrites: true, Cancelled);
            await stream.ReadExactlyAsync(new byte[100_000], Cancelled);
            Assert.Equal(1, _server.ConnectionCount);
            await connection.CloseAsync(0x100, Cancelled);
        }

        Assert.IsAssignableFrom<IOException>(await _failed.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled));
        for (int i = 0; i < 500 && _server.ConnectionCount > 0; i++)
            await Task.Delay(10, Cancelled);
        Assert.Equal(0, _server.ConnectionCount);
    }

    /// <summary>One port for all the versions, that of UDP beside that of TCP, for clients of IPv4 and of IPv6.</summary>
    [Fact]
    public async Task Every_version_is_served_on_one_port()
    {
        Assert.SkipUnless(HttpServer.IsHttp3Supported, "libmsquic is not installed here.");
        var router = new Router().Map(Verb.Get, "/", static exchange =>
        {
            exchange.Respond("text/plain"u8, "root"u8);
            return default;
        });
        var address = new IPEndPoint(IPAddress.IPv6Any, 0);
        await using (HttpServer first = new HttpServer(router).Listen(address))
        {
            first.Start();
            address = new IPEndPoint(IPAddress.IPv6Any, first.Addresses[0].Port); // which is free once it has stopped
        }

        await using HttpServer server = new HttpServer(router).Listen(address, _tls).ListenHttp3(address, _tls);
        server.Start();
        using HttpClient client = Client();
        foreach (string host in (string[])["127.0.0.1", "[::1]"])
        {
            foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20, HttpVersion.Version30])
            {
                using HttpResponseMessage response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"https://{host}:{address.Port}/") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact }, Cancelled);
                Assert.Equal((version, "root"), (response.Version, await response.Content.ReadAsStringAsync(Cancelled)));
            }
        }
    }

    // ---- gRPC ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Calls_of_gRPC_go_through()
    {
        Marshaller<string> text = Marshallers.Create(Encoding.UTF8.GetBytes, Encoding.UTF8.GetString);
        string origin = Start();
        using HttpClient client = Client();
        using GrpcChannel channel = GrpcChannel.ForAddress(origin, new GrpcChannelOptions { HttpClient = client, HttpVersion = HttpVersion.Version30, HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact });
        var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(20), cancellationToken: Cancelled);
        using (AsyncUnaryCall<string> call = channel.CreateCallInvoker().AsyncUnaryCall(new Method<string, string>(MethodType.Unary, "test.Echo", "One", text, text), null, options, "hello"))
        {
            Assert.Equal("hello", await call);
            Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
        }

        using AsyncDuplexStreamingCall<string, string> both = channel.CreateCallInvoker().AsyncDuplexStreamingCall(new Method<string, string>(MethodType.DuplexStreaming, "test.Echo", "Both", text, text), null, options);
        for (int i = 0; i < 50; i++)
        {
            await both.RequestStream.WriteAsync($"message {i}", Cancelled);
            Assert.True(await both.ResponseStream.MoveNext(Cancelled));
            Assert.Equal($"message {i}", both.ResponseStream.Current);
        }

        await both.RequestStream.CompleteAsync();
        Assert.False(await both.ResponseStream.MoveNext(Cancelled));
        Assert.Equal(StatusCode.OK, both.GetStatus().StatusCode);
    }

    // ---- Stopping --------------------------------------------------------------------------------------------------

    /// <summary>To its last byte, however large: the connection does not end on what still leaves.</summary>
    [Fact]
    public async Task A_request_that_runs_is_answered_before_the_server_stops()
    {
        string origin = Start();
        using HttpClient client = Client();
        Task<byte[]> answer = client.GetByteArrayAsync($"{origin}/waits", Cancelled);
        await _began.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        Task stopped = _server.StopAsync(Cancelled);
        await Task.Delay(200, Cancelled);
        Assert.False(stopped.IsCompleted);
        _goesOn.SetResult();
        AssertIsLarge(await answer);
        await stopped.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
    }

    [Fact]
    public async Task A_connection_that_waits_does_not_hold_the_server()
    {
        string origin = Start();
        using HttpClient client = Client();
        Assert.Equal("hello", await client.GetStringAsync($"{origin}/hello", Cancelled));
        await _server.StopAsync(Cancelled).WaitAsync(TimeSpan.FromSeconds(5), Cancelled);
        Assert.Equal(0, _server.ConnectionCount);
    }

    // ---- WebSockets, which .NET's client does not have over HTTP/3 ----------------------------------------------------

    [Fact]
    public async Task A_WebSocket_is_told_that_the_server_stops()
    {
        Start();
        await using QuicConnection connection = await ConnectAsync();
        await using QuicStream control = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, Cancelled);
        await control.WriteAsync(new byte[] { 0, 4, 0 }, Cancelled);
        await using QuicStream stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, Cancelled);
        await stream.WriteAsync(Block(Literal(":method", "CONNECT"), Literal(":protocol", "websocket"), Literal(":scheme", "https"), Literal(":authority", "a"), Literal(":path", "/ws"), Literal("sec-websocket-version", "13")), Cancelled);
        var got = new List<byte>();
        async Task<byte[]> BodyAsync(int length) // the bodies that came up to now, once there are so many bytes
        {
            var piece = new byte[4096];
            while (BodyOf(Read([.. got])).Length < length)
            {
                int count = await stream.ReadAsync(piece, Cancelled).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
                Assert.NotEqual(0, count);
                got.AddRange(piece[..count]);
            }

            return BodyOf(Read([.. got]));
        }

        for (int i = 1; i <= 20; i++)
        {
            await stream.WriteAsync(Frame(Data, 0x81, 0x85, 0, 0, 0, 0, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o'), Cancelled);
            Assert.Equal([0x81, 5, .. "hello"u8], (await BodyAsync(7 * i))[^7..]);
        }

        Task stopped = _server.StopAsync(Cancelled);
        Assert.Equal([0x88, 2, 0x03, 0xE9], (await BodyAsync(144))[^4..]);
        stream.CompleteWrites();
        await connection.CloseAsync(0x100, Cancelled); // as a client does that was told that the server goes away
        await stopped.WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
    }

    // ---- Where there is no QUIC ------------------------------------------------------------------------------------

    /// <summary>The server says why, and listens to none of its other addresses.</summary>
    [Fact]
    public void Without_its_library_the_server_does_not_start()
    {
        Assert.SkipWhen(HttpServer.IsHttp3Supported, "libmsquic is installed here.");
        Assert.Contains("libmsquic", Assert.Throws<PlatformNotSupportedException>(_server.Start).Message);
        Assert.Empty(_server.Addresses);
    }
}
