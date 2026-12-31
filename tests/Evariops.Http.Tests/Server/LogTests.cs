using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Microsoft.Extensions.Logging;

namespace Evariops.Http.Tests.Server;

public sealed class LogsOnRingsTests() : LogTests(HttpTransport.Rings);

public sealed class LogsOnSocketsTests() : LogTests(HttpTransport.Sockets);

/// <summary>What whoever runs a server learns from its log: where it is, and why somebody cannot reach it.</summary>
public abstract class LogTests
{
    private readonly HttpTransport _transport;
    private readonly Logbook _book = new();
    private readonly TaskCompletionSource _waits = new(TaskCreationOptions.RunContinuationsAsynchronously); // its handler has begun

    protected LogTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _transport = transport;
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private HttpServerBuilder NewBuilder(int mostConnections = 100) => HttpServer.CreateBuilder().UseLogger(_book).Configure(o =>
    {
        o.Transport = _transport;
        o.Limits.MaxConcurrentConnections = mostConnections;
        o.ShutdownTimeout = TimeSpan.FromMilliseconds(100);
    });

    private HttpServer Build(HttpServerBuilder builder) => builder.Build()
        .MapGet("/hello", static x => x.Response.Text("hello"u8))
        .MapGet("/waits", async _ =>
        {
            _waits.SetResult();
            await new TaskCompletionSource().Task;
        })
        .MapGet("/fails", static _ => throw new InvalidOperationException("on purpose"));

    [Fact]
    public async Task It_says_where_it_listens_and_that_it_stops()
    {
        using TestIdentity cnsa = new(), web = new(TlsSignature.EcdsaP384);
        TlsKeyExchanges keyExchanges = TlsKeyExchanges.MLKem1024 | (UnderTest.Cryptography.Supports(TlsKeyExchanges.X25519MLKem768) ? TlsKeyExchanges.X25519MLKem768 : 0);
        await using HttpServer server = Build(NewBuilder().Listen("http://127.0.0.1:0").ListenHttp2("http://127.0.0.1:0").Listen("https://127.0.0.1:0").UseUsual(web.Server, cnsa.Server).UseKeyExchanges(keyExchanges).UseHttp3());
        server.Start();
        string tls = $"TLS by MLKEM1024{(keyExchanges == TlsKeyExchanges.MLKem1024 ? "" : " or X25519MLKEM768")}, certificate of ML-DSA-87 or ECDSA P-384";
        Assert.Equal(
        [
            $"Listening at http://{server.Addresses[0]} (HTTP/1.1, HTTP/2)",
            $"Listening at http://{server.Addresses[1]} (HTTP/2)",
            $"Listening at https://{server.Addresses[2]} (HTTP/1.1, HTTP/2, {tls})",
            $"Listening at https://{server.Addresses[3]} (HTTP/3, {tls})",
        ], _book.Lines.Select(static l => l.Message));
        await server.StopAsync(Cancelled);
        Assert.Equal(["Stopping, with 0 connections open. Last orders, please", "Stopped. It was a pleasure to serve"], _book.Lines[4..].Select(static l => l.Message));
        Assert.All(_book.Lines, static l => Assert.Equal(LogLevel.Information, l.Level));
    }

