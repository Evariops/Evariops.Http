using System.Net;
using System.Text;
using Evariops.Http.Files;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Tests.Server;

/// <summary>A server on ports of its own: HTTP/1.1 and HTTP/2 in clear, and both over TLS, by either of its profiles, with certificates made for the run.</summary>
public abstract class ServerFixture(HttpTransport transport, bool isAwsLc = false) : IAsyncLifetime
{
    /// <summary>By whose algorithms its TLS is made.</summary>
    internal TlsCryptography Cryptography { get; } = isAwsLc ? AwsLcCryptography.Instance : UnderTest.Cryptography;

    private readonly TestIdentity _strict = new(), _web = new(TlsProfile.Web);
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http-").FullName;
    private HttpServer? _server;

    public int Http1Port { get; private set; }
    public int Http2Port { get; private set; }

    /// <summary>For the clients of both profiles, or of the strict one alone where .NET has not all of the other.</summary>
    public int TlsPort { get; private set; }

    /// <summary>What a client of the strict profile trusts.</summary>
    public string StrictCertificateFile => _strict.CertificateFile;

    /// <summary>The same, of the web profile.</summary>
    public string WebCertificateFile => _web.CertificateFile;

    public static readonly byte[] Page = [.. Enumerable.Repeat("<p>static</p>"u8.ToArray(), 100).SelectMany(static p => p)];

    public static readonly byte[] Large = [.. Enumerable.Range(0, 3_000_000).Select(static i => (byte)(i * 31 >> 3))];

    public async ValueTask InitializeAsync()
    {
        if ((transport == HttpTransport.Rings && !Here.HasRings) || (isAwsLc && !AwsLcCryptography.IsSupported))
            return; // its tests are skipped
        string files = Path.Combine(_directory, "files");
        Directory.CreateDirectory(files);
        await File.WriteAllTextAsync(Path.Combine(_directory, "secret"), "not served");
        await File.WriteAllBytesAsync(Path.Combine(files, "page.html"), Page);
        await File.WriteAllBytesAsync(Path.Combine(files, "large"), Large);

        Router router = new Router()
            .Map(Verb.Get, "/hello", static exchange =>
            {
                exchange.Respond("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/large", static exchange =>
            {
                exchange.Respond("application/octet-stream"u8, Large);
                return default;
            })
            .Map(Verb.Get, "/compressed", static exchange =>
            {
                exchange.RespondCompressed("text/html"u8, Page);
                return default;
            })
            .Map(Verb.Get, "/fields", static exchange =>
            {
                for (int i = 0; i < 50; i++)
                    exchange.Response.AddHeader(Encoding.ASCII.GetBytes($"x-{i}"), Encoding.ASCII.GetBytes(new string((char)('a' + i % 26), 800)));
                exchange.Respond("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(files))
            .Map(Verb.Get, "/ws", Echo);

        var any = new IPEndPoint(IPAddress.Loopback, 0);
        _server = new HttpServer(router, new HttpServerOptions { Transport = transport, Cryptography = Cryptography })
            .Listen(any)
            .ListenHttp2(any)
            .Listen(any, Cryptography.Supports(TlsProfile.Web) ? [_web.ToCertificate(), _strict.ToCertificate()] : [_strict.ToCertificate()]);
        _server.Start();
        Assert.True(transport == HttpTransport.Automatic || _server.IsOnRings == (transport == HttpTransport.Rings));
        (Http1Port, Http2Port, TlsPort) = (_server.Addresses[0].Port, _server.Addresses[1].Port, _server.Addresses[2].Port);
    }

    private static async ValueTask Echo(Exchange exchange)
    {
        using WebSocketLink? socket = exchange.AcceptWebSocket(new() { DangerousEnableCompression = true });
        if (socket is null)
            return;
        do
        {
            while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                socket.Write(kind, message);
        }
        while (await socket.WaitAsync());
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_server is not null)
            await _server.DisposeAsync();
        _strict.Dispose();
        _web.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}

/// <summary>The same server on io_uring.</summary>
public sealed class RingsFixture() : ServerFixture(HttpTransport.Rings);

/// <summary>The same server on the sockets of .NET.</summary>
public sealed class SocketsFixture() : ServerFixture(HttpTransport.Sockets);

public sealed class AwsLcFixture() : ServerFixture(HttpTransport.Automatic, isAwsLc: true);
