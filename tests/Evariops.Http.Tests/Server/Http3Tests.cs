using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Evariops.Http.Files;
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
        _server = NewBuilder().Build();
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

    private HttpServerBuilder NewBuilder(int mostConnections = int.MaxValue, int? ofOneAddress = null) => HttpServer.CreateBuilder().UseRouter(_router).Configure(o =>
    {
        o.Transport = _transport;
        (o.Limits.MaxConcurrentConnections, o.Limits.MaxConcurrentConnectionsPerAddress) = (mostConnections, ofOneAddress);
    });

    private HttpServerBuilder WithCertificates(HttpServerBuilder builder, params TlsCertificate[] certificates) => builder.UseUsual(certificates.Length == 0 ? Certificates : certificates).UseCryptography(_cryptography);

    private void Start(int mostConnections = int.MaxValue, int? ofOneAddress = null)
    {
        _server = WithCertificates(NewBuilder(mostConnections, ofOneAddress).ListenHttp3("https://127.0.0.1:0")).Build();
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

    private sealed class Served
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<bool> OnPool = new();

        public volatile bool HeldRing;

        public int Count => OnPool.Count;

        public int OnRings => OnPool.Count(static isPool => !isPool);
    }

    /// <summary>A route that tells which thread serves it, and one whose handler goes on by another.</summary>
    private Served MapThreads()
    {
        var served = new Served();
        _router.Map(Verb.Get, "/thread", exchange =>
        {
            served.OnPool.Enqueue(Thread.CurrentThread.IsThreadPoolThread);
            exchange.Response.Send("text/plain"u8, "here"u8);
            return default;
        });
        _router.Map(Verb.Get, "/later", static async exchange =>
        {
            await Task.Delay(1);
            exchange.Response.Send("text/plain"u8, "later"u8);
        });
        _router.Map(Verb.Get, "/holds", exchange =>
        {
            Thread.Sleep(200);
            served.HeldRing |= !Thread.CurrentThread.IsThreadPoolThread;
            exchange.Response.Send("text/plain"u8, "at last"u8);
            return default;
        });
        return served;
    }

    /// <summary>
    /// A request is served by the ring that received it, unless its handler may block. A handler that goes on by another thread, and a connection whose first requests came before it was waited for, do not change that for those
    /// that follow.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_ring_serves_the_requests_it_receives_unless_they_may_block(bool mayBlock)
    {
        Served served = MapThreads();
        _server = WithCertificates(NewBuilder().ListenHttp3("https://127.0.0.1:0")).Configure(o => o.HandlersMayBlock = mayBlock).Build();
        _server.Start();
        Assert.SkipWhen(_server.IsOnRings && !mayBlock && Environment.ProcessorCount == 1, "The ring shares its processor with the other tests: each request may have held it for long.");
        const int Rounds = 20, Each = 480;
        int most = 0;
        for (int round = 1; round <= Rounds && most < 300; round++) // what follows a request that held the ring for long is not for it, as the first does while its code is compiled: on a busy machine that is most of a round
        {
            int before = served.OnRings;
            await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
            {
                OpenSslQuic client = await ConnectAsync();
                for (int i = 0; i < 40; i++)
                    await Task.WhenAll(AskAsync(client, "/thread"), AskAsync(client, "/later"), AskAsync(client, "/thread"));
            }));
            Assert.Equal(round * Each, served.Count);
            most = Math.Max(most, served.OnRings - before);
            if (!_server.IsOnRings || mayBlock)
                break;
        }

        if (_server.IsOnRings && !mayBlock)
            Assert.InRange(most, 300, Each);
        else
            Assert.Equal(0, served.OnRings);
    }

    /// <summary>One that holds the ring, as it should not, has those that follow served by the thread pool for a while, and the ring has them back then.</summary>
    [Fact]
    public async Task What_follows_a_handler_that_held_the_ring_is_served()
    {
        Served served = MapThreads();
        Start();
        Assert.SkipUnless(_server.IsOnRings, "There is no ring to hold.");
        OpenSslQuic client = await ConnectAsync();
        for (int i = 0; i < 20; i++)
            await AskAsync(client, "/thread");
        while (!served.HeldRing) // on a busy machine, the first request may have held it already, while its code is compiled: the thread pool serves then, for a hundred times as long
            Assert.Equal(200, (await AskAsync(client, "/holds")).Status);
        int before = served.OnRings;
        for (int i = 0; i < 20; i++)
            Assert.Equal("here"u8.ToArray(), (await AskAsync(client, "/thread")).Body);
        Assert.Equal(before, served.OnRings);
    }

    /// <summary>A file that no memory has is waited for by the ring, and not by its thread; a large one is read piece after piece.</summary>
    [Theory]
    [InlineData(30_000)]
    [InlineData(3_012_345)]
    public async Task A_file_comes_from_the_disk(int length)
    {
        string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"files-{Guid.NewGuid():n}")).FullName; // not in a folder that is memory
        try
        {
            byte[] content = [.. Enumerable.Range(0, length).Select(static i => (byte)(i * 7 >> 2))];
            using (var file = new FileStream(Path.Combine(folder, "a"), FileMode.Create))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            FilesOfDisksTests.Forget(Path.Combine(folder, "a"));
            _router.Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(folder));
            Start();
            OpenSslQuic client = await ConnectAsync();
            for (int i = 0; i < 3; i++)
            {
                (int status, byte[] body) = await AskAsync(client, "/files/a");
                Assert.Equal(200, status);
                Assert.True(content.AsSpan().SequenceEqual(body));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A file changes while many ask for it: whoever asks once it has has it as it is since, or later, though one look at the disk does for several.</summary>
    [Fact]
    public async Task Nobody_is_given_a_file_as_it_was_before_they_asked()
    {
        string folder = Directory.CreateTempSubdirectory("evariops-http3-").FullName, path = Path.Combine(folder, "a"), next = Path.Combine(folder, "next");
        try
        {
            await File.WriteAllTextAsync(path, "0", Cancelled);
            _router.Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(folder));
            Start();
            int there = 0;
            long answers = 0;
            using var over = new CancellationTokenSource();
            Task[] asking = [.. Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                OpenSslQuic client = await ConnectAsync();
                while (!over.IsCancellationRequested)
                {
                    int before = Volatile.Read(ref there);
                    (int status, byte[] body) = await AskAsync(client, "/files/a");
                    Assert.Equal(200, status);
                    int got = int.Parse(System.Text.Encoding.ASCII.GetString(body), System.Globalization.CultureInfo.InvariantCulture);
                    Assert.True(got >= before, $"{got} once {before} was there");
                    Interlocked.Increment(ref answers);
                }
            }, Cancelled))];
            for (int i = 1; i <= 9 && !asking.Any(static c => c.IsCompleted); i++)
            {
                await Task.Delay(i % 3 == 0 ? 20 : 160, Cancelled);
                await File.WriteAllTextAsync(next, $"{i}", Cancelled);
                Disk.Move(next, path);
                Volatile.Write(ref there, i);
            }

            await Task.Delay(50, Cancelled);
            over.Cancel();
            await Task.WhenAll(asking).WaitAsync(TimeSpan.FromSeconds(20), Cancelled);
            Assert.True(answers > 200, $"{answers}");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>One that has nothing post-quantum, for a server that was told to take it.</summary>
    [Fact]
    public async Task An_older_client_is_served_where_it_may_be()
    {
        Assert.SkipUnless(_cryptography.Supports(TlsSignature.Rsa), "The cryptography below has not all of this.");
        using var identity = new TestIdentity(TlsSignature.Rsa);
        _server = WithCertificates(NewBuilder().ListenHttp3("https://127.0.0.1:0"), identity.ToCertificate()).Build();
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
            await using (HttpServer first = WithCertificates(NewBuilder().Listen("https://*:0")).Build())
            {
                first.Start();
                address = new IPEndPoint(IPAddress.IPv6Any, first.Addresses[0].Port); // which is free once it has stopped
            }

            _server = WithCertificates(NewBuilder().Listen($"https://*:{address.Port}").ListenHttp3($"https://*:{address.Port}")).Build();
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
        await using HttpServer second = WithCertificates(NewBuilder().ListenHttp3($"https://{_server.Addresses[0]}")).Build();
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(second.Start).SocketErrorCode);
        Assert.Empty(second.Addresses);
        await AssertHelloAsync(await ConnectAsync());
    }

    [Fact]
    public void An_address_of_its_own_is_over_TLS_and_has_a_certificate()
    {
        Assert.Throws<ArgumentException>(() => NewBuilder().ListenHttp3("http://127.0.0.1:0"));
        Assert.Throws<ArgumentNullException>(() => NewBuilder().ListenHttp3(null!));
        Assert.Contains("'https://127.0.0.1:0' takes a certificate", Assert.Throws<InvalidOperationException>(NewBuilder().ListenHttp3("https://127.0.0.1:0").Build).Message, StringComparison.Ordinal);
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