    /// <summary>At any moment, be it the one that it begins to listen at: there is nothing wrong with that.</summary>
    [Fact]
    public async Task It_may_stop_as_soon_as_it_has_started()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 60; i++)
            {
                await using HttpServer server = Build(NewBuilder().Listen("http://127.0.0.1:0").ListenHttp2("http://127.0.0.1:0"));
                server.Start();
                await server.StopAsync(Cancelled);
            }
        }, Cancelled)));
        Assert.Empty(_book.Failures);
    }

    [Fact]
    public async Task What_it_has_to_cut_is_counted()
    {
        await using HttpServer server = Build(NewBuilder().Listen("http://127.0.0.1:0"));
        server.Start();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await client.SendAsync("GET /waits HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(), Cancelled);
        await _waits.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancelled); // else, it just ends
        await server.StopAsync(Cancelled);
        Assert.Equal((LogLevel.Warning, 1), (Assert.Single(_book.Named(18)).Level, _book.Named(18)[0].Of["Connections"]));
        Assert.Empty(_book.Named(34)); // that is told once
    }

    [Fact]
    public async Task A_handler_that_fails_is_told_with_its_request_and_without_its_query()
    {
        await using HttpServer server = Build(NewBuilder().Listen("http://127.0.0.1:0"));
        server.Start();
        using var client = new HttpClient();
        using HttpResponseMessage response = await client.GetAsync(new Uri($"http://{server.Addresses[0]}/fails?token=secret"), Cancelled);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Logbook.Line told = await _book.WaitAsync(10);
        Assert.StartsWith("The handler of GET /fails failed, for 127.0.0.1:", told.Message, StringComparison.Ordinal);
        Assert.EndsWith("the client got a 500", told.Message, StringComparison.Ordinal);
        Assert.Equal("on purpose", told.Exception!.Message);
        Assert.DoesNotContain("secret", told.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_connection_too_many_is_told_of()
    {
        await using HttpServer server = Build(NewBuilder(mostConnections: 1).Listen("http://127.0.0.1:0"));
        server.Start();
        using Socket first = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), second = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await first.ConnectAsync(server.Addresses[0], Cancelled);
        while (server.ConnectionCount == 0)
            await Task.Delay(5, Cancelled);
        await second.ConnectAsync(server.Addresses[0], Cancelled);
        Logbook.Line told = await _book.WaitAsync(32);
        Assert.Equal((LogLevel.Warning, second.LocalEndPoint!.ToString()), (told.Level, told.Of["Client"]));
        Assert.Contains("MaxConcurrentConnections", told.Message, StringComparison.Ordinal);
    }

    // ---- Clients that do not agree with the server -----------------------------------------------------------------

    private async Task<string> ReasonAsync(Func<HttpServer, Task> connect, TestIdentity identity)
    {
        await using HttpServer server = Build(NewBuilder().Listen("https://127.0.0.1:0").UseUsual(identity.Server).UseHttp3());
        server.Start();
        await Assert.ThrowsAnyAsync<Exception>(() => connect(server));
        Logbook.Line told = await _book.WaitAsync(30);
        Assert.Equal(LogLevel.Information, told.Level);
        Assert.StartsWith("127.0.0.1:", (string)told.Of["Client"]!, StringComparison.Ordinal);
        Assert.Empty(_book.Failures);
        return (string)told.Of["Reason"]!;
    }

    private static async Task ShakeAsync(HttpServer server, SslProtocols protocols)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", EnabledSslProtocols = protocols, RemoteCertificateValidationCallback = static (_, _, _, _) => true }, Cancelled);
    }

    /// <summary>Those of .NET have no MLKEM1024, which is all that CNSA 2.0 takes: no more than browsers.</summary>
    [Fact]
    public async Task A_client_without_the_key_exchange_is_told_of()
    {
        using var identity = new TestIdentity();
        Assert.Equal("The client has no post-quantum key exchange that the server takes.", await ReasonAsync(static s => ShakeAsync(s, SslProtocols.Tls13), identity));
    }

    [Fact]
    public async Task One_that_speaks_TLS_1_2_is_too()
    {
        using var identity = new TestIdentity();
        Assert.Equal("The client does not speak TLS 1.3.", await ReasonAsync(static s => ShakeAsync(s, SslProtocols.Tls12), identity));
    }

    [Fact]
    public async Task One_that_does_not_take_the_certificate_is_too()
    {
        using TestIdentity identity = new(), other = new();
        Assert.StartsWith("The client does not take the certificate of the server (alert ", await ReasonAsync(async s => (await OpenSslStream.ConnectAsync(s.Addresses[0], other.CertificateFile, "h2", Cancelled)).Dispose(), identity), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Over_QUIC_they_are_too()
    {
        using TestIdentity identity = new(), other = new();
        Assert.Equal("The client has no post-quantum key exchange that the server takes.", await ReasonAsync(async s => await (await OpenSslQuic.ConnectAsync(s.Addresses[1], identity.CertificateFile, "X25519")).DisposeAsync(), identity));
        _book.Clear();
        Assert.StartsWith("The client does not take the certificate of the server (alert ", await ReasonAsync(async s => await (await OpenSslQuic.ConnectAsync(s.Addresses[1], other.CertificateFile)).DisposeAsync(), identity), StringComparison.Ordinal);
    }

    /// <summary>Whoever looks whether a port is open, as balancers do all day, says nothing and leaves.</summary>
    [Fact]
    public async Task One_that_leaves_without_a_word_is_not()
    {
        using var identity = new TestIdentity();
        await using HttpServer server = Build(NewBuilder().Listen("https://127.0.0.1:0").UseUsual(identity.Server));
        server.Start();
        for (int i = 0; i < 5; i++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(server.Addresses[0], Cancelled);
        }

        await server.StopAsync(Cancelled);
        Assert.All(_book.Lines, static l => Assert.True(l.Id is >= 14 and <= 18, l.Message));
    }
}
