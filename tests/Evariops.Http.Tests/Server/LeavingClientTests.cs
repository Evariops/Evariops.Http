using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tests.Tls;
using static Evariops.Http.Tests.Http3.Http3Client;
using FrameClient = Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Server;

public sealed class LeavingClientsOnRingsTests() : LeavingClientTests(HttpTransport.Rings, handlersMayBlock: false);

public sealed class LeavingClientsBesideRingsTests() : LeavingClientTests(HttpTransport.Rings, handlersMayBlock: true);

public sealed class LeavingClientsOnSocketsTests() : LeavingClientTests(HttpTransport.Sockets, handlersMayBlock: false);

/// <summary>Clients that leave while a handler works for them, over the network: whoever carries the connection sees it, though nobody reads from it.</summary>
public abstract class LeavingClientTests : IAsyncDisposable
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private readonly TestIdentity _identity = new();
    private readonly Logbook _failures = new();
    private readonly TaskCompletionSource<CancellationToken> _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpServer _server;

    protected LeavingClientTests(HttpTransport transport, bool handlersMayBlock)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        Router router = new Router()
            .Map(Verb.Get, "/hello", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/waits", async exchange =>
            {
                try
                {
                    _begun.SetResult(exchange.ClientLeft);
                    await Task.Delay(Timeout.Infinite, exchange.ClientLeft);
                }
                finally
                {
                    _stopped.SetResult();
                }
            })
            .Map(Verb.Get, "/goes-on", async exchange =>
            {
                _begun.SetResult(exchange.ClientLeft);
                while (!exchange.ClientLeft.IsCancellationRequested)
                    await Task.Delay(5);
                exchange.Response.Send("text/plain"u8, "all the same"u8);
                _stopped.SetResult();
            });
        _server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").ListenHttp2("http://127.0.0.1:0").Listen("https://127.0.0.1:0").ListenHttp3("https://127.0.0.1:0")
            .UseRouter(router).UseUsual(_identity.ToCertificate()).UseLogger(_failures).Configure(o =>
            {
                o.Transport = transport;
                o.HandlersMayBlock = handlersMayBlock;
                o.ShutdownTimeout = TimeSpan.FromMilliseconds(200);
            }).Build();
        _server.Start();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_server is not null)
            await _server.DisposeAsync();
        _identity.Dispose();
    }

    private async Task<Socket> AskAsync(int endpoint, byte[] request)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(_server.Addresses[endpoint], Cancelled);
        await client.SendAsync(request, Cancelled);
        Assert.False((await _begun.Task.WaitAsync(s_guard, Cancelled)).IsCancellationRequested);
        return client;
    }

    private async Task AssertStoppedAsync()
    {
        await _stopped.Task.WaitAsync(s_guard, Cancelled);
        for (int i = 0; i < 1000 && _server.ConnectionCount > 0; i++)
            await Task.Delay(10, Cancelled);
        Assert.Equal(0, _server.ConnectionCount);
        Assert.Empty(_failures.Failures);
    }

    private static byte[] Get(string path) => Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_client_closes_its_connection(bool isHttp2, bool resets)
    {
        Socket client = await AskAsync(isHttp2 ? 1 : 0, isHttp2
            ? [.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders | FrameClient.EndStream, 1, [0x82, 0x86, .. FrameClient.Literal(":path", "/waits"), .. FrameClient.Literal(":authority", "a")])]
            : Get("/waits"));
        if (resets)
            client.LingerState = new LingerOption(true, 0);
        client.Dispose();
        await AssertStoppedAsync();
    }

    /// <summary>What it asked next lies there, and is not looked at yet.</summary>
    [Fact]
    public async Task A_client_that_asked_for_more_leaves()
    {
        using (Socket client = await AskAsync(0, [.. Get("/waits"), .. Get("/none"), .. Get("/none")]))
            client.LingerState = new LingerOption(true, 0);
        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData("http/1.1")]
    [InlineData("h2")]
    public async Task A_client_leaves_over_TLS(string protocol)
    {
        using var given = CancellationTokenSource.CreateLinkedTokenSource(Cancelled);
        using (var client = new HttpClient(OpenSslStream.Handler(_server.Addresses[2], _identity.CertificateFile, protocol)))
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/waits") { Version = protocol == "h2" ? HttpVersion.Version20 : HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            Task asked = client.SendAsync(request, given.Token);
            Assert.False((await _begun.Task.WaitAsync(s_guard, Cancelled)).IsCancellationRequested);
            await given.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
            await _stopped.Task.WaitAsync(s_guard, Cancelled); // over HTTP/2, its connection is still there
        }

        await AssertStoppedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_leaves_over_QUIC(bool endsConnection)
    {
        await using OpenSslQuic client = await OpenSslQuic.ConnectAsync(_server.Addresses[3], _identity.CertificateFile);
        await (await client.OpenAsync(isBidirectional: false)).WriteAsync((byte[])[0, .. Frame(Settings)]);
        OpenSslQuic.Stream first = await client.OpenAsync(), stream = await client.OpenAsync();
        await first.WriteAsync(Block(Request("GET", "/hello")), ends: true);
        await first.ReadAllAsync(); // before it knows that the handshake is over, it ends the connection by keys that the server has no more (RFC 9001, 4.9.2), and is only missed later
        await stream.WriteAsync(Block(Request("GET", "/waits")), ends: true);
        Assert.False((await _begun.Task.WaitAsync(s_guard, Cancelled)).IsCancellationRequested);
        if (endsConnection)
            client.Close(0x100);
        else
            stream.Dispose();
        await _stopped.Task.WaitAsync(s_guard, Cancelled);
        Assert.Empty(_failures.Failures);
    }

    /// <summary>One that has only ended its side is taken for one that has left, and gets the response of a handler that goes on.</summary>
    [Fact]
    public async Task A_client_that_ends_its_side_is_answered()
    {
        using Socket client = await AskAsync(0, Get("/goes-on"));
        client.Shutdown(SocketShutdown.Send);
        string answer = "";
        var piece = new byte[1000];
        while (await client.ReceiveAsync(piece, Cancelled).AsTask().WaitAsync(s_guard, Cancelled) is > 0 and var count) // to the end, which the server says and does not cut
            answer += Encoding.ASCII.GetString(piece, 0, count);
        Assert.EndsWith("\r\n\r\nall the same", answer, StringComparison.Ordinal);
        await AssertStoppedAsync();
    }

    /// <summary>The server cuts what still runs once it has waited for long enough: a handler is told, and may end.</summary>
    [Fact]
    public async Task A_handler_is_told_when_the_server_cuts_its_connection()
    {
        using Socket client = await AskAsync(0, Get("/waits"));
        await _server.StopAsync(Cancelled).WaitAsync(s_guard, Cancelled);
        await AssertStoppedAsync();
    }
}
