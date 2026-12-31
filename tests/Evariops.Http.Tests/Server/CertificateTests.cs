using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Server;

public sealed class CertificatesOnRingsTests() : CertificateTests(HttpTransport.Rings);

public sealed class CertificatesOnSocketsTests() : CertificateTests(HttpTransport.Sockets);

/// <summary>The certificates of a server that runs, over TCP and over QUIC: which one a client gets, and that they are renewed without anybody seeing it. Its clients check them, and the host.</summary>
public abstract class CertificateTests : IAsyncDisposable
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    private readonly TestIdentity _one = new(hosts: ["localhost", "one.example"]), _other = new(hosts: ["*.example.org"]); // OpenSSL takes no star right above the top
    private readonly Logbook _failures = new();
    private readonly HttpServer _server;

    protected CertificateTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        Router router = new Router().Map(Verb.Get, "/hello", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "hello"u8);
            return default;
        });
        TlsCertificate[] certificates = [_one.Server, _other.Server];
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        _server = new HttpServer(router, new HttpServerOptions { Transport = transport, Logger = _failures, Cryptography = UnderTest.Cryptography }) { SecondsBetweenFiles = 1 }.Listen(any, certificates.Usual(), certificates).ListenHttp3(any, certificates.Usual(), certificates);
        _server.Start();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_server is not null)
            await _server.DisposeAsync();
        _one.Dispose();
        _other.Dispose();
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static async Task AssertHelloAsync(HttpClient client, string protocol)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/hello") { Version = protocol == "h2" ? HttpVersion.Version20 : HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using HttpResponseMessage response = await client.SendAsync(request, Cancelled);
        Assert.Equal("hello", await response.Content.ReadAsStringAsync(Cancelled));
    }

    private static async Task AssertHelloAsync(OpenSslQuic client)
    {
        using OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Block(Request("GET", "/hello")), ends: true);
        Assert.Equal("hello"u8.ToArray(), BodyOf(Read(await stream.ReadAllAsync())));
    }

    /// <summary>A client that trusts one certificate, and asks for a host.</summary>
    private HttpClient NewClient(string certificateFile, string protocol, string host = "localhost") => new(OpenSslStream.Handler(_server.Addresses[0], certificateFile, protocol, host));

    private async Task<OpenSslQuic> ConnectAsync(string certificateFile, string host = "localhost")
    {
        OpenSslQuic client = await OpenSslQuic.ConnectAsync(_server.Addresses[1], certificateFile, host: host);
        OpenSslQuic.Stream control = await client.OpenAsync(isBidirectional: false);
        await control.WriteAsync((byte[])[0, .. Frame(Settings)]);
        return client;
    }

    private static readonly string[] s_overTcp = ["http/1.1", "h2"];

    /// <summary>One request by each version of HTTP, each over a connection of its own.</summary>
    private async Task AssertServedAsync(string certificateFile, string host = "localhost")
    {
        foreach (string protocol in s_overTcp)
        {
            using HttpClient client = NewClient(certificateFile, protocol, host);
            await AssertHelloAsync(client, protocol);
        }

        await using OpenSslQuic third = await ConnectAsync(certificateFile, host);
        await AssertHelloAsync(third);
    }

    /// <summary>A client that does not trust the certificate which it gets has nothing, by any version of HTTP, and that is why.</summary>
    private async Task AssertRefusedAsync(string certificateFile, string host = "localhost")
    {
        const string Why = "certificate verify failed"; // in the words of OpenSSL, that these clients have
        foreach (string protocol in s_overTcp)
        {
            using HttpClient client = NewClient(certificateFile, protocol, host);
            HttpRequestException refused = await Assert.ThrowsAsync<HttpRequestException>(() => AssertHelloAsync(client, protocol));
            Assert.Contains(Why, Assert.IsType<IOException>(refused.InnerException).Message, StringComparison.Ordinal);
        }

        Assert.Contains(Why, (await Assert.ThrowsAsync<IOException>(() => ConnectAsync(certificateFile, host))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_host_has_its_certificate()
    {
        await AssertServedAsync(_one.CertificateFile);
        await AssertServedAsync(_one.CertificateFile, "one.example");
        await AssertServedAsync(_other.CertificateFile, "two.example.org");
        await AssertRefusedAsync(_other.CertificateFile, "elsewhere.net"); // it gets the first, that it does not take
        Assert.Empty(_failures.Failures);
    }

    /// <summary>Somebody puts another in the files: the server finds it by itself. Who was there goes on, and who comes gets the new one.</summary>
    [Fact]
    public async Task A_certificate_is_renewed_while_the_server_runs()
    {
        string old = _one.Write("old.crt", await File.ReadAllTextAsync(_one.CertificateFile, Cancelled));
        using HttpClient first = NewClient(old, "http/1.1"), second = NewClient(old, "h2");
        await using OpenSslQuic third = await ConnectAsync(old);
        await AssertHelloAsync(first, "http/1.1");
        await AssertHelloAsync(second, "h2");
        await AssertHelloAsync(third);
        int connections = _server.ConnectionCount;

        ServerIdentity before = _one.Server.Identity;
        _one.Replace();
        using var late = new CancellationTokenSource(s_guard);
        while (_one.Server.Identity == before)
            await Task.Delay(50, late.Token);
        await AssertServedAsync(_one.CertificateFile);
        await AssertRefusedAsync(old);

        await AssertHelloAsync(first, "http/1.1");
        await AssertHelloAsync(second, "h2");
        await AssertHelloAsync(third);
        Assert.True(_server.ConnectionCount >= connections); // they are the same: none would trust the server again
        Assert.Empty(_failures.Failures);
    }

    [Fact]
    public async Task Files_that_are_wrong_are_told_and_the_server_goes_on()
    {
        string old = _one.Write("old.crt", await File.ReadAllTextAsync(_one.CertificateFile, Cancelled));
        await File.WriteAllTextAsync(_one.CertificateFile, "nothing of the kind", Cancelled);
        using var late = new CancellationTokenSource(s_guard);
        while (_failures.Failures.Length == 0)
            await Task.Delay(50, late.Token);
        await AssertServedAsync(old);
        ServerIdentity before = _one.Server.Identity;
        _one.Replace();
        while (_one.Server.Identity == before)
            await Task.Delay(50, late.Token);
        await AssertServedAsync(_one.CertificateFile);
        Logbook.Line told = Assert.Single(_failures.Failures);
        Assert.Equal((21, _one.CertificateFile), (told.Id, told.Of["File"]));
        Assert.IsAssignableFrom<CryptographicException>(told.Exception);
        Assert.Equal(_one.CertificateFile, (await _failures.WaitAsync(20)).Of["File"]); // and that it was renewed since
    }

    /// <summary>Many come while it is renewed, again and again: each gets a certificate with the key of that one, and none is refused.</summary>
    [Fact]
    public async Task Nobody_is_refused_while_certificates_are_renewed()
    {
        const int Renewals = 40;
        (string Certificate, string Key)[] made = [.. Enumerable.Range(0, Renewals).Select(_ => _one.Make())];
        string all = _one.Write("all.crt", string.Join('\n', made.Select(static m => m.Certificate).Append(await File.ReadAllTextAsync(_one.CertificateFile, Cancelled))));
        bool isOver = false;
        int served = 0;
        Task[] clients = [.. Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            while (!Volatile.Read(ref isOver))
            {
                if (i < 4)
                {
                    string protocol = i % 2 == 0 ? "h2" : "http/1.1";
                    using HttpClient client = NewClient(all, protocol);
                    await AssertHelloAsync(client, protocol);
                }
                else
                {
                    await using OpenSslQuic client = await ConnectAsync(all);
                    await AssertHelloAsync(client);
                }

                Interlocked.Increment(ref served);
            }
        }, Cancelled))];
        foreach ((string certificate, string key) in made)
        {
            int before = Volatile.Read(ref served);
            await File.WriteAllTextAsync(_one.CertificateFile, certificate, Cancelled);
            await File.WriteAllTextAsync(_one.KeyFile, key, Cancelled);
            _one.Server.Renew();
            while (Volatile.Read(ref served) < before + 6 && !Array.Exists(clients, static c => c.IsCompleted))
                await Task.Delay(1, Cancelled);
        }

        Volatile.Write(ref isOver, true);
        await Task.WhenAll(clients).WaitAsync(s_guard, Cancelled);
        Assert.Empty(_failures.Failures);
    }
}
