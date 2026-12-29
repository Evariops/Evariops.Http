using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Http.Files;
using Evariops.Http.Tls;
using Evariops.Http.WebSockets;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Tests.Server;

/// <summary>A server on ports of its own: HTTP/1.1 and HTTP/2 in clear, and both over TLS, with a certificate made for the run.</summary>
public abstract class ServerFixture(HttpTransport transport) : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http-").FullName;
    private HttpServer? _server;

    public int Http1Port { get; private set; }
    public int Http2Port { get; private set; }
    public int TlsPort { get; private set; }

    public static readonly byte[] Page = [.. Enumerable.Repeat("<p>static</p>"u8.ToArray(), 100).SelectMany(static p => p)];

    public async ValueTask InitializeAsync()
    {
        if (transport == HttpTransport.Rings && !RingTransport.IsAvailable())
            return; // its tests are skipped
        string certificate = Path.Combine(_directory, "server.crt"), key = Path.Combine(_directory, "server.key"), files = Path.Combine(_directory, "files");
        using (var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var request = new CertificateRequest("CN=localhost", pair, HashAlgorithmName.SHA256);
            using X509Certificate2 signed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllTextAsync(certificate, signed.ExportCertificatePem());
            await File.WriteAllTextAsync(key, pair.ExportPkcs8PrivateKeyPem());
        }

        Directory.CreateDirectory(files);
        await File.WriteAllBytesAsync(Path.Combine(files, "page.html"), Page);

        Router router = new Router()
            .Map(Verb.Get, "/hello", static exchange =>
            {
                exchange.Respond("text/plain"u8, "hello"u8);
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
                    exchange.AddHeader(Encoding.ASCII.GetBytes($"x-{i}"), Encoding.ASCII.GetBytes(new string((char)('a' + i % 26), 800)));
                exchange.Respond("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, "/files/", StaticFiles.Of(files))
            .Map(Verb.Get, "/ws", Echo);

        var any = new IPEndPoint(IPAddress.Loopback, 0);
        _server = new HttpServer(router, new HttpServerOptions { Transport = transport })
            .Listen(any)
            .ListenHttp2(any)
            .Listen(any, new TlsCertificate(certificate, key, offersHttp2: true));
        _server.Start();
        Assert.Equal(transport == HttpTransport.Rings, _server.IsOnRings);
        (Http1Port, Http2Port, TlsPort) = (_server.Addresses[0].Port, _server.Addresses[1].Port, _server.Addresses[2].Port);
    }

    private static async ValueTask Echo(Exchange exchange)
    {
        using WebSocketLink? socket = exchange.AcceptWebSocket(compresses: true);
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
        Directory.Delete(_directory, recursive: true);
    }
}

/// <summary>The same server on io_uring.</summary>
public sealed class RingsFixture() : ServerFixture(HttpTransport.Rings);

/// <summary>The same server on the sockets of .NET.</summary>
public sealed class SocketsFixture() : ServerFixture(HttpTransport.Sockets);
