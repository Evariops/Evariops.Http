using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Files;
using Evariops.Http.Tls;
using Evariops.Http.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Evariops.Http.Kestrel.Tests;

/// <summary>A server on ports of its own: HTTP/1.1 and HTTP/2 in clear, and both over TLS, with a certificate made for the run.</summary>
public sealed class ServerFixture : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http-").FullName;
    private WebApplication? _application;

    public int Http1Port { get; private set; }
    public int Http2Port { get; private set; }
    public int TlsPort { get; private set; }

    public static readonly byte[] Page = [.. Enumerable.Repeat("<p>static</p>"u8.ToArray(), 100).SelectMany(static p => p)];

    public async ValueTask InitializeAsync()
    {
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
            .Map(Verb.Get, "/files/", StaticFiles.Of(files))
            .Map(Verb.Get, "/ws", Echo);

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            Listen(HttpProtocols.Http1, null);
            Listen(HttpProtocols.Http2, null);
            Listen(HttpProtocols.Http1AndHttp2, new TlsContext(certificate, key, offersHttp2: true));

            void Listen(HttpProtocols protocols, TlsContext? tls) => kestrel.Listen(IPAddress.Loopback, 0, endpoint =>
            {
                endpoint.Protocols = protocols;
                endpoint.UseEngine(router, tls);
            });
        });
        _application = builder.Build();
        await _application.StartAsync();
        int[] ports = [.. _application.Urls.Select(static url => new Uri(url).Port)];
        (Http1Port, Http2Port, TlsPort) = (ports[0], ports[1], ports[2]);
    }

    private static async ValueTask Echo(Exchange exchange)
    {
        using WebSocketLink? socket = exchange.AcceptWebSocket();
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
        if (_application is not null)
            await _application.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }
}
